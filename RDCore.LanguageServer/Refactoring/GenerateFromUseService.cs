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
using RDCore.SDK.Model.Symbols.Abstract;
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
    IRenameService rename, IParsingClientService parsing, IFileSystem fileSystem, IDisabledDiagnostics? disabled = null)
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
        if (await PlannedAsync(documentUri, range, written: true, created: false, token) is not
            { Plan: { } plan, Part: var part, Module: var module, Referencing: var referencing })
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

        if (Verified(part, plan.Name, plan.Written, edited, referencing: referencing) is { } failure)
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
        var kind = created.Kind is GeneratedModuleKind.StandardModule ? ModuleType.StdModule : ModuleType.ClassModule;
        var parse = await parsing.ParseFragmentAsync(file, created.Text, token);
        var module = new CreatedModule(file, SymbolUri.ProjectRootOf(planned.Module.Module), created.Name, kind, created.Text, parse);
        if (Verified(planned.Part, created.Name, null, [], module, planned.Referencing) is { } failure)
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
    // a file of its name in the folder. A use is named by the project that has it, which may reference the module's.
    private string? ModuleRefusalOf(Planned planned, GenerateModulePlan created, bool createsFiles)
    {
        if (created.Refusal is { } refusal)
        {
            var where = refusal.Where is var (module, at) ? planned.Workspace.Locator()(module, at) : null;
            return refusal.Kind switch
            {
                GenerateFromUseRefusalKind.MemberNotWritten => Format("GenerateFromUseRefusal_MemberNotWritten", created.Name, refusal.Member, where),
                GenerateFromUseRefusalKind.Implemented => Format("GenerateFromUseRefusal_Implemented", created.Name, where),
                GenerateFromUseRefusalKind.DefaultMember => Format("GenerateFromUseRefusal_DefaultMember", created.Name, where),
                GenerateFromUseRefusalKind.NotCreatable => Format("GenerateFromUseRefusal_NotCreatable", created.Name, where),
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
        return fileSystem.File.Exists(file) ? Format("GenerateFromUseRefusal_FileExists", created.Name, Path.GetFileName(file)) : null;
    }

    // what is planned at a range, in a project of the workspace and for the projects that reference it.
    private sealed record class Planned(
        GenerateFromUsePlan? Plan, IReadOnlyList<GenerateModulePlan> Modules, RenameWorkspace Workspace, RenameWorkspace.ProjectPart Part,
        RenameWorkspace.DocumentModule Module, IReadOnlyList<RenameWorkspace.ProjectPart> Referencing);

    // what is planned at a range: what is written in a module the code has, and the modules that may be created, each only when it is asked for; a module is
    // created from the uses of the projects that reference its project too.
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
        var referencing = workspace.ReferencingPartsOf(part);
        ModuleParseResult? ParseOf(RenameModule each) => part.Modules.Concat(referencing.SelectMany(other => other.Modules))
            .FirstOrDefault(document => document.Key == each.Key)?.Parse;
        var integerReported = disabled?.Codes.Contains(IntegerDeclaration) != true;
        var (asked, todo) = (new SourceRange(start, end), Format("GenerateFromUse_TodoComment"));
        return new Planned(
            written ? GenerateFromUsePlanner.Plan(part.Context, source, asked, ParseOf, integerReported, todo) : null,
            created
                ? GenerateFromUsePlanner.Modules(part.Context, source, asked, ParseOf, [.. referencing.Select(other => other.Context)], part.Project,
                    integerReported, todo)
                : [],
            workspace, part, module, referencing);
    }

    // a module an edit creates: its file, the root of the project of the asking module, its name and kind, its text, and the parse of it.
    private sealed record class CreatedModule(Uri File, Uri Root, string Name, ModuleType Kind, string Text, ModuleParseResult Parse);

    // the edits verified on the project composed again with the modules as they leave them, and with the module they create: each parses; every name of the
    // project refers to what it referred to, but for a name that referred to nothing, which is what is generated for; no edited module has a compile error it
    // did not have; a created module has none, and nor does a module that writes its name. Each project that references it is composed again with the
    // project as the edits leave it: no name the edits write refers to something else in it, and no module of it that writes the name has a new error.
    private static string? Verified(
        RenameWorkspace.ProjectPart part, string name, string? written,
        IReadOnlyList<(RenameWorkspace.DocumentModule Module, string Text, ModuleParseResult Parse, IReadOnlyList<RefactorTextEdit> Edits)> edited,
        CreatedModule? created = null, IReadOnlyList<RenameWorkspace.ProjectPart>? referencing = null)
    {
        string Say(string key, object? detail = null) => Format(key, name, written, detail);
        if (edited.Any(each => !each.Parse.IsSuccess || each.Parse.SyntaxTree is null) || part.Recompose is not { } recompose
            || created is not null && (!created.Parse.IsSuccess || created.Parse.SyntaxTree is null))
        {
            return Say("GenerateFromUseVerification_DoesNotParse");
        }

        var added = created is null
            ? null
            : ParsedModules.Of(created.Root, created.File, created.Parse, created.Name, created.Kind)[0];
        var composition = recompose(edited.ToDictionary(each => each.Module.Key, each => each.Parse),
            created is null ? null : [.. ParsedModules.PartsOf(created.File, created.Parse, created.Name, created.Kind)]);
        var module = added is null ? null : new RenameModule(added.Uri, added.Parse.SyntaxTree!, created!.Text);
        var byKey = edited.ToDictionary(each => each.Module.Key);
        var after = part.Context with
        {
            Resolver = composition.Resolver,
            ScopeTree = composition.ScopeTree,
            Modules =
            [
                .. part.Context.Modules.Select(each => byKey.TryGetValue(each.Key, out var changed)
                    ? new RenameModule(each.Module, changed.Parse.SyntaxTree!, changed.Text, changed.Parse.Designer)
                    : each),
                .. module is null ? Array.Empty<RenameModule>() : [module],
            ],
        };

        // a created module is one edit, the whole of its text: every name it declares or refers to is bound in every module, before and after.
        var edits = edited.ToDictionary(each => each.Module.Key, each => each.Edits);
        if (module is not null)
        {
            edits[module.Key] = [new RefactorTextEdit { NewText = created!.Text }];
        }

        // each module as it was, if it was, and as it is after: the edited ones; a created one and, for it, each other module that writes a name the edits
        // declare at module level (its name, a member a standard module makes global, a module variable). The edits only insert: a module they do not
        // touch binds otherwise, or has a new error, only through such a name. S8's plan declares its one name.
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase) { name };
        names.UnionWith(created?.Parse.SyntaxTree?.Children.Select(node => node switch
        {
            MemberDeclarationNode member => member.Name,
            VariableDeclarationNode variable => variable.Name,
            _ => null,
        }).OfType<string>() ?? []);
        var checkedModules = new List<CheckedModule>();
        checkedModules.AddRange(edited.Select(each
            => new CheckedModule(each.Module.Module, (each.Module.Source, each.Module.Parse), each.Text, each.Parse)));
        if (added is not null)
        {
            checkedModules.Add(new CheckedModule(added.Uri, null, created!.Text, added.Parse));
            checkedModules.AddRange(Writing(part, names).Where(each => !edited.Any(changed => changed.Module.Module == each.Module)));
        }

        if (Checked(part, after, BindingCheck.Changes(part.Context, after, edits), checkedModules, Say) is { } failure)
        {
            return failure;
        }

        // a project that references this one, bound to it as the edits leave it: none of its modules is edited, but a name the edits declare can refer to
        // something else in it (a Public member, ahead of a project it references after this one), and each module that writes one is checked.
        if (referencing is not { Count: > 0 } || part.Project is not { } project || composition.Symbols is not { } symbols)
        {
            return null;
        }

        var given = new Dictionary<string, IReadOnlyList<Symbol>>(StringComparer.OrdinalIgnoreCase) { [project] = symbols };
        foreach (var other in referencing)
        {
            if (other.Recompose is not { } again)
            {
                continue;
            }

            var bound = again(new Dictionary<string, ModuleParseResult>(), null, given);
            var otherAfter = other.Context with { Resolver = bound.Resolver, ScopeTree = bound.ScopeTree };
            if (Checked(other, otherAfter, BindingCheck.Changes(other.Context, otherAfter, names), [.. Writing(other, names)], Say) is { } refused)
            {
                return refused;
            }
        }

        return null;
    }

    // a module checked as it was, if it was, and as it is after an edit.
    private sealed record class CheckedModule(Uri Module, (string Source, ModuleParseResult Parse)? Before, string Text, ModuleParseResult Parse);

    // the modules of a project that write one of the names an edit declares or refers to, which it may bind anew.
    private static IEnumerable<CheckedModule> Writing(RenameWorkspace.ProjectPart part, IReadOnlySet<string> names)
        => part.Modules.Where(each => each.Parse.SyntaxTree is { } tree && names.Any(name => GenerateFromUsePlanner.Writes(tree, name)))
            .Select(each => new CheckedModule(each.Module, (each.Source, each.Parse), each.Source, each.Parse));

    // a project as an edit leaves it: every name refers to what it referred to (its binding changes), but for a name that referred to nothing; no module
    // checked has a compile error it did not have.
    private static string? Checked(RenameWorkspace.ProjectPart part, RenameContext after, IReadOnlyList<BindingChange> changes,
        IReadOnlyList<CheckedModule> modules, Func<string, object?, string> say)
    {
        if (changes.FirstOrDefault(change => change.Kind is not BindingChangeKind.Written && change.Was is not null) is { } changed)
        {
            return say("GenerateFromUseVerification_Rebinds", RenameWorkspace.Locator(part)(changed.Module, changed.Before!.Value.Start));
        }

        foreach (var (uri, was, text, parse) in modules)
        {
            var before = was is var (source, parsed)
                ? ExtractionModuleAnalysis.Of(uri, source, parsed, part.Context.Resolver, part.Context.ScopeTree, part.Context.DeadTestOf(parsed))
                : null;
            var analysis = ExtractionModuleAnalysis.Of(uri, text, parse, after.Resolver, after.ScopeTree, after.DeadTestOf(parse));
            if (EditedModuleCheck.Of(before, before is null ? [] : ProceduresOf(before, was!.Value.Parse), analysis, ProceduresOf(analysis, parse)) is
                { } problem)
            {
                return say($"GenerateFromUseVerification_{problem.Kind}", problem.Detail);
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
