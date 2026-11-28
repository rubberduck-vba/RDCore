using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Services.Refactoring.DeclareAsClass;
using RDCore.LanguageServer.Services.Refactoring.ExtractMethod;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Workspace;
using System.Globalization;
using System.Resources;

namespace RDCore.LanguageServer.Refactoring;

/// <summary>
/// Declare As Class (<see cref="RefactoringKinds.DeclareAsClass"/>), as a client asks it of a range of a document: a local declared <c>Object</c> or
/// <c>Variant</c> that the code only <c>Set</c>s to objects of one class, declared as that class (<see cref="DeclareAsClassPlanner"/>).
/// </summary>
internal interface IDeclareAsClassService
{
    /// <summary>
    /// The declaration offered at a range: its title, and why it is refused. None where no such local is, or where none of its objects has a known class.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="range">The range: on the local's declaration, or on a <c>CreateObject</c> call a <c>Set</c> statement assigns it.</param>
    /// <param name="token">A token that cancels the composition of the workspace.</param>
    Task<DeclareAsClassOffer?> OfferAsync(Uri documentUri, SourceRange range, CancellationToken token);

    /// <summary>
    /// The edits that declare the local at a range as its class, verified on the module as they leave it; why they are not made when it is refused, or when
    /// the edited module does not pass its check.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="range">The range: on the local's declaration, or on a <c>CreateObject</c> call a <c>Set</c> statement assigns it.</param>
    /// <param name="token">A token that cancels the composition of the workspace.</param>
    Task<DeclareAsClassAnswer> DeclareAsync(Uri documentUri, SourceRange range, CancellationToken token);
}

/// <summary>
/// A declaration offered at a range.
/// </summary>
/// <param name="Title">Its title, in the language of the user interface.</param>
/// <param name="Refusal">Why it is refused, in the language of the user interface; <see langword="null"/> when it is not.</param>
internal sealed record class DeclareAsClassOffer(string Title, string? Refusal);

/// <summary>
/// The edits that declare the local, or why they are not made.
/// </summary>
/// <param name="Document">The document.</param>
/// <param name="Version">The version of the document the edits were made from; <see langword="null"/> when it is not known.</param>
/// <param name="Edits">The edits; <see langword="null"/> when they are not made.</param>
/// <param name="Refusal">Why they are not made, in the language of the user interface; <see langword="null"/> when they are.</param>
internal sealed record class DeclareAsClassAnswer(Uri Document, int? Version, IReadOnlyList<RefactorTextEdit>? Edits, string? Refusal);

internal sealed class DeclareAsClassService(IRenameService rename, IParsingClientService parsing) : IDeclareAsClassService
{
    private static readonly ResourceManager Messages = new(
        "RDCore.LanguageServer.Services.Refactoring.DeclareAsClass.DeclareAsClassMessages", typeof(DeclareAsClassService).Assembly);

    /// <summary>
    /// The refusal of a declaration whose document has changed since it was offered.
    /// </summary>
    public static string DocumentChanged() => Format("DeclareAsClass_DocumentChanged");

    public async Task<DeclareAsClassOffer?> OfferAsync(Uri documentUri, SourceRange range, CancellationToken token)
        => await PlannedAsync(documentUri, range, token) is { Plan: { } plan } ? new DeclareAsClassOffer(Title(plan), RefusalOf(plan)) : null;

    public async Task<DeclareAsClassAnswer> DeclareAsync(Uri documentUri, SourceRange range, CancellationToken token)
    {
        if (await PlannedAsync(documentUri, range, token) is not { Plan: { } plan, Part: var part, Module: var module })
        {
            return new DeclareAsClassAnswer(documentUri, null, null, Format("DeclareAsClass_Nothing"));
        }

        var version = module.Document.Version;
        if (RefusalOf(plan) is { } refusal)
        {
            return new DeclareAsClassAnswer(documentUri, version, null, refusal);
        }

        var text = DeclarationEdits.ApplyTo(module.Source, plan.Edits);
        var parse = module.PartOf(await parsing.ParseFragmentAsync(module.Document.Id.Uri.ToUri(), text, token)) with { Designer = module.Parse.Designer };
        return Verified(part, module, plan, text, parse) is { } failure
            ? new DeclareAsClassAnswer(documentUri, version, null, failure)
            : new DeclareAsClassAnswer(documentUri, version, plan.Edits, null);
    }

    private sealed record class Planned(DeclareAsClassPlan? Plan, RenameWorkspace.ProjectPart Part, RenameWorkspace.DocumentModule Module);

