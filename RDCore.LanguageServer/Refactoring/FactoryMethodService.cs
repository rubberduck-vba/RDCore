using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Services.Refactoring.ExtractMethod;
using RDCore.LanguageServer.Services.Refactoring.FactoryMethod;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Formatting;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using System.Globalization;
using System.Resources;

namespace RDCore.LanguageServer.Refactoring;

/// <summary>
/// Add Factory Method, as a client asks it of a range of a document: a <c>Public Function Create</c> of a class module that has a default instance
/// (<see cref="FactoryMethod"/>).
/// </summary>
internal interface IFactoryMethodService
{
    /// <summary>
    /// The factory method offered at a range: its title, and why it is refused. None when the range is on neither the class's <c>VB_PredeclaredId</c> nor its
    /// <c>VB_Name</c> attribute, or the class has no default instance.
    /// </summary>
    /// <param name="documentUri">The document of a class module.</param>
    /// <param name="range">The range: on the line of the attribute.</param>
    /// <param name="token">A token that cancels the parses.</param>
    Task<FactoryMethodOffer?> OfferAsync(Uri documentUri, SourceRange range, CancellationToken token);

    /// <summary>
    /// The edit that writes the factory method offered at a range, indented and verified on a copy of the module; why it is not written when it is refused, or
    /// when the copy does not pass its check.
    /// </summary>
    /// <param name="documentUri">The document of a class module.</param>
    /// <param name="range">The range: on the line of the attribute.</param>
    /// <param name="token">A token that cancels the parses.</param>
    Task<FactoryMethodAnswer> AddAsync(Uri documentUri, SourceRange range, CancellationToken token);
}

/// <summary>
/// A factory method offered at a range.
/// </summary>
/// <param name="Title">Its title, in the language of the user interface.</param>
/// <param name="Target">Where the attribute it is offered at is written.</param>
/// <param name="Refusal">Why it is refused, in the language of the user interface; <see langword="null"/> when it is not.</param>
internal sealed record class FactoryMethodOffer(string Title, SourceRange Target, string? Refusal);

/// <summary>
/// The edits that write the factory method, or why they are not written.
/// </summary>
/// <param name="Document">The document.</param>
/// <param name="Version">The version of the document the edits were made from; <see langword="null"/> when it is not known.</param>
/// <param name="Edits">The edits; <see langword="null"/> when the factory is not written.</param>
/// <param name="Refusal">Why it is not written, in the language of the user interface; <see langword="null"/> when it is.</param>
internal sealed record class FactoryMethodAnswer(Uri Document, int? Version, IReadOnlyList<RefactorTextEdit>? Edits, string? Refusal);

internal sealed class FactoryMethodService(IRenameService rename, IParsingClientService parsing, IOptions<SdkAppOptions> options) : IFactoryMethodService
{
    private static readonly ResourceManager Messages = new(
        "RDCore.LanguageServer.Services.Refactoring.FactoryMethod.FactoryMethodMessages", typeof(FactoryMethodService).Assembly);

    /// <summary>
    /// The refusal of a factory method whose document has changed since it was offered.
    /// </summary>
    public static string DocumentChanged() => Format("FactoryMethod_DocumentChanged");

    public async Task<FactoryMethodOffer?> OfferAsync(Uri documentUri, SourceRange range, CancellationToken token)
        => await PlannedAsync(documentUri, range, token) is { Plan: { } plan }
            ? new FactoryMethodOffer(Format("FactoryMethod_Title", plan.ClassName), plan.Target, plan.Refusal is { } refusal ? RefusalOf(plan, refusal) : null)
            : null;

    public async Task<FactoryMethodAnswer> AddAsync(Uri documentUri, SourceRange range, CancellationToken token)
    {
        if (await PlannedAsync(documentUri, range, token) is not { Plan: { } plan, Part: { } part, Module: { } module })
        {
            return new FactoryMethodAnswer(documentUri, null, null, Format("FactoryMethod_Nothing"));
        }

        var version = module.Document.Version;
        if (plan.Refusal is { } refusal || plan.Edit is not { } edit)
        {
            return new FactoryMethodAnswer(documentUri, version, null, RefusalOf(plan, plan.Refusal!.Value));
        }

        // the function is indented as the user indents the code, then the module is parsed and bound again as the edit leaves it.
        var source = module.Source;
        var edits = ModuleIndenter.IndentWritten(
            source, [edit], await ParseAsync(module, DeclarationEdits.ApplyTo(source, [edit]), token), options.Value.Formatting.ToOptions());
        var text = DeclarationEdits.ApplyTo(source, edits);
        return Verified(part, module, plan, text, await ParseAsync(module, text, token), edits) is { } failure
            ? new FactoryMethodAnswer(documentUri, version, null, failure)
            : new FactoryMethodAnswer(documentUri, version, edits, null);
    }

