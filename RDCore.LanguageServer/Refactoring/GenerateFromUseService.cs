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
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using System.Globalization;
using System.IO.Abstractions;
using System.Resources;

namespace RDCore.LanguageServer.Refactoring;

/// <summary>
/// Generate From Use (<see cref="RefactoringKinds.GenerateFromUse"/>), as a client asks it of the range of a compile error: what the code uses and nothing
/// declares, written from the way the code uses it (<see cref="GenerateFromUsePlanner"/>).
/// </summary>
internal interface IGenerateFromUseService
{
    /// <summary>
    /// What is offered at a range: what is written in a module the code has, then each kind of module that may be created, each with its title and why it
    /// is refused. None where nothing at the range is generated.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="range">The range of the compile error.</param>
    /// <param name="createsFiles">Whether the client creates a file and tells the server, which a module it creates needs.</param>
    /// <param name="token">A token that cancels the composition of the workspace.</param>
    Task<IReadOnlyList<GenerateFromUseOffer>> OfferAsync(Uri documentUri, SourceRange range, bool createsFiles, CancellationToken token);

    /// <summary>
    /// The edits that write what the code uses at a range, verified on the modules as they leave them; why they are not made when it is refused, or when an
    /// edited module does not pass its check.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="range">The range of the compile error.</param>
    /// <param name="module">The kind of module created, as it was offered; <see langword="null"/> for what is written in a module the code has.</param>
    /// <param name="createsFiles">Whether the client creates a file and tells the server, which a module it creates needs.</param>
    /// <param name="token">A token that cancels the composition of the workspace.</param>
    Task<GenerateFromUseAnswer> GenerateAsync(Uri documentUri, SourceRange range, GeneratedModuleKind? module, bool createsFiles, CancellationToken token);
}

/// <summary>
/// What is offered at a range.
/// </summary>
/// <param name="Title">Its title, in the language of the user interface.</param>
/// <param name="Refusal">Why it is refused, in the language of the user interface; <see langword="null"/> when it is not.</param>
/// <param name="Module">The kind of module it creates; <see langword="null"/> for what it writes in a module the code has.</param>
internal sealed record class GenerateFromUseOffer(string Title, string? Refusal, GeneratedModuleKind? Module = null);

/// <summary>
/// The edits that write what the code uses, or why they are not made.
/// </summary>
/// <param name="Version">The version of the document of the range that the edits were made from; <see langword="null"/> when it is not known.</param>
/// <param name="Edit">The edits of each document; <see langword="null"/> when they are not made.</param>
/// <param name="Refusal">Why they are not made, in the language of the user interface; <see langword="null"/> when they are.</param>
internal sealed record class GenerateFromUseAnswer(int? Version, RefactorWorkspaceEdit? Edit, string? Refusal);

