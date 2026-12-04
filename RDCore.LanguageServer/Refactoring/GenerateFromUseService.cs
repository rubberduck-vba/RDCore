using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Services.Refactoring.ExtractMethod;
using RDCore.LanguageServer.Services.Refactoring.GenerateFromUse;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Extensibility.Diagnostics;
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
/// Generate From Use (<see cref="RefactoringKinds.GenerateFromUse"/>), as a client asks it of the range of a compile error: what the code uses and nothing
/// declares, written from the way the code uses it (<see cref="GenerateFromUsePlanner"/>).
/// </summary>
internal interface IGenerateFromUseService
{
    /// <summary>
    /// What is offered at a range: its title, and why it is refused. None where nothing at the range is generated.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="range">The range of the compile error.</param>
    /// <param name="token">A token that cancels the composition of the workspace.</param>
    Task<GenerateFromUseOffer?> OfferAsync(Uri documentUri, SourceRange range, CancellationToken token);

    /// <summary>
    /// The edits that write what the code uses at a range, verified on the modules as they leave them; why they are not made when it is refused, or when an
    /// edited module does not pass its check.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="range">The range of the compile error.</param>
    /// <param name="token">A token that cancels the composition of the workspace.</param>
    Task<GenerateFromUseAnswer> GenerateAsync(Uri documentUri, SourceRange range, CancellationToken token);
}

/// <summary>
/// What is offered at a range.
/// </summary>
/// <param name="Title">Its title, in the language of the user interface.</param>
/// <param name="Refusal">Why it is refused, in the language of the user interface; <see langword="null"/> when it is not.</param>
internal sealed record class GenerateFromUseOffer(string Title, string? Refusal);

/// <summary>
/// The edits that write what the code uses, or why they are not made.
/// </summary>
/// <param name="Version">The version of the document of the range that the edits were made from; <see langword="null"/> when it is not known.</param>
/// <param name="Edit">The edits of each document; <see langword="null"/> when they are not made.</param>
/// <param name="Refusal">Why they are not made, in the language of the user interface; <see langword="null"/> when they are.</param>
internal sealed record class GenerateFromUseAnswer(int? Version, RefactorWorkspaceEdit? Edit, string? Refusal);