    private sealed record class Planned(FactoryMethodPlan? Plan, RenameWorkspace.ProjectPart? Part, RenameWorkspace.DocumentModule? Module);

    // the plan of the class module of the workspace at a range.
    private async Task<Planned?> PlannedAsync(Uri documentUri, SourceRange range, CancellationToken token)
    {
        if (await rename.ComposeAsync(token) is not { } workspace
            || workspace.DocumentAt(documentUri, new OmniSharp.Extensions.LanguageServer.Protocol.Models.Position(range.Start.Line, range.Start.Character))
                is not ({ } part, { } module)
            || BasicProgramText.IsProgram(module.Document.Id.Uri.GetFileSystemPath())
            || part.Context.Modules.FirstOrDefault(candidate => candidate.Key == module.Key) is not { } source)
        {
            return null;
        }

        return new Planned(FactoryMethod.Plan(part.Context, source, module.Parse, range), part, module);
    }

    // the edits verified on the project composed again with the module as they leave it: it parses; every name it had refers to what it referred to; it has no
    // compile error it did not have, in its declarations or in the function written; and the class has the function.
    private static string? Verified(
        RenameWorkspace.ProjectPart part, RenameWorkspace.DocumentModule module, FactoryMethodPlan plan, string text, ModuleParseResult parse,
        IReadOnlyList<RefactorTextEdit> edits)
    {
        var name = plan.ClassName;
        if (!parse.IsSuccess || parse.SyntaxTree is null || part.Recompose is not { } recompose)
        {
            return Format("FactoryMethodVerification_DoesNotParse", name);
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
        if (BindingCheck.Changes(part.Context, after, new Dictionary<string, IReadOnlyList<RefactorTextEdit>> { [module.Key] = edits })
            .FirstOrDefault(change => change.Kind is not BindingChangeKind.Written) is { } changed)
        {
            return Format("FactoryMethodVerification_Rebinds", name, locate(changed.Module, changed.Before!.Value.Start));
        }

        if (NameOccurrences.SymbolOf(part.Context, new SemanticId(module.Module)) is not SDK.Model.Symbols.VBClassModuleSymbol before
            || NameOccurrences.SymbolOf(after, new SemanticId(module.Module)) is not SDK.Model.Symbols.VBClassModuleSymbol edited)
        {
            return Format("FactoryMethodVerification_DoesNotParse", name);
        }

        // an error is new when there are more of its kind than there were.
        var errorsBefore = ErrorsOf(before, module.Parse, part.Context).CountBy(error => error.ErrorId).ToDictionary();
        var analysis = ExtractionModuleAnalysis.Of(module.Module, text, parse, after.Resolver, after.ScopeTree, after.DeadTestOf(parse));
        if (analysis.Procedure(FactoryMethod.Name, MemberKind.Function) is not { } written)
        {
            return Format("FactoryMethodVerification_DoesNotParse", name);
        }

        var errorsAfter = ErrorsOf(edited, parse, after).Concat(written.Model.CompileErrors).ToArray();
        return errorsAfter.CountBy(error => error.ErrorId).FirstOrDefault(count => count.Value > errorsBefore.GetValueOrDefault(count.Key))
                is { Key: var newError, Value: > 0 }
            ? Format("FactoryMethodVerification_NewError", name, errorsAfter.First(error => error.ErrorId == newError).Description)
            : null;
    }

    // what is wrong with a class module's declarations: what its syntax shows, and what its symbols do, bound in the workspace.
    private static IEnumerable<VBCompileErrorInfo> ErrorsOf(SDK.Model.Symbols.VBClassModuleSymbol type, ModuleParseResult parse, RenameContext context)
    {
        var blocks = ConditionalCompilationBlocks.Of(parse.PrecompilerTrivia);
        return parse.SyntaxTree is { } tree
            ? [.. DeclarationStaticSemanticsEvaluator.CheckSyntax(tree, blocks, new StaticSemanticsOptions(DeadAt: context.DeadTestOf(parse))),
                .. ReservedNameStaticSemantics.CheckSyntax(tree),
                .. DeclarationStaticSemanticsEvaluator.Evaluate(type, [.. type.Members], context.Resolver)]
            : [];
    }

    private async Task<ModuleParseResult> ParseAsync(RenameWorkspace.DocumentModule module, string text, CancellationToken token)
        => module.PartOf(await parsing.ParseFragmentAsync(module.Document.Id.Uri.ToUri(), text, token)) with { Designer = module.Parse.Designer };

    private static string RefusalOf(FactoryMethodPlan plan, FactoryMethodRefusalKind refusal)
        => Format($"FactoryMethodRefusal_{refusal}", plan.ClassName, plan.Clash ?? FactoryMethod.Name);

    private static string Format(string key, params object?[] arguments)
        => string.Format(CultureInfo.CurrentUICulture, Messages.GetString(key, CultureInfo.CurrentUICulture) ?? key, arguments);
}