internal sealed class GenerateFromUseService(
    IRenameService rename, IParsingClientService parsing, IDisabledDiagnostics? disabled = null, IFileSystem? fileSystem = null)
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

    private readonly IFileSystem _fileSystem = fileSystem ?? new FileSystem();

    public async Task<IReadOnlyList<GenerateFromUseOffer>> OfferAsync(Uri documentUri, SourceRange range, bool createsFiles, CancellationToken token)
    {
        if (await PlannedAsync(documentUri, range, written: true, created: true, token) is not { } planned)
        {
            return [];
        }

        var offers = new List<GenerateFromUseOffer>();
        if (planned.Plan is { } plan)
        {
            offers.Add(new GenerateFromUseOffer(Title(plan), RefusalOf(plan)));
        }

        offers.AddRange(planned.Modules.Select(each
            => new GenerateFromUseOffer(Format($"GenerateFromUse_{each.Kind}", each.Name), ModuleRefusalOf(planned, each, createsFiles), each.Kind)));
        return offers;
    }

    public async Task<GenerateFromUseAnswer> GenerateAsync(
        Uri documentUri, SourceRange range, GeneratedModuleKind? module, bool createsFiles, CancellationToken token)
    {
        if (module is not { } kind)
        {
            return await GenerateAsync(documentUri, range, token);
        }

        return await PlannedAsync(documentUri, range, written: false, created: true, token) is { } planned
            && planned.Modules.FirstOrDefault(each => each.Kind == kind) is { } created
            ? await CreateAsync(planned, created, createsFiles, token)
            : new GenerateFromUseAnswer(null, null, Format("GenerateFromUse_Nothing"));
    }

    // the edits that write what the code uses at a range in the modules the code has.
    private async Task<GenerateFromUseAnswer> GenerateAsync(Uri documentUri, SourceRange range, CancellationToken token)
    {
        if (await PlannedAsync(documentUri, range, written: true, created: false, token) is not { Plan: { } plan, Part: var part, Module: var module })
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

    // a module written from the uses of a name, as its file in the folder of the asking document: the edit creates the file, then writes the module's text in
    // it from its start. The project file is the server's to update, when the client tells it the file is created (workspace/didCreateFiles).
    private async Task<GenerateFromUseAnswer> CreateAsync(Planned planned, GenerateModulePlan created, bool createsFiles, CancellationToken token)
    {
        var version = planned.Module.Document.Version;
        if (ModuleRefusalOf(planned, created, createsFiles) is { } refusal)
        {
            return new GenerateFromUseAnswer(version, null, refusal);
        }

        var file = FileOf(planned, created);
        var parse = await parsing.ParseFragmentAsync(file, created.Text, token);
        if (VerifiedModule(planned.Part, created, file, parse) is { } failure)
        {
            return new GenerateFromUseAnswer(version, null, failure);
        }

        return new GenerateFromUseAnswer(version, new RefactorWorkspaceEdit
        {
            Created = [file],
            Documents = [new RefactorDocumentEdit { Uri = file, Version = null, Edits = [new RefactorTextEdit { Range = default, NewText = created.Text }] }],
        }, null);
    }

    // the file of a module that is created: in the folder of the asking document, named as the module, .bas for a standard module and .cls for a class.
    private static Uri FileOf(Planned planned, GenerateModulePlan created)
        => new(planned.Module.Document.Id.Uri.ToUri(),
            Uri.EscapeDataString(created.Name + (created.Kind is GeneratedModuleKind.StandardModule ? ".bas" : ".cls")));

    // why a module is not created, in the language of the user interface: what its uses refuse, a client that does not tell the server it creates a file, or
    // a file of its name in the folder.
    private string? ModuleRefusalOf(Planned planned, GenerateModulePlan created, bool createsFiles)
    {
        if (created.Refusal is { } refusal)
        {
            var where = refusal.Where is var (module, at) ? RenameWorkspace.Locator(planned.Part)(module, at) : null;
            return refusal.Kind switch
            {
                GenerateFromUseRefusalKind.MemberNotWritten => Format("GenerateFromUseRefusal_MemberNotWritten", created.Name, refusal.Member, where),
                GenerateFromUseRefusalKind.Implemented => Format("GenerateFromUseRefusal_Implemented", created.Name, where),
                GenerateFromUseRefusalKind.NameTooLong => Format("GenerateFromUseRefusal_NameTooLong", created.Name),

                // a member's own refusal names the member, as it does in a module the code has.
                _ => Format($"GenerateFromUseRefusal_{refusal.Kind}", refusal.Member ?? created.Name, refusal.Keyword, null),
            };
        }

        if (!createsFiles)
        {
            return Format("GenerateFromUseRefusal_NoFileCreation", created.Name);
        }

        var file = FileOf(planned, created).LocalPath;
        return _fileSystem.File.Exists(file) ? Format("GenerateFromUseRefusal_FileExists", created.Name, Path.GetFileName(file)) : null;
    }

    // the module verified on the project composed again with it: it parses; every name of the project refers to what it referred to, but for a name that
    // referred to nothing, which is what the module is created for; it has no compile error, and the modules that use it have none they did not have.
    private static string? VerifiedModule(RenameWorkspace.ProjectPart part, GenerateModulePlan created, Uri file, ModuleParseResult parse)
    {
        if (!parse.IsSuccess || parse.SyntaxTree is null || part.Recompose is not { } recompose || part.Context.Modules.Count == 0)
        {
            return Format("GenerateFromUseVerification_DoesNotParse", created.Name);
        }

        var kind = created.Kind is GeneratedModuleKind.StandardModule ? ModuleType.StdModule : ModuleType.ClassModule;
        var added = ParsedModules.Of(SymbolUri.ProjectRootOf(part.Context.Modules[0].Module), file, parse, created.Name, kind)[0];
        var composition = recompose(new Dictionary<string, ModuleParseResult>(), [.. ParsedModules.PartsOf(file, parse, created.Name, kind)]);
        var module = new RenameModule(added.Uri, added.Parse.SyntaxTree!, created.Text);
        var after = part.Context with { Resolver = composition.Resolver, ScopeTree = composition.ScopeTree, Modules = [.. part.Context.Modules, module] };

        // the module is one edit, the whole of its text: every name it declares or refers to is bound in every module of the project, before and after.
        var edits = new Dictionary<string, IReadOnlyList<RefactorTextEdit>> { [module.Key] = [new RefactorTextEdit { NewText = created.Text }] };
        if (BindingCheck.Changes(part.Context, after, edits)
            .FirstOrDefault(change => change.Kind is not BindingChangeKind.Written && change.Was is not null) is { } changed)
        {
            var where = RenameWorkspace.Locator(part)(changed.Module, changed.Before!.Value.Start);
            return Format("GenerateFromUseVerification_Rebinds", created.Name, null, where);
        }

        var analysis = ExtractionModuleAnalysis.Of(added.Uri, created.Text, added.Parse, after.Resolver, after.ScopeTree, after.DeadTestOf(added.Parse));
        if (EditedModuleCheck.Of(null, [], analysis, ProceduresOf(analysis, added.Parse)) is { } problem)
        {
            return Format($"GenerateFromUseVerification_{problem.Kind}", created.Name, null, problem.Detail);
        }

        // a module that writes the name has no compile error it did not have.
        foreach (var user in part.Modules.Where(each => each.Parse.SyntaxTree is { } tree && GenerateFromUsePlanner.Writes(tree, created.Name)))
        {
            var before = ExtractionModuleAnalysis.Of(user.Module, user.Source, user.Parse, part.Context.Resolver, part.Context.ScopeTree,
                part.Context.DeadTestOf(user.Parse));
            var now = ExtractionModuleAnalysis.Of(user.Module, user.Source, user.Parse, after.Resolver, after.ScopeTree, after.DeadTestOf(user.Parse));
            if (EditedModuleCheck.Of(before, ProceduresOf(before, user.Parse), now, ProceduresOf(now, user.Parse)) is { } used)
            {
                return Format($"GenerateFromUseVerification_{used.Kind}", created.Name, null, used.Detail);
            }
        }

        return null;
    }

    private sealed record class Planned(
        GenerateFromUsePlan? Plan, IReadOnlyList<GenerateModulePlan> Modules, RenameWorkspace.ProjectPart Part, RenameWorkspace.DocumentModule Module);

    // what is planned at a range: what is written in a module the code has, and the modules that may be created, each only when it is asked for.
    private async Task<Planned?> PlannedAsync(Uri documentUri, SourceRange range, bool written, bool created, CancellationToken token)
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
        var (asked, todo) = (new SourceRange(start, end), Format("GenerateFromUse_TodoComment"));
        return new Planned(
            written ? GenerateFromUsePlanner.Plan(part.Context, source, asked, ParseOf, integerReported, todo) : null,
            created ? GenerateFromUsePlanner.Modules(part.Context, source, asked, ParseOf, integerReported, todo) : [],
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