internal sealed class GenerateFromUseService(IRenameService rename, IParsingClientService parsing, IDisabledDiagnostics? disabled = null)
    : IGenerateFromUseService
{
    private static readonly ResourceManager Messages = new(
        "RDCore.LanguageServer.Services.Refactoring.GenerateFromUse.GenerateFromUseMessages", typeof(GenerateFromUseService).Assembly);

    // RDC00201, which reports a declaration As Integer.
    private static readonly RDCoreDiagnosticCode IntegerDeclaration = new(RDCoreDiagnosticCode.CorePrefix, 201);

    /// <summary>
    /// The refusal of a generation whose document has changed since it was offered.
    /// </summary>
    public static string DocumentChanged() => Format("GenerateFromUse_DocumentChanged");

    public async Task<GenerateFromUseOffer?> OfferAsync(Uri documentUri, SourceRange range, CancellationToken token)
        => await PlannedAsync(documentUri, range, token) is { Plan: { } plan } ? new GenerateFromUseOffer(Title(plan), RefusalOf(plan)) : null;

    public async Task<GenerateFromUseAnswer> GenerateAsync(Uri documentUri, SourceRange range, CancellationToken token)
    {
        if (await PlannedAsync(documentUri, range, token) is not { Plan: { } plan, Part: var part, Module: var module })
        {
            return new GenerateFromUseAnswer(null, null, Format("GenerateFromUse_Nothing"));
        }

        var version = module.Document.Version;
        if (RefusalOf(plan) is { } refusal)
        {
            return new GenerateFromUseAnswer(version, null, refusal);
        }

        var edited = new List<(RenameWorkspace.DocumentModule Module, string Text, ModuleParseResult Parse, IReadOnlyList<RefactorTextEdit> Edits)>();
        foreach (var edit in plan.Edits)
        {
            if (part.Modules.FirstOrDefault(each => each.Key == edit.Module.Key) is not { } document)
            {
                return new GenerateFromUseAnswer(version, null, Format("GenerateFromUse_Nothing"));
            }

            var text = DeclarationEdits.ApplyTo(document.Source, edit.Edits);
            var parse = document.PartOf(await parsing.ParseFragmentAsync(document.Document.Id.Uri.ToUri(), text, token))
                with { Designer = document.Parse.Designer };
            edited.Add((document, text, parse, edit.Edits));
        }

        if (Verified(part, plan, edited) is { } failure)
        {
            return new GenerateFromUseAnswer(version, null, failure);
        }

        return new GenerateFromUseAnswer(version, new RefactorWorkspaceEdit
        {
            Documents = [.. edited.Select(each => new RefactorDocumentEdit
            {
                Uri = each.Module.Document.Id.Uri.ToUri(), Version = each.Module.Document.Version, Edits = each.Edits,
            })],
        }, null);
    }

    private sealed record class Planned(GenerateFromUsePlan? Plan, RenameWorkspace.ProjectPart Part, RenameWorkspace.DocumentModule Module);

    private async Task<Planned?> PlannedAsync(Uri documentUri, SourceRange range, CancellationToken token)
    {
        var at = new OmniSharp.Extensions.LanguageServer.Protocol.Models.Position(range.Start.Line, range.Start.Character);
        if (await rename.ComposeAsync(token) is not { } workspace
            || workspace.DocumentAt(documentUri, at) is not ({ } part, { } module)
            || part.Context.Modules.FirstOrDefault(candidate => candidate.Key == module.Key) is not { } source)
        {
            return null;
        }

        var start = module.ToModulePosition(at);
        var end = module.ToModulePosition(new OmniSharp.Extensions.LanguageServer.Protocol.Models.Position(range.End.Line, range.End.Character));
        ModuleParseResult? ParseOf(RenameModule each) => part.Modules.FirstOrDefault(document => document.Key == each.Key)?.Parse;
        var integerReported = disabled?.Codes.Contains(IntegerDeclaration) != true;
        return new Planned(
            GenerateFromUsePlanner.Plan(part.Context, source, new SourceRange(start, end), ParseOf, integerReported, Format("GenerateFromUse_TodoComment")),
            part, module);
    }

    // the edits verified on the project composed again with the modules as they leave them: each parses; every name each had refers to what it referred to,
    // but for a name that referred to nothing, which is what is generated for; and none has a compile error it did not have.
    private static string? Verified(
        RenameWorkspace.ProjectPart part, GenerateFromUsePlan plan,
        IReadOnlyList<(RenameWorkspace.DocumentModule Module, string Text, ModuleParseResult Parse, IReadOnlyList<RefactorTextEdit> Edits)> edited)
    {
        if (edited.Any(each => !each.Parse.IsSuccess || each.Parse.SyntaxTree is null) || part.Recompose is not { } recompose)
        {
            return Format("GenerateFromUseVerification_DoesNotParse", plan.Name, plan.Written);
        }

        var composition = recompose(edited.ToDictionary(each => each.Module.Key, each => each.Parse));
        var byKey = edited.ToDictionary(each => each.Module.Key);
        var after = part.Context with
        {
            Resolver = composition.Resolver,
            ScopeTree = composition.ScopeTree,
            Modules = [.. part.Context.Modules.Select(each => byKey.TryGetValue(each.Key, out var changed)
                ? new RenameModule(each.Module, changed.Parse.SyntaxTree!, changed.Text, changed.Parse.Designer)
                : each)],
        };

        var locate = RenameWorkspace.Locator(part);
        if (BindingCheck.Changes(part.Context, after, edited.ToDictionary(each => each.Module.Key, each => each.Edits))
            .FirstOrDefault(change => change.Kind is not BindingChangeKind.Written && change.Was is not null) is { } changed)
        {
            return Format("GenerateFromUseVerification_Rebinds", plan.Name, plan.Written, locate(changed.Module, changed.Before!.Value.Start));
        }

        foreach (var (module, text, parse, _) in edited)
        {
            var before = ExtractionModuleAnalysis.Of(module.Module, module.Source, module.Parse, part.Context.Resolver, part.Context.ScopeTree,
                part.Context.DeadTestOf(module.Parse));
            var analysis = ExtractionModuleAnalysis.Of(module.Module, text, parse, after.Resolver, after.ScopeTree, after.DeadTestOf(parse));
            if (EditedModuleCheck.Of(before, ProceduresOf(before, module.Parse), analysis, ProceduresOf(analysis, parse)) is { } problem)
            {
                return Format($"GenerateFromUseVerification_{problem.Kind}", plan.Name, plan.Written, problem.Detail);
            }
        }

        return null;
    }

    private static IReadOnlyList<ExtractionProcedureAnalysis> ProceduresOf(ExtractionModuleAnalysis analysis, ModuleParseResult parse)
        => [.. (parse.SyntaxTree?.Children ?? []).OfType<MemberDeclarationNode>().Where(member => member is not ExternalMemberDeclarationNode)
            .Select(member => analysis.Procedure(member.Name, member.MemberKind)).OfType<ExtractionProcedureAnalysis>()];

    private static string Title(GenerateFromUsePlan plan) => plan.Shape switch
    {
        GenerateFromUseShape.Variable => Format("GenerateFromUse_Variable", plan.Name, plan.Written),
        GenerateFromUseShape.Member when plan.ClassName is { } className => Format("GenerateFromUse_Member", plan.Name, plan.Written, className),
        _ => Format("GenerateFromUse_Procedure", plan.Name, plan.Written),
    };

    // why a plan is refused, in the language of the user interface.
    internal static string? RefusalOf(GenerateFromUsePlan plan)
        => plan.Refusal is { } refusal
            ? Format($"GenerateFromUseRefusal_{refusal.Kind}", plan.Name, plan.Written,
                refusal.Classes.IsDefaultOrEmpty ? null : string.Join(", ", refusal.Classes.Select(each => $"'{each}'")))
            : null;

    private static string Format(string key, params object?[] arguments)
        => string.Format(CultureInfo.CurrentUICulture, Messages.GetString(key, CultureInfo.CurrentUICulture) ?? key, arguments);
}