    private async Task<Planned?> PlannedAsync(Uri documentUri, SourceRange range, CancellationToken token)
    {
        var at = new OmniSharp.Extensions.LanguageServer.Protocol.Models.Position(range.Start.Line, range.Start.Character);
        if (await rename.ComposeAsync(token) is not { } workspace
            || workspace.DocumentAt(documentUri, at) is not ({ } part, { } module)
            || part.Context.Modules.FirstOrDefault(candidate => candidate.Key == module.Key) is not { } source)
        {
            return null;
        }

        return new Planned(DeclareAsClassPlanner.Plan(part.Context, source, module.ToModulePosition(at)), part, module);
    }

    // the edits verified on the project composed again with the module as they leave it: it parses; every name it had refers to what it referred to; and
    // it has no compile error it did not have, in its declarations or in its procedures. A member the class does not have is one.
    private static string? Verified(
        RenameWorkspace.ProjectPart part, RenameWorkspace.DocumentModule module, DeclareAsClassPlan plan, string text, ModuleParseResult parse)
    {
        if (!parse.IsSuccess || parse.SyntaxTree is null || part.Recompose is not { } recompose)
        {
            return Format("DeclareAsClassVerification_DoesNotParse", plan.Variable, plan.ClassName);
        }

        var composition = recompose(new Dictionary<string, ModuleParseResult> { [module.Key] = parse });
        var after = part.Context with
        {
            Resolver = composition.Resolver,
            ScopeTree = composition.ScopeTree,
            Modules = [.. part.Context.Modules.Select(each
                => each.Key == module.Key ? new RenameModule(each.Module, parse.SyntaxTree, text, parse.Designer) : each)],
        };

        var locate = RenameWorkspace.Locator(part);
        if (BindingCheck.Changes(part.Context, after, new Dictionary<string, IReadOnlyList<RefactorTextEdit>> { [module.Key] = plan.Edits })
            .FirstOrDefault(change => change.Kind is not BindingChangeKind.Written && !IsEarlyBound(change)) is { } changed)
        {
            return Format("DeclareAsClassVerification_Rebinds", plan.Variable, plan.ClassName, locate(changed.Module, changed.Before!.Value.Start));
        }

        var before = ExtractionModuleAnalysis.Of(module.Module, module.Source, module.Parse, part.Context.Resolver, part.Context.ScopeTree,
            part.Context.DeadTestOf(module.Parse));
        var edited = ExtractionModuleAnalysis.Of(module.Module, text, parse, after.Resolver, after.ScopeTree, after.DeadTestOf(parse));
        return EditedModuleCheck.Of(before, ProceduresOf(before, module.Parse), edited, ProceduresOf(edited, parse)) is { } problem
            ? Format($"DeclareAsClassVerification_{problem.Kind}", plan.Variable, plan.ClassName, problem.Detail)
            : null;
    }

    // a member of the local was bound when the code ran, and is a member of the class now: what declaring it as the class is for.
    private static bool IsEarlyBound(BindingChange change) => change is { Kind: BindingChangeKind.Retargeted, Was: null, Is: not null };

    private static IReadOnlyList<ExtractionProcedureAnalysis> ProceduresOf(ExtractionModuleAnalysis analysis, ModuleParseResult parse)
        => [.. (parse.SyntaxTree?.Children ?? []).OfType<MemberDeclarationNode>().Where(member => member is not ExternalMemberDeclarationNode)
            .Select(member => analysis.Procedure(member.Name, member.MemberKind)).OfType<ExtractionProcedureAnalysis>()];

    private static string Title(DeclareAsClassPlan plan)
        => plan.ClassName is { } className ? Format("DeclareAsClass_Title", plan.Variable, className) : Format("DeclareAsClass_TitleOfNoClass", plan.Variable);

    // why a plan is refused, in the language of the user interface.
    internal static string? RefusalOf(DeclareAsClassPlan plan)
        => plan.Refusal is { } refusal
            ? Format($"DeclareAsClassRefusal_{refusal.Kind}", plan.Variable, refusal.Line,
                refusal.Classes.IsDefaultOrEmpty ? null : string.Join(", ", refusal.Classes.Select(each => $"'{each}'")))
            : null;

    private static string Format(string key, params object?[] arguments)
        => string.Format(CultureInfo.CurrentUICulture, Messages.GetString(key, CultureInfo.CurrentUICulture) ?? key, arguments);
}
