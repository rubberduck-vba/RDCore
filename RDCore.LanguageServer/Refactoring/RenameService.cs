using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Forms.Xaml;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Services.Refactoring;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using RDCore.SDK.Forms;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.SDK.Model.Symbols;
using RDCore.Symbols;
using RDCore.Runtime.LanguageCore.Refactoring;
using System.Text.RegularExpressions;
using LspRange = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.LanguageServer.Refactoring;

/// <summary>
/// What a rename request is answered with: the answer, or why there is none, said for the reader.
/// </summary>
/// <param name="Value">The answer.</param>
/// <param name="Refusal">Why there is none, in the language of the reader.</param>
/// <param name="Questions">
/// What a client that does not take change annotations asks its user before it is sent the edits that need confirming, one question for each annotation
/// (<see cref="RenameWorkspace.InString"/>, <see cref="RenameWorkspace.LateBoundBacked"/>, <see cref="RenameWorkspace.LateBound"/>); none when there are none.
/// </param>
internal sealed record class RenameAnswer<T>(T? Value, string? Refusal, IReadOnlyList<RenameQuestion>? Questions = null) where T : class
{
    /// <summary>
    /// Whether the user is asked to confirm the edits of an annotation.
    /// </summary>
    /// <param name="annotation">The annotation of the edits.</param>
    public bool Asks(ChangeAnnotationIdentifier annotation) => Questions?.Any(question => question.Annotation == annotation) == true;

    /// <summary>The answer, or the error response that says why there is none.</summary>
    public T ValueOrRefusal() => Value ?? throw new RpcErrorException(ErrorCodes.RequestFailed, error: null!, Refusal ?? string.Empty);
}

/// <summary>
/// What a user is asked before the edits of one annotation of a rename are sent, by a client that does not ask it itself.
/// </summary>
/// <param name="Annotation">The annotation of the edits.</param>
/// <param name="Message">The question, in the language of the reader.</param>
/// <param name="Rename">The answer that renames the name there too.</param>
/// <param name="Leave">The answer that renames the symbol and leaves those edits out.</param>
internal sealed record class RenameQuestion(ChangeAnnotationIdentifier Annotation, string Message, string Rename, string Leave);

/// <summary>
/// A lens above the name of a member a document declares, in the text of the document (<see cref="SymbolLenses.In(RenameContext, RenameModule)"/>).
/// </summary>
/// <param name="Range">The name of the member.</param>
/// <param name="Kind">What the lens counts or says.</param>
/// <param name="Implemented">
/// Of an <see cref="SymbolLensKind.Implements"/> lens, the interface and the member the procedure implements, and where the member is declared.
/// </param>
internal sealed record class WorkspaceLens(LspRange Range, SymbolLensKind Kind, (string Interface, string Member, Location Declaration)? Implemented = null)
{
    /// <summary>
    /// Of a <see cref="SymbolLensKind.Handles"/> lens, the class and the event that calls the procedure, and where the event is declared: null for an event
    /// no document of the workspace declares.
    /// </summary>
    public (string Class, string Event, Location? Declaration)? Handled { get; init; }
}

/// <summary>
/// The text of an RDForms form's document that a request has with it, which may not be the one that is open or saved.
/// </summary>
/// <param name="Path">The path of the document's file.</param>
/// <param name="Text">The whole text.</param>
internal sealed record class SentForm(string Path, string Text)
{
    /// <summary>
    /// Whether it is the text of the file at a path.
    /// </summary>
    public bool IsAt(string path) => string.Equals(Path, path, WorkspacePaths.Comparison);
}

/// <summary>
/// Renames a symbol of the workspace (<strong>LSP 3.17</strong> §Rename Request, §Prepare Rename Request): the names that refer to it in every document,
/// and no other name (<see cref="SymbolRename"/>).
/// </summary>
/// <remarks>
/// The workspace is composed from the parse of each document as the server holds it (the text the client last sent), each project among the libraries and the
/// projects it references, as the symbols of the workspace are (<see cref="IReferencedProjectService.Compose"/>).
/// </remarks>
internal sealed class RenameService(
    IWorkspaceDocumentService documents,
    IParsingClientService parsing,
    IReferencedProjectService referencedProjects,
    IReferencedLibraryService referencedLibraries,
    IOptions<SdkAppOptions> options,
    ILogger<RenameService> logger,
    IWorkspaceProjects workspaceProjects,
    WorkspaceCompositionCache? compositions = null,
    StagedFiles? stagedFiles = null,
    ModuleLiveBranches? liveBranches = null,
    ILibrarySource? librarySource = null,
    OpenFormDocuments? openForms = null,
    KeptProjects? keptProjects = null)
{
    // the workspace as it was composed last, for as long as no document changed: a prepared rename, the rename and the code actions of a line are of one.
    private readonly WorkspaceCompositionCache _compositions = compositions ?? new();

    /// <summary>
    /// What a rename at a position of a document would rename: the name there, and the name it is declared with.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="position">A position in the name, in the text of the document.</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <param name="client">
    /// What the client said it can do, as it initialized: a UserForm's control is renamed only for a client that takes the replacement of the form's .frx
    /// (<see cref="WorkspaceEditExtensions.TakesFileReplacement"/>). None when it is not known, which is a client that does not.
    /// </param>
    /// <returns>The name, or why it is not renamed.</returns>
    public async Task<RenameAnswer<PlaceholderRange>> PrepareAsync(
        Uri documentUri, Position position, CancellationToken token, ClientCapabilities? client = null)
        => await ComposeAsync(token) is { } workspace
            ? workspace.Prepare(documentUri, position, client.TakesFileReplacement())
            : RenameWorkspace.NoName<PlaceholderRange>();

    /// <summary>
    /// The edits that rename the symbol named at a position of a document.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="position">A position in the name, in the text of the document.</param>
    /// <param name="newName">The new name.</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <param name="client">What the client said it can do, as it initialized, as <see cref="PrepareAsync"/> reads it.</param>
    /// <returns>
    /// The edits, of every document whose text changes, or why there are none. A UserForm's control is renamed in the form's .frx too: the new file is
    /// staged beside it (<see cref="StagedFiles"/>), and the edit puts it in place before it edits any text.
    /// </returns>
    public async Task<RenameAnswer<WorkspaceEdit>> RenameAsync(Uri documentUri, Position position, string newName, CancellationToken token,
        ClientCapabilities? client = null)
    {
        var answer = await ComposeAsync(token) is { } workspace
            ? workspace.Rename(documentUri, position, newName, client.TakesFileReplacement())
            : RenameWorkspace.NoName<WorkspaceEdit>();
        if (answer.Value is { } edit && logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug("✏️ Renamed to '{newName}': {count} name(s) in {documents} document(s).",
                newName, edit.DocumentChanges?.Sum(change => change.TextDocumentEdit?.Edits.Count() ?? 0), edit.DocumentChanges?.Count());
        }

        return answer;
    }

    /// <summary>
    /// The workspace as a rename works it out: every document the server holds, parsed and composed. What is asked of it is answered for the text of each
    /// document as it is now: a request that asks several things composes it once.
    /// </summary>
    /// <param name="token">A token that cancels the parses.</param>
    /// <param name="sent">
    /// The text of a form's document a request has with it, which is read in the place of the one that is open or saved: an edit of the document is of this
    /// text, and has a version only when it is the text that is open. None to read each document as it is open.
    /// </param>
    /// <returns>The workspace; <see langword="null"/> when the server holds none.</returns>
    public async Task<RenameWorkspace?> ComposeAsync(CancellationToken token, SentForm? sent = null)
    {
        // the text a client just told of is composed once for all that is asked of it, as the one it has open.
        var newer = sent is not null && openForms?.Of(sent.Path)?.Text != sent.Text ? sent : null;
        // read before the documents are. A request with a text of its own asks of another workspace than the one that is kept.
        var kept = newer is null ? keptProjects?.Now() : null;
        var lone = documents.GetOpenLoneDocuments().ToList();
        var hasWorkspace = !string.IsNullOrEmpty(documents.WorkspaceRoot);
        if (!hasWorkspace && lone.Count == 0)
        {
            return null;
        }

        // the project the server runs, then the others: each is composed of its own modules, so that a name resolves in the project of the module that writes it.
        List<RenameWorkspace.ProjectPart> parts = [];
        if (hasWorkspace)
        {
            string[] roots = [documents.WorkspaceRoot, .. workspaceProjects.Projects.Skip(1).Select(other => other.Root)];

            RenameWorkspace.ProjectPart?[] asBefore = [.. roots.Select(root => kept?.ProjectAt(root))];

            // a project is bound among the projects it references as they were parsed last (ProjectModules.Collect), so with several, every document is parsed
            // before any project is composed: a use of a name of a project parsed after it would be bound to nothing.
            if (roots.Length > 1 && asBefore.Contains(null))
            {
                foreach (var document in roots.SelectMany(root => documents.GetProjectDocuments(root)).ToList())
                {
                    await parsing.ParseDocumentAsync(document.Id.Uri.ToUri(), token);
                }
            }

            foreach (var (root, before) in roots.Zip(asBefore))
            {
                var part = before ?? await ComposeProjectAsync(root, token, newer);
                if (before is null)
                {
                    kept?.Keep(part);
                }

                parts.Add(part);
            }
        }

        // a document that is a module of no project is a project of its own, of its own module: a name of it is renamed there, and nowhere else.
        foreach (var document in lone)
        {
            parts.Add(await ComposeProjectAsync(document.ProjectRoot, string.Empty, [document], token, newer));
        }

        var described = hasWorkspace ? SymbolUri.Root(documents.WorkspaceRoot) : lone[0].ProjectRoot;
        return new RenameWorkspace(parts)
        {
            IsOpen = documents.IsOpen, OpenForm = path => newer?.IsAt(path) == true ? (newer.Text, null) : openForms?.Of(path),
            ProjectFileEdit = ProjectFileEditOf, Stage = stagedFiles is null ? null : stagedFiles.Stage,
            Libraries = librarySource,
            Described = library => referencedLibraries.DescribedSymbolsOf(described, library),
        };
    }

    // the edit that renames the workspace's project of a name in its project file, where the text writes the name; none when the file cannot be read, or
    // writes no name.
    private TextDocumentEdit? ProjectFileEditOf(string project, string newName)
    {
        if (workspaceProjects.Projects.FirstOrDefault(candidate => string.Equals(candidate.Project.ProjectInfo.Name, project, StringComparison.OrdinalIgnoreCase)) is not { } owner)
        {
            return null;
        }

        var path = Path.Combine(owner.Root, ProjectFile.FileName);
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "📁 The project file {Path} could not be read: the project is renamed in its code only.", path);
            return null;
        }

        return ProjectFile.NameRangeIn(text) is { } range
            ? new TextDocumentEdit
            {
                TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = DocumentUri.FromFileSystemPath(path) },
                Edits = new TextEditContainer(new TextEdit
                {
                    Range = new LspRange(range.Start.Line, range.Start.Character, range.End.Line, range.End.Character),
                    NewText = newName,
                }),
            }
            : null;
    }

    // a form's controls are declared by its document, which the client may have open with another text than the saved one the parse read: the workspace is
    // composed of the form as it is open. A text that cannot be read keeps the controls of the parse, and the rename of one then finds no place for it in the
    // text.
    private SDK.Model.AST.ModuleParseResult WithOpenForm(WorkspaceDocument document, SDK.Model.AST.ModuleParseResult parse, SentForm? newer)
    {
        var path = document.Id.Uri.GetFileSystemPath();
        if (!ProjectModuleKinds.IsRDFormsModule(path))
        {
            return parse;
        }

        var form = FormDesigner.RDFormsDocumentOf(path);
        return newer?.IsAt(form) == true ? Read(newer.Text) : openForms?.ParseOf(form, parse, Read) ?? parse;

        SDK.Model.AST.ModuleParseResult Read(string text)
            => FormDesigner.Read(document.RelativePath, document.Text, System.Text.Encoding.UTF8.GetBytes(text), out _) is { } designer
                ? parse with { Designer = designer }
                : parse;
    }

    private Task<RenameWorkspace.ProjectPart> ComposeProjectAsync(string root, CancellationToken token, SentForm? newer)
        => ComposeProjectAsync(SymbolUri.Root(root), root, documents.GetProjectDocuments(root), token, newer);

    // the project of the documents, addressed under the root: a folder's, or the address of the one document of a project of its own
    // (WorkspaceDocument.ProjectRoot).
    private async Task<RenameWorkspace.ProjectPart> ComposeProjectAsync(
        Uri workspaceRoot, string root, IEnumerable<WorkspaceDocument> projectDocuments, CancellationToken token, SentForm? newer)
    {
        var modules = new List<RenameWorkspace.DocumentModule>();
        var parts = new List<ModulePart>();
        var unread = new List<ParsedModule>();
        var asSaved = true;
        var withoutTree = new List<WorkspaceDocument>();
        foreach (var document in projectDocuments)
        {
            var chosen = await parsing.ParseDocumentAsync(document.Id.Uri.ToUri(), token);
            // the editor reads the module as written; the one predicate of the split-block refusal is whether the program reads it otherwise
            // (MS-VBAL §3.4).
            var saved = chosen.First ?? chosen;
            var parse = WithOpenForm(document, saved, newer);
            asSaved &= ReferenceEquals(parse, saved);
            if (parse.SyntaxTree is null)
            {
                unread.Add(new ParsedModule(SymbolUri.Module(workspaceRoot, document.Name), document.Name, ParsingClientService.ModuleTypeOf(document), parse));
                withoutTree.Add(document);
                continue;
            }

            // the document's modules: its own, then each block's, each with its part of the parse and the document's text, whose positions they have. The
            // parts are what the modules of the project are assembled from.
            var source = ParsingClientService.ModuleSourceOf(document);
            var file = document.Id.Uri.ToUri();
            var type = ParsingClientService.ModuleTypeOf(document);
            var written = ParsedModules.PartsOf(file, parse, document.Name, type);
            foreach (var (module, part) in ParsedModules.Of(workspaceRoot, file, parse, document.Name, type).Zip(written))
            {
                if (module.Parse.SyntaxTree is not null)
                {
                    // a block's module is named in its header, where its name is written (BlockModule.NameRange).
                    var nameRange = module.Range is { } block ? parse.BlockModules.FirstOrDefault(written => written.Range == block)?.NameRange : null;
                    modules.Add(new(document, module.Uri, module.Kind, module.Parse, source)
                    {
                        Range = module.Range, NameRange = nameRange, Part = part, Split = chosen.First is not null,
                        DeadBranchesIn = reparse => liveBranches?.DeadBranchesIn(reparse),
                    });
                    parts.Add(part);
                }
            }
        }

        // the project is composed of the modules assembled, as the host composes it: one module at each address, each symbol written in its module's
        // document (WorkspaceSymbol.DocumentUri), its names bound among what it references.
        var (assembled, _) = ParsedModule.Assemble(workspaceRoot, parts);
        // this is the project as it is, often before the sync of an edit composes it, so it takes the place of the previous such composition. Not with a split
        // block, which is read as written here and by its live lines in the sync, nor with a form's document that is open with another text than the saved one
        // the sync reads: the two compositions would replace each other at every turn.
        var asItIs = asSaved && !modules.Any(module => module.Split);
        var composition = referencedProjects.Compose(workspaceRoot, root, assembled, _compositions, token, asItIs: asItIs);

        // the project again, some of its modules parsed from other texts (by the key of each, RenameModule.Key), and modules it does not have added: what an edit
        // of them would be composed as, which the cache does not keep.
        WorkspaceComposition Recompose(IReadOnlyDictionary<string, SDK.Model.AST.ModuleParseResult> edited, IReadOnlyList<ModulePart>? added,
            IReadOnlyDictionary<string, IReadOnlyList<Symbol>>? referenced)
        {
            var (reassembled, _) = ParsedModule.Assemble(workspaceRoot, modules.Select(module
                => edited.TryGetValue(module.Key, out var parse) ? module.Part! with { Parse = parse } : module.Part!).Concat(added ?? []));
            return referencedProjects.Compose(workspaceRoot, root, reassembled, referenced: referenced);
        }

        var context = new RenameContext(composition.Resolver, composition.ScopeTree,
            [.. modules.Select(module => new RenameModule(module.Module, module.Parse.SyntaxTree!, module.Source, module.Parse.Designer)
            {
                IsBlock = module.Range is not null,
                HeaderName = module.NameRange,
            })],
            new StaticEnvironment(options.Value.Environment.Is64Bit))
        {
            DeadTestOf = parse => liveBranches?.DeadTestFor(parse),
            Language = options.Value.Workspace.SupportedLanguage,
        };
        return new RenameWorkspace.ProjectPart(context, modules, Recompose)
        {
            Root = root,
            Project = referencedProjects.NameOf(root),
            ProjectInfo = root.Length == 0 ? new()
                : workspaceProjects.Projects.FirstOrDefault(each => WorkspacePaths.Same(each.Root, root))?.Project.ProjectInfo ?? new(),
            References = [.. referencedProjects.ProjectsReferencedBy(root).Select(each => each.Name)],
            Composed = new(composition, [.. assembled, .. unread]),
            WithoutTree = withoutTree,
        };
    }
}

/// <summary>
/// The workspace, composed for renames (<see cref="RenameService.ComposeAsync"/>), and the document of each of its modules: what a client asks of it is in
/// the text of the document, which for a program of the platform's BASIC is its lines and not the module they are the body of (<see cref="BasicProgramText"/>).
/// </summary>
internal sealed class RenameWorkspace
{
    /// <summary>
    /// A project composed again with some of its modules parsed from other texts, by the key of each (<see cref="RenameModule.Key"/>), the
    /// modules it does not have that an edit creates, and the symbols an edit gives projects it references, by the name of each.
    /// </summary>
    internal delegate WorkspaceComposition Recomposition(
        IReadOnlyDictionary<string, SDK.Model.AST.ModuleParseResult> edited, IReadOnlyList<ModulePart>? added = null,
        IReadOnlyDictionary<string, IReadOnlyList<Symbol>>? referenced = null);

    /// <summary>
    /// A project, composed: what its modules resolve in, the document of each, and the project composed again with some of its modules parsed from other
    /// texts (<see cref="Recomposition"/>), or <see langword="null"/> for a project that is composed of nothing else.
    /// </summary>
    internal sealed record class ProjectPart(RenameContext Context, IReadOnlyList<DocumentModule> Modules, Recomposition? Recompose = null)
    {
        /// <summary>
        /// The project's folder; empty for a document of no project.
        /// </summary>
        public string Root { get; init; } = string.Empty;

        /// <summary>
        /// The project's name, as its project file gives it; none when no file gives one.
        /// </summary>
        public string? Project { get; init; }

        /// <summary>
        /// The project, as its project file describes it; an empty one for a document of no project.
        /// </summary>
        public RDCoreProject ProjectInfo { get; init; } = new();

        /// <summary>
        /// The names of the projects of the workspace it references (<see cref="IReferencedProjectService.ProjectsReferencedBy"/>).
        /// </summary>
        public IReadOnlyList<string> References { get; init; } = [];

        /// <summary>
        /// What the project's names are bound in; none for a project that is composed of no documents.
        /// </summary>
        public ComposedProject? Composed { get; init; }

        /// <summary>
        /// The documents of the project that have no syntax tree: what their text names is not known.
        /// </summary>
        public IReadOnlyList<WorkspaceDocument> WithoutTree { get; init; } = [];
    }

    /// <summary>
    /// A project's composition, and the modules it was made of, with those that have no tree and that it leaves out.
    /// </summary>
    internal sealed record class ComposedProject(WorkspaceComposition Composition, IReadOnlyList<ParsedModule> Modules);

    /// <summary>
    /// The projects of the workspace that reference a project: those whose names its code is bound among.
    /// </summary>
    /// <param name="part">The project.</param>
    internal IReadOnlyList<ProjectPart> ReferencingPartsOf(ProjectPart part)
        => part.Project is { } name
            ? [.. _parts.Where(other => !ReferenceEquals(other, part) && other.References.Contains(name, StringComparer.OrdinalIgnoreCase))]
            : [];

    // the projects that reference a project, directly or through another, the nearest first and each once: a project reaches the objects of one it does not
    // reference itself (Tools.MakeChart().Title).
    private List<ProjectPart> ReferencingAtAnyDepth(ProjectPart part)
    {
        List<ProjectPart> all = [part];
        for (var index = 0; index < all.Count; index++)
        {
            all.AddRange([.. ReferencingPartsOf(all[index]).Where(other => !all.Any(known => ReferenceEquals(known, other)))]);
        }

        return all[1..];
    }

    // why a rename that would leave the old name in a project that references this one is refused, with the project and the place of the first such use, or of
    // the first place that could be one. No project is composed for it. A document of no project is referenced by none. A name written in another case is
    // the same name.
    private string? RefusalElsewhere(ProjectPart part, DocumentModule module, RenameTarget target, string newName)
    {
        if (module.Document.IsLone || string.Equals(target.Name, newName, StringComparison.OrdinalIgnoreCase)
            || ReferencingAtAnyDepth(part) is not { Count: > 0 } referencing
            || RenameElsewhere.SharedSymbolsOf(part.Context, target) is not { Count: > 0 } symbols)
        {
            return null;
        }

        foreach (var other in referencing)
        {
            string PlaceOf(string place) => other.Project is { } project ? $"{project}, {place}" : place;
            if (RenameElsewhere.UseIn(other.Context, symbols, target.Name) is { } use)
            {
                var place = PlaceOf(Locator(other)(use.Module, use.Position));
                return use.IsKnown ? RenameElsewhere.Message(target.Name, place) : Unknown(place);
            }

            foreach (var document in other.WithoutTree)
            {
                if (Written(target.Name).Match(document.Text) is { Success: true } written)
                {
                    var before = document.Text[..written.Index];
                    return Unknown(PlaceOf($"{document.FileName} {before.Count(character => character == '\n') + 1}:{written.Index - before.LastIndexOf('\n')}"));
                }
            }
        }

        return null;

        string Unknown(string place) => RefactoringTitles.RenameRefusal(RenameRefusalKind.Unresolved, target.Name, where: place);
    }

    // a name as a whole word of a text.
    private static Regex Written(string name)
        => new($@"(?<![^\W_]){Regex.Escape(name)}(?![^\W_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// How a place in a module of any project of the workspace is named (<see cref="Locator(ProjectPart)"/>): by the project that has the module.
    /// </summary>
    internal Func<Uri, SourcePosition, string> Locator() => (module, position) => Locator(PartOf(module) ?? _parts[0])(module, position);

    /// <summary>
    /// The project and the module of a document; <see langword="null"/> for a document of no project.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    internal (ProjectPart Part, DocumentModule Module)? DocumentOf(Uri documentUri) => ModuleOf(documentUri) is { } module ? (PartOf(module), module) : null;

    /// <summary>
    /// The project and the module a position of a document is in: the block whose lines hold it, or else the document's own module (<see cref="ModuleAt"/>).
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="position">The position, in the document's text.</param>
    internal (ProjectPart Part, DocumentModule Module)? DocumentAt(Uri documentUri, Position position)
        => ModuleAt(documentUri, position) is { } module ? (PartOf(module), Editable(module)) : null;

    // Only a refactoring finds its module by DocumentAt: the choke point every refactoring goes through (offers, prepare and apply requests, resolves) for the
    // first arm of SplitRefusal (MS-VBAL §3.4). The refusal is the request's error, with the SDK's message.
    internal DocumentModule Editable(DocumentModule module)
        => module.Split
            ? throw new RpcErrorException(
                ErrorCodes.RequestFailed, error: null!, SplitMessageOf(PartOf(module), module, SymbolUri.ModuleNameOf(module.Module))!)
            : module;

    // the message of SplitRefusal, which every refactoring that reads or edits a module the program reads from its live lines refuses with.
    internal static string? SplitMessageOf(ProjectPart part, DocumentModule at, string name, IEnumerable<DocumentModule>? edited = null)
        => SplitRefusal(part, at, name, edited)?.ToMessage(Locator(part));

    // the projects of the workspace, the primary one first; a document is asked of the first that has it, which is the project that loaded it first. A file that
    // several projects list is a module of each, and each project's copy of it resolves in that project.
    private readonly IReadOnlyList<ProjectPart> _parts;

    // the project the server runs, where there is a workspace, then the others, then the documents of no project, each a project of its own.
    internal IReadOnlyList<ProjectPart> Parts => _parts;

    internal RenameWorkspace(RenameContext context, IReadOnlyList<DocumentModule> modules) : this([new ProjectPart(context, modules)])
    {
    }

    internal RenameWorkspace(IReadOnlyList<ProjectPart> parts)
    {
        _parts = parts;
    }

    // whether the client has the document open, and so knows its version: an edit of a document it has not opened names no version.
    internal Func<TextDocumentIdentifier, bool> IsOpen { get; init; } = static _ => true;

    // the text and version of an RDForms form's document that the client has open, by the path of its file (OpenFormDocuments).
    internal Func<string, (string Text, int? Version)?> OpenForm { get; init; } = static _ => null;

    // what the workspace's libraries describe: the class CreateObject creates by its ProgID, and the symbols of a library's description by its name. A hover
    // says the classes an object may be of from them (NameCandidates).
    internal ILibrarySource? Libraries { get; init; }

    internal Func<string, IReadOnlyList<Symbol>>? Described { get; init; }

    // the edit that renames the workspace's project of a name in its project file, given the project and its new name; none by default.
    internal Func<string, string, TextDocumentEdit?> ProjectFileEdit { get; init; } = static (_, _) => null;

    // writes a file's new content beside it, given the file, what it was made of and the content, for the edit to put in its place; none for a workspace
    // that writes no file, which renames no UserForm control.
    internal StageFile? Stage { get; init; }

    internal delegate StagedFile? StageFile(DocumentUri target, ReadOnlySpan<byte> original, ReadOnlySpan<byte> content);

    // the project a module of a document is in, which its names resolve in.
    private ProjectPart PartOf(DocumentModule module) => _parts.First(part => part.Modules.Any(candidate => ReferenceEquals(candidate, module)));

    // the project a module (by its address, root#Name) is in.
    private ProjectPart? PartOf(Uri module) => _parts.FirstOrDefault(part => part.Modules.Any(candidate => candidate.Module.AbsoluteUri == module.AbsoluteUri));

    internal static RenameAnswer<T> NoName<T>() where T : class => new(null, new RenameRefusal(RenameRefusalKind.NoName, string.Empty).ToMessage());

    /// <summary>
    /// Why an edit is refused because a module is read from its live lines by the program and as written by the editor (<strong>MS-VBAL §3.4</strong>): the
    /// editor's bindings of a module whose blocks a <c>#If</c> branch splits are not the program's, and an edit made from them could miss an occurrence.
    /// </summary>
    /// <param name="part">The project the edit is in.</param>
    /// <param name="at">The module the edit is asked at.</param>
    /// <param name="name">The name the edit is about.</param>
    /// <param name="edited">The modules the edit writes in, other than where it is asked.</param>
    /// <returns>The refusal; <see langword="null"/> where no module it reads or edits is split.</returns>
    internal static RenameRefusal? SplitRefusal(ProjectPart part, DocumentModule at, string name, IEnumerable<DocumentModule>? edited = null)
        => at.Split || edited?.Any(module => module.Split) == true
            || part.Modules.Any(module => module.Split && DeclarationUsage.WordsOf(module.Source).Contains(name, StringComparer.OrdinalIgnoreCase))
            ? new RenameRefusal(RenameRefusalKind.SplitBlock, name)
            : null;

    /// <summary>What a rename at a position of a document would rename.</summary>
    public RenameAnswer<PlaceholderRange> Prepare(Uri documentUri, Position position, bool replacesFiles = false)
    {
        if (ModuleAt(documentUri, position) is not { } module)
        {
            return NoName<PlaceholderRange>();
        }

        var part = PartOf(module);
        var preparation = Prepared(part, module, position, replacesFiles);
        return preparation.Target is { } target
            ? new(new PlaceholderRange { Range = module.ToTextRange(target.Range), Placeholder = target.Name }, null)
            : new(null, Say(part, preparation.Refusal!));
    }

    // what a rename at a position renames: a UserForm's control only for a client that puts its .frx back when the edit fails.
    private static RenamePreparation Prepared(ProjectPart part, DocumentModule module, Position position, bool replacesFiles)
        => Allowed(part, module, SymbolRename.Prepare(part.Context, module.Module, module.ToModulePosition(position), module.WrittenIn), replacesFiles);

    private static RenamePreparation Allowed(ProjectPart part, DocumentModule module, RenamePreparation preparation, bool replacesFiles)
    {
        if (preparation.Target is not { } target)
        {
            return preparation;
        }

        if (SplitRefusal(part, module, target.Name) is { } split)
        {
            return new(null, split);
        }

        // a block's module is named in its header: one whose header's name is not found is not a rename target.
        if (part.Modules.Any(candidate
            => candidate.Range is not null && candidate.NameRange is null && target.Symbols.Contains(new SemanticId(candidate.Module))))
        {
            return new(null, new RenameRefusal(RenameRefusalKind.NoName, target.Name));
        }

        return !replacesFiles && SymbolRename.IsUserFormControl(part.Context, target)
            ? new(null, new RenameRefusal(RenameRefusalKind.FileChangeNotUndoable, target.Name))
            : preparation;
    }

    /// <summary>The edits that rename the symbol named at a position of a document to <paramref name="newName"/>.</summary>
    public RenameAnswer<WorkspaceEdit> Rename(Uri documentUri, Position position, string newName, bool replacesFiles = false)
    {
        if (ModuleAt(documentUri, position) is not { } module)
        {
            return NoName<WorkspaceEdit>();
        }

        var part = PartOf(module);
        return Rename(part, module, Prepared(part, module, position, replacesFiles), newName);
    }

    /// <summary>
    /// The edits that rename an RDForms form, or a control its document declares, to <paramref name="newName"/>: those of a rename of its name in the code.
    /// </summary>
    /// <param name="document">The form's document.</param>
    /// <param name="control">The control's name; <see langword="null"/> for the form.</param>
    /// <param name="newName">The new name.</param>
    /// <returns>The edits, or why there are none; <see langword="null"/> when no module is there, or it has no such control.</returns>
    public RenameAnswer<WorkspaceEdit>? RenameForm(SentForm document, string? control, string newName)
    {
        if (FormOf(document) is not (var part, var module) || ClassOf(part, module) is not { } form)
        {
            return null;
        }

        return (Symbol?)(control is null ? form : ControlOf(form, control)) is { } symbol
            && part.Context.Modules.FirstOrDefault(candidate => candidate.Is(module.Module, module.WrittenIn)) is { } source
            ? Rename(part, module, Allowed(part, module, SymbolRename.Prepare(part.Context, source, symbol), replacesFiles: false), newName)
            : null;
    }

    /// <summary>
    /// The project and the module of an RDForms form's document; <see langword="null"/> when no project has the module, or it has no syntax tree.
    /// </summary>
    internal (ProjectPart Part, DocumentModule Module)? FormOf(SentForm document)
        => _parts.SelectMany(part => part.Modules).FirstOrDefault(module => module.Range is null && IsTheFormOf(module.Document, document)) is { } module
            ? (PartOf(module), module)
            : null;

    /// <summary>
    /// The module of an RDForms form's document that a project has and that has no syntax tree.
    /// </summary>
    internal WorkspaceDocument? UnreadFormOf(SentForm document)
        => _parts.SelectMany(part => part.WithoutTree).FirstOrDefault(module => IsTheFormOf(module, document));

    private static bool IsTheFormOf(WorkspaceDocument module, SentForm document)
        => module.Id.Uri.GetFileSystemPath() is var path && ProjectModuleKinds.IsRDFormsModule(path) && document.IsAt(FormDesigner.RDFormsDocumentOf(path));

    /// <summary>
    /// The project whose folder is <paramref name="root"/>.
    /// </summary>
    internal ProjectPart? PartAt(string root) => _parts.FirstOrDefault(part => part.Root.Length > 0 && WorkspacePaths.Same(part.Root, root));

    /// <summary>
    /// The class of a module, as its project is composed.
    /// </summary>
    internal static VBClassModuleSymbol? ClassOf(ProjectPart part, DocumentModule module)
        => NameOccurrences.SymbolOf(part.Context, new SemanticId(module.Module)) as VBClassModuleSymbol;

    /// <summary>
    /// The control of a form's document, among the members of its class.
    /// </summary>
    internal static VBTypeMemberSymbol? ControlOf(VBClassModuleSymbol form, string name)
        => form.Members.FirstOrDefault(member => member.GetProperty(SymbolProperties.DesignerControl)
            && string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase));

    private RenameAnswer<WorkspaceEdit> Rename(ProjectPart part, DocumentModule module, RenamePreparation preparation, string newName)
    {
        if (preparation.Target is not { } target)
        {
            return new(null, Say(part, preparation.Refusal!));
        }

        var plan = SymbolRename.Plan(part.Context, target, newName);
        if (!plan.IsValid)
        {
            return new(null, Say(part, plan.Refusal!));
        }

        if (RefusalElsewhere(part, module, target, newName) is { } elsewhere)
        {
            return new(null, elsewhere);
        }

        // a control is named outside the module's text too. A UserForm's is in its form's .frx, which the edit replaces before it edits any text: the file is
        // set aside, the new one staged beside it is put in its place, and the file set aside is deleted once every other change is made (StagedFile). No
        // step renames a file over another, so a client that undoes a failed edit puts the .frx back. An RDForms form's is in its .xaml, a text that is
        // edited as one.
        StagedFile? frx = null;
        WorkspaceEditDocumentChange? xaml = null;
        if (plan.Control is { } control)
        {
            var form = part.Modules.First(candidate => candidate.Module.AbsoluteUri == control.Form.AbsoluteUri);
            var path = form.Document.Id.Uri.GetFileSystemPath();
            if (ProjectModuleKinds.IsRDFormsModule(path))
            {
                xaml = ControlNameEditOf(form, control.Name, newName);
                if (xaml is null)
                {
                    var document = Path.GetFileName(FormDesigner.RDFormsDocumentOf(path));
                    return new(null, Say(part, new RenameRefusal(RenameRefusalKind.FormDocumentNotRead, control.Name, document)));
                }
            }
            else
            {
                var (staged, refusal) = ReplacedFrxOf(part, control.Form, control.Name, newName);
                if (staged is null)
                {
                    return new(null, Say(part, refusal!));
                }

                frx = staged;
            }
        }

        var changes = frx is null ? DocumentChangesOf(part, plan.Edits) : frx.Installing().Concat(DocumentChangesOf(part, plan.Edits));
        if (xaml is { } renamedInDocument)
        {
            changes = changes.Append(renamedInDocument);
        }

        // the user confirms what a string says, and which member a late-bound access calls: a client that takes change annotations asks them; one that does
        // not is asked for, before it is sent the edit.
        var annotations = new Dictionary<ChangeAnnotationIdentifier, ChangeAnnotation>();
        var questions = new List<RenameQuestion>();
        var locate = Locator(part);
        if (plan.Edits.Where(edit => edit.IsInString).ToList() is [var firstString, ..] inStrings)
        {
            annotations[InString] = new ChangeAnnotation
            {
                Label = RefactoringTitles.RenameInStringLabel(),
                Description = RefactoringTitles.RenameInStringDescription(target.Name),
                NeedsConfirmation = true,
            };
            var firstPlace = locate(firstString.Document ?? firstString.Module, firstString.Range.Start);
            questions.Add(new(InString, RefactoringTitles.RenameInStringQuestion(target.Name, inStrings.Count, firstPlace),
                RefactoringTitles.RenameInStringRename(), RefactoringTitles.RenameInStringLeave()));
        }

        // a late-bound access that what is known of the object backs is told apart from one that is only possible. A label, which is no symbol, has none.
        foreach (var (annotation, isBacked) in new[] { (LateBoundBacked, true), (LateBound, false) })
        {
            if (plan.Edits.Where(edit => edit.IsLateBound && edit.IsBacked == isBacked).ToList() is [var firstAccess, ..] lateBound
                && target.Symbols is [var renamed, ..])
            {
                var className = SymbolUri.ModuleNameOf(renamed.Uri);
                annotations[annotation] = new ChangeAnnotation
                {
                    Label = RefactoringTitles.RenameLateBoundLabel(className, isBacked),
                    Description = RefactoringTitles.RenameLateBoundDescription(target.Name, className, isBacked),
                    NeedsConfirmation = true,
                };
                var question = RefactoringTitles.RenameLateBoundQuestion(target.Name, className, isBacked, lateBound.Count,
                    locate(firstAccess.Document ?? firstAccess.Module, firstAccess.Range.Start));
                questions.Add(new(annotation, question, RefactoringTitles.RenameLateBoundRename(), RefactoringTitles.RenameLateBoundLeave()));
            }
        }

        // a module's file named after it is renamed with it, after its text is edited (LSP 3.17 RenameFile); the module is named by its VB_Name, so a client
        // that does not rename files is sent the rest of the edit (RenameHandler). The file of a block's module is its file's own module's, and stays.
        if (plan.Module is { } renamedModule && part.Modules.FirstOrDefault(candidate => candidate.Module.AbsoluteUri == renamedModule.AbsoluteUri) is { } file
            && file.Range is null)
        {
            // edited where it is, before any file is renamed: a client that does not rename files is sent it too, as it is sent a .frm's Begin line.
            if (DocumentNameEditOf(file, target.Name, newName) is { } documentName)
            {
                changes = changes.Append(documentName);
            }

            if (FileRenameOf(file, target.Name, newName) is { } renameFile)
            {
                // a designer's companion file (Dialog.frx, Board.xaml) is renamed with it, then its text names the new one where it names it. Neither file is
                // renamed over one that exists: the client refuses the edit, and the text does not name a file it was not renamed to.
                if (CompanionOf(file, newName) is { } companion)
                {
                    renameFile = renameFile with { Options = new RenameFileOptions { Overwrite = false, IgnoreIfExists = false } };
                    changes = changes
                        .Append(new WorkspaceEditDocumentChange(renameFile))
                        .Append(new WorkspaceEditDocumentChange(companion.Rename));
                    if (companion.Names.Count > 0)
                    {
                        changes = changes.Append(new WorkspaceEditDocumentChange(new TextDocumentEdit
                        {
                            TextDocument = new OptionalVersionedTextDocumentIdentifier { Uri = renameFile.NewUri },
                            Edits = new TextEditContainer(companion.Names.Select(range => new TextEdit { Range = file.ToTextRange(range), NewText = companion.NewName })),
                        }));
                    }
                }
                else
                {
                    changes = changes.Append(new WorkspaceEditDocumentChange(renameFile));
                }
            }
        }

        // a project is renamed in its project file too, where the file writes its name (ProjectFile.NameRangeIn).
        if (plan.Project is { } project && ProjectFileEdit(project, newName) is { } projectFile)
        {
            changes = changes.Append(new WorkspaceEditDocumentChange(projectFile));
        }

        if (frx is not null)
        {
            changes = changes.Append(frx.Removing());
        }

        var workspaceEdit = new WorkspaceEdit
        {
            DocumentChanges = new Container<WorkspaceEditDocumentChange>(changes),
            ChangeAnnotations = annotations.Count == 0 ? null : annotations,
        };
        return new(workspaceEdit, null, questions.Count == 0 ? null : questions);
    }

    // the file of that name in the folder of a document, as the client spells the document's URI (its drive letter, its escapes).
    private static DocumentUri Sibling(DocumentUri document, string fileName)
        => DocumentUri.From(new Uri(document.ToUri(), Uri.EscapeDataString(fileName)));

    // the file of a module, when its name is the module's, renamed to the new name; a file of that name that is there already is left as it is, and so is the
    // module's file.
    private static RenameFile? FileRenameOf(DocumentModule module, string oldName, string newName)
    {
        var path = module.Document.Id.Uri.GetFileSystemPath();
        if (!string.Equals(Path.GetFileNameWithoutExtension(path), oldName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // overwrite is left out: VS Code skips a rename onto a file that exists only when the edit does not say overwrite at all.
        return new RenameFile
        {
            OldUri = module.Document.Id.Uri,
            NewUri = Sibling(module.Document.Id.Uri, newName + Path.GetExtension(path)),
            Options = new RenameFileOptions { IgnoreIfExists = true },
        };
    }

    // the form's .frx with the control renamed in it (MSFormsWriter), staged beside it; or why it is not: a workspace that writes no file, a .frx the form
    // does not name beside it or the server could not read, one that changed since it was read, or one the writer does not rename the control in.
    private (StagedFile? Staged, RenameRefusal? Refusal) ReplacedFrxOf(ProjectPart part, Uri form, string name, string newName)
    {
        var module = part.Modules.First(candidate => candidate.Module.AbsoluteUri == form.AbsoluteUri);
        var reference = CompanionNamedBy(module.Source);
        if (Stage is not { } stage || reference is null || Path.GetFileName(reference.FileName) != reference.FileName || module.Document.Companion.IsEmpty)
        {
            return (null, new(RenameRefusalKind.UserFormControl, name));
        }

        byte[] renamed;
        try
        {
            renamed = MSFormsWriter.RenameControl(module.Document.Companion.Span, name, newName);
        }
        catch (Exception refused) when (refused is ArgumentException or NotSupportedException or MSFormsFormatException)
        {
            return (null, new(RenameRefusalKind.UserFormControlNotWritten, name, refused.Message));
        }

        return stage(Sibling(module.Document.Id.Uri, reference.FileName), module.Document.Companion.Span, renamed) is { } staged
            ? (staged, null)
            : (null, new(RenameRefusalKind.UserFormControl, name));
    }

    // an RDForms form's document names the form it holds, which follows the module's name. Its root comes first of the places that name it.
    private WorkspaceEditDocumentChange? DocumentNameEditOf(DocumentModule module, string oldName, string newName)
    {
        if (!ProjectModuleKinds.IsRDFormsModule(module.Document.Id.Uri.GetFileSystemPath())
            || FormDocumentOf(module) is not { } document
            || !string.Equals(FormXaml.Read(document.Text).Form?.Root.Name, oldName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return FormDocumentEditOf(module, document.Version, [FormXaml.NameRangesOf(document.Text, oldName)[0]], newName);
    }

    // every place an RDForms form's document names a control of the form, renamed; none when the document cannot be read as it is, or names no such control.
    // The root's name is the form's, which a control can have too: it stays.
    private WorkspaceEditDocumentChange? ControlNameEditOf(DocumentModule module, string oldName, string newName)
    {
        if (FormDocumentOf(module) is not { } document)
        {
            return null;
        }

        var root = FormXaml.Read(document.Text).Form?.Root.Name;
        var names = FormXaml.NameRangesOf(document.Text, oldName)
            .Skip(string.Equals(root, oldName, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ToList();
        if (names.Count == 0)
        {
            return null;
        }

        return FormDocumentEditOf(module, document.Version, names, newName);
    }

    // the text of an RDForms form's document: the one the client has open, at its version; else the saved file's, which has none. Null where there is neither.
    private (string Text, int? Version)? FormDocumentOf(DocumentModule module)
    {
        if (OpenForm(FormDesigner.RDFormsDocumentOf(module.Document.Id.Uri.GetFileSystemPath())) is { } open)
        {
            return (open.Text, open.Version);
        }

        if (module.Document.Companion.IsEmpty)
        {
            return null;
        }

        return (ProjectModuleKinds.ReadText(module.Document.Companion.ToArray()), null);
    }

    internal static DocumentUri FormDocumentUriOf(DocumentModule module)
        => Sibling(module.Document.Id.Uri, Path.GetFileName(FormDesigner.RDFormsDocumentOf(module.Document.Id.Uri.GetFileSystemPath())));

    private static WorkspaceEditDocumentChange FormDocumentEditOf(
        DocumentModule module, int? version, IReadOnlyList<FormXamlNameRange> names, string newName)
        => new(new TextDocumentEdit
        {
            TextDocument = new OptionalVersionedTextDocumentIdentifier
            {
                Uri = FormDocumentUriOf(module),
                Version = version,
            },
            Edits = new TextEditContainer(names.Select(name => new TextEdit
            {
                Range = new LspRange(name.Line - 1, name.Column - 1, name.Line - 1, name.Column - 1 + name.Length),
                NewText = newName,
            })),
        });

    // the companion file of a designer's file (a form's .frx, a user control's .ctx, an RDForms form's .xaml), when it is the file of the same name: its
    // rename, and where the text of the module names it (OleObjectBlob = "Dialog.frx":0000), which an RDForms form's does not.
    private static (RenameFile Rename, IReadOnlyList<SDK.Model.Source.SourceRange> Names, string NewName)? CompanionOf(DocumentModule module, string newName)
    {
        var path = module.Document.Id.Uri.GetFileSystemPath();
        var isRDForms = ProjectModuleKinds.IsRDFormsModule(path);

        // where the companion is, is the SDK's rule. An RDForms form that has no document has none to rename.
        if (!FormDesigner.CompanionExtensions.TryGetValue(Path.GetExtension(path), out var extension)
            || FormDesigner.CompanionPathOf(path, module.Source) is not { } at
            || !string.Equals(at, Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, Path.GetFileNameWithoutExtension(path) + extension),
                StringComparison.OrdinalIgnoreCase)
            || (isRDForms && module.Document.Companion.IsEmpty))
        {
            return null;
        }

        var companion = Path.GetFileName(at);
        var names = new List<SDK.Model.Source.SourceRange>();
        var lines = module.Source.Split('\n');
        for (var line = 0; line < lines.Length && !lines[line].TrimStart().StartsWith("Attribute ", StringComparison.OrdinalIgnoreCase); line++)
        {
            for (var index = lines[line].IndexOf($"\"{companion}\"", StringComparison.OrdinalIgnoreCase); index >= 0;
                index = lines[line].IndexOf($"\"{companion}\"", index + companion.Length + 2, StringComparison.OrdinalIgnoreCase))
            {
                names.Add(new SDK.Model.Source.SourceRange(line, index + 1, line, index + 1 + companion.Length));
            }
        }

        if (names.Count == 0 && !isRDForms)
        {
            return null;
        }

        return (new RenameFile
        {
            OldUri = Sibling(module.Document.Id.Uri, companion),
            NewUri = Sibling(module.Document.Id.Uri, newName + extension),
            Options = new RenameFileOptions { Overwrite = false, IgnoreIfExists = false },
        }, names, newName + extension);
    }

    // a designer block that is not terminated names no companion a rename can change.
    private static FormDesignerReference? CompanionNamedBy(string source)
    {
        try
        {
            return FormDesigner.CompanionOf(source);
        }
        catch (FormDesignerFormatException)
        {
            return null;
        }
    }

    // the version of a module's text that the client knows; none when the client has not opened it.
    internal int? VersionOf(DocumentModule module) => IsOpen(module.Document.Id) ? module.Document.Version : null;

    // each document's edits name the version they are edits of, so that a client that takes documentChanges applies them to that text and to no other; one
    // that does not is sent them as changes, which name no version (WorkspaceEditExtensions.For). A document the client has not opened has no version the
    // client knows, and its edits name none: they are of the file as it is on disk (LSP 3.17 OptionalVersionedTextDocumentIdentifier).
    // The edits of all the modules of a document are one edit of it: two edits that name one document and version are a hazard to a client.
    private IEnumerable<WorkspaceEditDocumentChange> DocumentChangesOf(ProjectPart part, IReadOnlyList<RenameEdit> edits) => edits
        .Select(edit => (Edit: edit, Module: part.Modules.First(candidate => candidate.Is(edit.Module, edit.Document))))
        .GroupBy(edited => edited.Module.Document.Id.Uri)
        .Select(group => new WorkspaceEditDocumentChange(new TextDocumentEdit
        {
            TextDocument = new OptionalVersionedTextDocumentIdentifier
            {
                Uri = group.First().Module.Document.Id.Uri,
                Version = VersionOf(group.First().Module),
            },
            Edits = new TextEditContainer(group
                .Select(edited => AnnotationOf(edited.Edit) is { } annotation
                    ? new AnnotatedTextEdit { Range = edited.Module.ToTextRange(edited.Edit.Range), NewText = edited.Edit.NewText, AnnotationId = annotation }
                    : new TextEdit { Range = edited.Module.ToTextRange(edited.Edit.Range), NewText = edited.Edit.NewText })),
        }));

    /// <summary>
    /// The parameter declared at a position of a document, and the edits that remove it with its argument from every call (<see cref="ParameterRemoval"/>), or
    /// why they are not made; <see langword="null"/> where no parameter is declared.
    /// </summary>
    public (string Name, RenameAnswer<WorkspaceEdit> Answer)? RemoveParameter(Uri documentUri, Position position)
    {
        if (ModuleAt(documentUri, position) is not { } module)
        {
            return null;
        }

        var part = PartOf(module);
        if (ParameterRemoval.Prepare(part.Context, module.Module, module.ToModulePosition(position), module.WrittenIn).Target is not { } target)
        {
            return null;
        }

        if (SplitRefusal(part, module, target.Name) is { } split)
        {
            return (target.Name, new(null, split.ToMessage(Locator(part))));
        }

        var plan = ParameterRemoval.Plan(part.Context, target);
        return (target.Name, plan.IsValid
            ? new(new WorkspaceEdit { DocumentChanges = new Container<WorkspaceEditDocumentChange>(DocumentChangesOf(part, plan.Edits)) }, null)
            : new(null, plan.Refusal!.ToMessage(Locator(part))));
    }

    private static ChangeAnnotationIdentifier? AnnotationOf(RenameEdit edit)
        => edit.IsInString ? InString : edit.IsLateBound ? edit.IsBacked ? LateBoundBacked : LateBound : null;

    /// <summary>
    /// The change annotation of a rename's edits of the strings a library calls the symbol by (<see cref="RenameEdit.IsInString"/>), which the user confirms; a
    /// client with nobody to ask is sent none of them.
    /// </summary>
    internal static readonly ChangeAnnotationIdentifier InString = "rdcore.rename.inString";

    /// <summary>
    /// The change annotation of a rename's edits of the members accessed late-bound that may be the symbol (<see cref="RenameEdit.IsLateBound"/>), where
    /// nothing known of the object rules the symbol's class out, which the user confirms; a client with nobody to ask is sent none of them.
    /// </summary>
    internal static readonly ChangeAnnotationIdentifier LateBound = "rdcore.rename.lateBound";

    /// <summary>
    /// The change annotation of a rename's edits of the members accessed late-bound where what is known of the object backs the symbol
    /// (<see cref="RenameEdit.IsBacked"/>), which the user confirms; a client with nobody to ask is sent none of them.
    /// </summary>
    internal static readonly ChangeAnnotationIdentifier LateBoundBacked = "rdcore.rename.lateBound.backed";


    /// <summary>
    /// What can be renamed in a range of a document (<see cref="SymbolRename.TargetsIn"/>): each name, and where it begins in the text of the document.
    /// </summary>
    public IReadOnlyList<(string Name, Position Position)> Renamable(Uri documentUri, LspRange range)
        => [.. ModulesOf(documentUri).SelectMany(module =>
            SymbolRename.TargetsIn(PartOf(module).Context, module.Module,
                new SourceRange(module.ToModulePosition(range.Start), module.ToModulePosition(range.End)), module.WrittenIn)
                .Select(target => (target.Name, module.ToTextRange(target.Range).Start)))];

    /// <summary>
    /// The inlay hints of a range of a document that the settings show (<see cref="SourceInlayHints"/>), each at its place in the text of the document; a
    /// hint of what the module of a program adds to its text, which the document does not have, is not one of them.
    /// </summary>
    public IReadOnlyList<InlayHint> InlayHints(Uri documentUri, LspRange range, SdkInlayHintOptions sites)
        => [.. ModulesOf(documentUri).SelectMany(module => global::RDCore.LanguageServer.Services.Refactoring.InlayHints
            .In(PartOf(module).Context, module.Module, new SourceRange(module.ToModulePosition(range.Start), module.ToModulePosition(range.End)), sites)
            .Where(hint => module.IsInText(hint.Position))
            .Select(hint => hint.ToInlayHint(module.ToTextRange(new SourceRange(hint.Position, hint.Position)).Start)))];

    /// <summary>
    /// Where the symbol named at a position of a document is defined (<see cref="SymbolNavigation.DefinitionsAt"/>): each place, in the text of the document
    /// that declares it, with the name the navigation starts from. A control's is the place of its name in the text of its form (<see cref="ControlPlaceOf"/>).
    /// </summary>
    /// <returns>Each place; none where no name is written, where what the name refers to is not known, or where no document of the workspace declares it.</returns>
    public IReadOnlyList<LocationLink> Definitions(Uri documentUri, Position position)
        => Navigate(documentUri, position, SymbolNavigation.DefinitionsAt, isDeclaration: true);

    /// <summary>
    /// Where the symbol named at a position of a document is declared (<see cref="SymbolNavigation.DeclarationAt"/>): the one place, in the text of the
    /// document that declares it, with the name the navigation starts from.
    /// </summary>
    /// <returns>The place; none where no name is written, where what the name refers to is not known, or where no document of the workspace declares it.</returns>
    public IReadOnlyList<LocationLink> Declarations(Uri documentUri, Position position)
        => Navigate(documentUri, position, SymbolNavigation.DeclarationAt, isDeclaration: true);

    /// <summary>
    /// Where the type of the symbol named at a position of a document is defined (<see cref="SymbolNavigation.TypeDefinitionAt"/>).
    /// </summary>
    /// <returns>Each place; none for an intrinsic type or a type of a library, where no name is written, or where what the name refers to is not known.</returns>
    public IReadOnlyList<LocationLink> TypeDefinitions(Uri documentUri, Position position) => Navigate(documentUri, position, SymbolNavigation.TypeDefinitionAt);

    /// <summary>
    /// Where the symbol named at a position of a document is implemented (<see cref="SymbolNavigation.ImplementationsAt"/>).
    /// </summary>
    /// <returns>Each place; none for what no class implements, where no name is written, or where what the name refers to is not known.</returns>
    public IReadOnlyList<LocationLink> Implementations(Uri documentUri, Position position) => Navigate(documentUri, position, SymbolNavigation.ImplementationsAt);

    /// <summary>
    /// The item of the call hierarchy, or of the type hierarchy, named at a position of a document (<see cref="SymbolHierarchy.PrepareCalls"/>,
    /// <see cref="SymbolHierarchy.PrepareTypes"/>).
    /// </summary>
    /// <returns>The item; <see langword="null"/> where no procedure, or no class, of the workspace is named.</returns>
    public HierarchyItem? PrepareHierarchy(Uri documentUri, Position position, bool types)
        => ModuleAt(documentUri, position) is { } module
            ? types
                ? SymbolHierarchy.PrepareTypes(PartOf(module).Context, module.Module, module.ToModulePosition(position), module.WrittenIn)
                : SymbolHierarchy.PrepareCalls(PartOf(module).Context, module.Module, module.ToModulePosition(position), module.WrittenIn)
            : null;

    /// <summary>
    /// The item of a hierarchy whose symbol has the identity a client sent back (<see cref="SymbolHierarchy.ItemOf(RenameContext, SemanticId)"/>): in the
    /// project the symbol is in.
    /// </summary>
    public HierarchyItem? HierarchyItemOf(Uri symbol) => _parts.Select(part => SymbolHierarchy.ItemOf(part.Context, new SemanticId(symbol))).FirstOrDefault(item => item is not null);

    /// <summary>The procedures that call an item (<see cref="SymbolHierarchy.IncomingCalls"/>).</summary>
    public IReadOnlyList<HierarchyCall> IncomingCalls(HierarchyItem item) => ContextOf(item) is { } context ? SymbolHierarchy.IncomingCalls(context, item) : [];

    /// <summary>What an item calls (<see cref="SymbolHierarchy.OutgoingCalls"/>).</summary>
    public IReadOnlyList<HierarchyCall> OutgoingCalls(HierarchyItem item) => ContextOf(item) is { } context ? SymbolHierarchy.OutgoingCalls(context, item) : [];

    /// <summary>The classes an item's class implements (<see cref="SymbolHierarchy.Supertypes"/>).</summary>
    public IReadOnlyList<HierarchyItem> Supertypes(HierarchyItem item) => ContextOf(item) is { } context ? SymbolHierarchy.Supertypes(context, item) : [];

    /// <summary>The classes that implement an item's class (<see cref="SymbolHierarchy.Subtypes"/>).</summary>
    public IReadOnlyList<HierarchyItem> Subtypes(HierarchyItem item) => ContextOf(item) is { } context ? SymbolHierarchy.Subtypes(context, item) : [];

    private RenameContext? ContextOf(HierarchyItem item) => PartOf(item.Module)?.Context;

    /// <summary>
    /// Where an item of a hierarchy is declared, in the text of its document: the document, the whole declaration, and the name.
    /// </summary>
    /// <returns><see langword="null"/> for an item of no document the server holds.</returns>
    public (DocumentUri Uri, LspRange Range, LspRange SelectionRange)? Locate(HierarchyItem item)
    {
        if (PartOf(item.Module) is not { } part || part.Modules.FirstOrDefault(candidate => candidate.Is(item.Module, item.Document)) is not { } document)
        {
            return null;
        }

        if (ControlPlaceOf(part, item.Symbol) is { } place)
        {
            return (place.Uri, place.Range, place.Range);
        }

        // a module declares itself nowhere in its text: it is the whole of it, named by its VB_Name, as the document's outline has it.
        var (range, selection) = item.Symbol is VBModuleSymbol && document.Parse.SyntaxTree is { } tree
            ? DocumentOutline.ModuleRangesOf(tree)
            : (item.Range, item.SelectionRange);
        return (document.Document.Id.Uri, document.ToTextRange(range), document.ToTextRange(selection));
    }

    /// <summary>A range of the module of an item, in the text of its document.</summary>
    public LspRange InTextOf(HierarchyItem item, SourceRange range)
        => PartOf(item.Module)?.Modules.FirstOrDefault(candidate => candidate.Is(item.Module, item.Document)) is { } document
            ? document.ToTextRange(range)
            : new LspRange(range.Start.Line, range.Start.Character, range.End.Line, range.End.Character);

    /// <summary>
    /// Where the symbol named at a position of a document is referred to (<see cref="SymbolNavigation.ReferencesAt"/>): each name, in the text of its document.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="position">A position in the name, in the text of the document.</param>
    /// <param name="includeDeclaration">Whether the names its declarations declare are references too.</param>
    /// <returns>
    /// Each place; none where no name is written, or where what the name refers to is not known. Incomplete: what the user is told when a name whose meaning is
    /// not known could refer to the symbol too (<see cref="SymbolNavigationTarget.IncompleteMessage"/>), with its place named as a rename names it.
    /// </returns>
    public (IReadOnlyList<Location> Locations, string? Incomplete) References(Uri documentUri, Position position, bool includeDeclaration)
    {
        if (ModuleAt(documentUri, position) is not { } module
            || SymbolNavigation.ReferencesAt(PartOf(module).Context, module.Module, module.ToModulePosition(position), includeDeclaration, module.WrittenIn)
                is not { } target)
        {
            return ([], null);
        }

        var part = PartOf(module);
        var locations = Links(module, target).Select(link => new Location { Uri = link.TargetUri, Range = link.TargetSelectionRange });
        return ([.. includeDeclaration && ControlPlaceOf(part, target.Symbol) is { } place ? locations.Prepend(place) : locations], target.IncompleteMessage(Locator(part)));
    }

    /// <summary>
    /// The lenses of the members a document declares (<see cref="SymbolLenses.In(RenameContext, RenameModule)"/>): each at the member's name, in the text of
    /// the document.
    /// </summary>
    /// <returns>Each lens; none in a program of the platform's BASIC, whose procedure is the one its lines are the body of.</returns>
    public IReadOnlyList<WorkspaceLens> Lenses(Uri documentUri)
    {
        var lenses = new List<WorkspaceLens>();
        foreach (var module in ModulesOf(documentUri))
        {
            if (BasicProgramText.IsProgram(module.Document.Id.Uri.GetFileSystemPath())
                || PartOf(module).Context.Modules.FirstOrDefault(candidate => candidate.Is(module.Module, module.WrittenIn)) is not { } source)
            {
                continue;
            }

            foreach (var lens in SymbolLenses.In(PartOf(module).Context, source, () => PartOf(module).Context.DeadTestOf(module.Parse)))
            {
                if (lens.Handled is { } handled)
                {
                    var declared = handled.Declaration is { } site && LocationsOf([site]) is [var found] ? found : null;
                    lenses.Add(new WorkspaceLens(module.ToTextRange(lens.NameRange), lens.Kind) { Handled = (handled.Class, handled.Event, declared) });
                    continue;
                }

                if (lens.Implemented is { } implemented)
                {
                    // a member of an interface no document of the workspace holds has nowhere to go to.
                    if (LocationsOf([implemented.Declaration]) is [var declaration])
                    {
                        lenses.Add(new WorkspaceLens(module.ToTextRange(lens.NameRange), lens.Kind, (implemented.Interface, implemented.Member, declaration)));
                    }

                    continue;
                }

                lenses.Add(new WorkspaceLens(module.ToTextRange(lens.NameRange), lens.Kind));
            }
        }

        return lenses;
    }

    /// <summary>
    /// The names that use the member whose name is written at a position of a document (<see cref="SymbolLenses.ReferencesOf"/>), its declarations not
    /// included, nor the result a Function or a Property Get assigns or reads in its own body: each name, in the text of its document.
    /// </summary>
    public IReadOnlyList<Location> LensReferences(Uri documentUri, Position position)
        => ModuleAt(documentUri, position) is { } module
            ? LocationsOf(SymbolLenses.ReferencesOf(PartOf(module).Context, module.Module, module.ToModulePosition(position), module.WrittenIn))
            : [];

    /// <summary>
    /// The procedures that implement the member whose name is written at a position of a document (<see cref="SymbolLenses.ImplementationsOf"/>), as Go to
    /// Implementation finds them: each name, in the text of its document.
    /// </summary>
    public IReadOnlyList<Location> LensImplementations(Uri documentUri, Position position)
        => ModuleAt(documentUri, position) is { } module
            ? LocationsOf(SymbolLenses.ImplementationsOf(PartOf(module).Context, module.Module, module.ToModulePosition(position), module.WrittenIn))
            : [];

    // each site at its name, in the text of its document; none of a document no project of the workspace holds.
    private IReadOnlyList<Location> LocationsOf(IEnumerable<SymbolSite> sites)
        => [.. sites
            .Select(site => (Site: site,
                Document: PartOf(site.Module)?.Modules.FirstOrDefault(candidate => candidate.Is(site.Module, site.Document))))
            .Where(found => found.Document is not null)
            .Select(found => new Location { Uri = found.Document!.Document.Id.Uri, Range = found.Document.ToTextRange(found.Site.SelectionRange) })];

    /// <summary>
    /// The names in a document that refer to the symbol named at a position of it (<strong>LSP 3.17</strong> §Document Highlights Request): what a rename of
    /// it would rename there (<see cref="SymbolNavigation.OccurrencesAt"/>), every procedure of a property included. Each is a <see cref="DocumentHighlightKind.Text"/>: which name reads the symbol and which assigns it
    /// is not told apart yet.
    /// </summary>
    public IReadOnlyList<DocumentHighlight> Highlights(Uri documentUri, Position position)
    {
        if (ModuleAt(documentUri, position) is not { } module
            || SymbolNavigation.OccurrencesAt(PartOf(module).Context, module.Module, module.ToModulePosition(position), module.WrittenIn) is not { } target)
        {
            return [];
        }

        // the names of the symbol in every module of the document, a block's as well as its own.
        var modules = ModulesOf(documentUri);
        return [.. target.Sites
            .Select(site => (Site: site, Module: modules.FirstOrDefault(candidate => candidate.Is(site.Module, site.Document))))
            .Where(found => found.Module is not null)
            .Select(found => new DocumentHighlight { Range = found.Module!.ToTextRange(found.Site.Range), Kind = DocumentHighlightKind.Text })];
    }

    /// <summary>
    /// The variables of a range of a document whose values a client shows while the program is stopped (<strong>LSP 3.17</strong> §Inline Value Request): the
    /// names of variables written in the procedure the program is stopped in (<see cref="InlineValueLookups.In"/>), each at its place in the text of the
    /// document, and none of what the module of a program adds to its text.
    /// </summary>
    public IReadOnlyList<InlineValueVariableLookup> InlineValues(Uri documentUri, LspRange range, LspRange stoppedLocation)
    {
        // the procedure the program is stopped in is in the module the stop is in.
        if (ModuleAt(documentUri, stoppedLocation.End) is not { } module)
        {
            return [];
        }

        // the line a client shows the values at is the one the range of the stop ends on.
        var within = new SourceRange(module.ToModulePosition(range.Start), module.ToModulePosition(range.End));
        return [.. InlineValueLookups.In(PartOf(module).Context, module.Module, within, module.ToModulePosition(stoppedLocation.End), module.WrittenIn)
            .Where(lookup => module.IsInText(lookup.Range.Start))
            .Select(lookup => new InlineValueVariableLookup { Range = module.ToTextRange(lookup.Range), VariableName = lookup.Name, CaseSensitiveLookup = false })];
    }

    /// <summary>
    /// The names a client edits as one while the user types the name at a position of a document (<strong>LSP 3.17</strong> §Linked Editing Range): each
    /// place its procedure writes the local variable, the parameter or the line label named there (<see cref="LinkedEditingLookups.At"/>).
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="position">The position, in the document's text.</param>
    /// <returns>The ranges; none where no such name is written, or where one of them is not in the text of the document.</returns>
    public LinkedEditingRanges LinkedEditing(Uri documentUri, Position position)
    {
        if (ModuleAt(documentUri, position) is not { } module)
        {
            return new LinkedEditingRanges { Ranges = new Container<LspRange>() };
        }

        // the editor does not read a module the program reads from its live lines as the program does yet (SplitRefusal): no name is edited as one there.
        if (module.Split)
        {
            return new LinkedEditingRanges { Ranges = new Container<LspRange>() };
        }

        var ranges = LinkedEditingLookups.At(PartOf(module).Context, module.Module, module.ToModulePosition(position), module.WrittenIn);
        return new LinkedEditingRanges
        {
            Ranges = ranges.All(range => module.IsInText(range.Start))
                ? new Container<LspRange>(ranges.Select(range => module.ToTextRange(range)))
                : new Container<LspRange>(),
        };
    }

    /// <summary>
    /// What a hover over the name at a position of a document says of its symbol (<see cref="SymbolHover"/>), and where the name is written.
    /// </summary>
    /// <returns>
    /// The hover, with the types the name may hold a value of where its declaration does not say (<see cref="NameCandidates"/>). A member accessed on an
    /// <c>Object</c> or a <c>Variant</c> is hovered as the member of a class the code <c>Set</c>s the object to, the one completion lists after the dot
    /// (<see cref="RenameBinding.InferredMemberAt"/>). <see langword="null"/> where no name is written, or where neither what the name refers to nor what it
    /// may hold is known.
    /// </returns>
    public (SymbolHover Hover, LspRange Range)? Hover(Uri documentUri, Position position)
    {
        if (ModuleAt(documentUri, position) is not { } module)
        {
            return null;
        }

        var context = PartOf(module).Context;
        if (Libraries is { } libraries)
        {
            context = context with { Environment = (context.Environment ?? new StaticEnvironment(true)) with { Libraries = libraries } };
        }

        var at = module.ToModulePosition(position);
        var candidates = NameCandidates.At(context, module.Module, at, module.WrittenIn, Described);
        // a member accessed late-bound is the one of a class the code Sets its object to, as completion lists it after the '.'.
        if ((RenameBinding.SymbolAt(context, module.Module, at, module.WrittenIn)
            ?? RenameBinding.InferredMemberAt(context, module.Module, at, module.WrittenIn, Described)) is { } named)
        {
            return (SymbolHover.Of(named.Symbol) with { Candidates = candidates }, module.ToTextRange(named.Origin));
        }

        // a name nothing declares has no declaration to say: what its uses make it is all there is.
        return candidates is not null && module.IsInText(candidates.Range.Start)
            ? (SymbolHover.Undeclared(candidates), module.ToTextRange(candidates.Range))
            : null;
    }

    /// <summary>
    /// The symbol the name at a position of a document refers to, and where the name is written.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="position">The position, in the document's text.</param>
    /// <returns>The symbol; <see langword="null"/> where no name is written, or where what the name refers to is not known.</returns>
    public (Symbol Symbol, LspRange Range)? SymbolAt(Uri documentUri, Position position)
        => ModuleAt(documentUri, position) is { } module
            && RenameBinding.SymbolAt(PartOf(module).Context, module.Module, module.ToModulePosition(position), module.WrittenIn) is { } named
            ? (named.Symbol, module.ToTextRange(named.Origin))
            : null;

    private IReadOnlyList<LocationLink> Navigate(
        Uri documentUri, Position position, Func<RenameContext, Uri, SourcePosition, Uri?, SymbolNavigationTarget?> navigate, bool isDeclaration = false)
    {
        if (ModuleAt(documentUri, position) is not { } module
            || navigate(PartOf(module).Context, module.Module, module.ToModulePosition(position), module.WrittenIn) is not { } target)
        {
            return [];
        }

        return isDeclaration && ControlPlaceOf(PartOf(module), target.Symbol) is { } place
            ? [new LocationLink { OriginSelectionRange = module.ToTextRange(target.Origin), TargetUri = place.Uri, TargetRange = place.Range, TargetSelectionRange = place.Range }]
            : Links(module, target);
    }

    // where the text of its form declares a control: its name, in the document (.xaml) of an RDForms form, as the client has it open, or in the designer block of
    // a Visual Basic 6.0 form's module. None for any other symbol, and for a UserForm's control, which is in its .frx.
    private static Location? ControlPlaceOf(ProjectPart part, Symbol symbol)
    {
        if (!symbol.GetProperty(SymbolProperties.DesignerControl)
            || part.Modules.FirstOrDefault(candidate => candidate.Is(NameOccurrences.ModuleOf(symbol.Uri), null)) is not { Parse.Designer: { } form } module
            || form.DeclaredControls().FirstOrDefault(control => string.Equals(control.Name, symbol.Name, StringComparison.OrdinalIgnoreCase))
                is not { NameRange: { } place })
        {
            return null;
        }

        return new Location
        {
            Uri = form.Kind == FormDesignerKind.RDForms ? FormDocumentUriOf(module) : module.Document.Id.Uri,
            Range = new LspRange(place.Start.Line, place.Start.Character, place.End.Line, place.End.Character),
        };
    }

    /// <summary>
    /// The document of the module that declares what a place (<see cref="Definitions"/>) is of: the form's, for a place in the document (<c>.xaml</c>) of an
    /// RDForms form, which is no module; the place's own document otherwise.
    /// </summary>
    internal Uri ModuleDocumentOf(Uri place)
        => OpenFormDocuments.ModuleUriOf(place) is { } address && ModuleOf(address) is { } form
            ? form.Document.Id.Uri.ToUri()
            : place;

    private IReadOnlyList<LocationLink> Links(DocumentModule module, SymbolNavigationTarget target)
    {
        var origin = module.ToTextRange(target.Origin);
        var modules = PartOf(module).Modules;
        return [.. target.Sites
            .Select(site => (Site: site, Document: modules.FirstOrDefault(candidate => candidate.Is(site.Module, site.Document))))
            .Where(found => found.Document is not null)
            .Select(found => new LocationLink
            {
                OriginSelectionRange = origin,
                TargetUri = found.Document!.Document.Id.Uri,
                TargetRange = found.Document.ToTextRange(found.Site.Range),
                TargetSelectionRange = found.Document.ToTextRange(found.Site.SelectionRange),
            })];
    }

    // a document is the same document however its URI was written: a client writes the drive and its colon as it likes (c%3A, C:), as LSP lets it. A
    // document's modules are its own first, then each block's.
    private DocumentModule? ModuleOf(Uri documentUri) => ModulesOf(documentUri).FirstOrDefault();

    // none for a document of no project.
    internal IReadOnlyList<DocumentModule> ModulesOf(Uri documentUri)
    {
        var document = DocumentUri.From(documentUri);
        return _parts.Select(part => part.Modules.Where(module => module.Document.Id.Uri == document).ToList()).FirstOrDefault(found => found.Count > 0) ?? [];
    }

    // the module a position of a document is in: the block whose lines hold it, its header and end included, or else the document's own module.
    private DocumentModule? ModuleAt(Uri documentUri, Position position)
    {
        var modules = ModulesOf(documentUri);
        return modules.FirstOrDefault(module => module.Holds(module.ToModulePosition(position))) ?? modules.FirstOrDefault();
    }

    // a position is named the way the document names it: its file, and the line of its text - for a program of the BASIC, the number it labels the line with.
    private static string Say(ProjectPart part, RenameRefusal refusal) => refusal.ToMessage(Locator(part));

    // a place is named by its module's address, or by the document it is in.
    internal static Func<Uri, SourcePosition, string> Locator(ProjectPart part) => (module, position) =>
        (part.Modules.FirstOrDefault(candidate => candidate.Is(module, null))
            ?? part.Modules.FirstOrDefault(candidate => candidate.Parse.SyntaxTree?.SourceLocation.Uri.AbsoluteUri == module.AbsoluteUri)) is { } document
            ? document.Locate(position)
            : $"{SymbolUri.ModuleNameOf(module)} {position.Line + 1}:{position.Character + 1}";

    /// <summary>A document, and the module it is.</summary>
    internal sealed record class DocumentModule(WorkspaceDocument Document, Uri Module, ModuleType Type, SDK.Model.AST.ModuleParseResult Parse, string Source)
    {
        // the lines of a block's module, from its header to its end; null for the document's own module, which is every other line.
        public SourceRange? Range { get; init; }

        // where a block's header writes its module's name; null for the document's own module, and for a header whose name is not found.
        public SourceRange? NameRange { get; init; }

        // what the module is assembled from; none for a module composed of no project's documents.
        public ModulePart? Part { get; init; }

        // whether the program reads it from its live lines, other than the editor does (ModuleParseResult.First): what a refactoring refuses on
        // (SplitRefusal).
        public bool Split { get; init; }

        // the document the module is written in, as its nodes name it (RenameModule.Document).
        public Uri WrittenIn => Parse.SyntaxTree!.SourceLocation.Uri;

        // what names it among all the modules (RenameModule.Key).
        public string Key => RenameModule.KeyOf(Module, WrittenIn);

        // whether it is the module at the address that the document writes; with no document, the module at the address (RenameModule.Is).
        public bool Is(Uri module, Uri? document)
            => Module.AbsoluteUri == module.AbsoluteUri && (document is null || Parse.SyntaxTree?.SourceLocation.Uri.AbsoluteUri == document.AbsoluteUri);

        // where the branches that are not live are in a parse of an edit of the document; none are known when it is omitted
        // (ModuleLiveBranches.DeadBranchesIn).
        public Func<SDK.Model.AST.ModuleParseResult, IReadOnlyList<SourceLocation>?>? DeadBranchesIn { get; init; }

        // the part of a parse of the document's whole text that the module is: a block's module its block, the document's own module the rest
        // (RDCoreDocument.ParseOf), as the module's own parse is, its dead directives marked as that one's are.
        public SDK.Model.AST.ModuleParseResult PartOf(SDK.Model.AST.ModuleParseResult reparse)
        {
            var file = Document.Id.Uri.ToUri();
            // MS-VBAL §3.4: an edit is checked against the module as it was composed, where a directive of a dead branch is excluded.
            var marked = reparse.WithExcludedDirectives(DeadBranchesIn?.Invoke(reparse) ?? []);
            var document = new RDCoreDocument(file, marked);
            return document.ParseOf(Range is null ? file : RDCoreDocument.BlockUri(file, SymbolUri.ModuleNameOf(Module))) ?? marked;
        }

        public bool Holds(SourcePosition position) => Range is { } range && position.Line >= range.Start.Line && position.Line <= range.End.Line;

        private bool IsProgram => BasicProgramText.IsProgram(Document.Id.Uri.GetFileSystemPath());

        public SourcePosition ToModulePosition(Position position)
            => new(IsProgram ? position.Line + BasicProgramText.HeaderLines : position.Line, position.Character);

        // whether a position of the module is in the text of the document: a program has no header and no footer of its own, which its module adds.
        public bool IsInText(SourcePosition position)
            => !IsProgram || position.Line >= BasicProgramText.HeaderLines && position.Line < Source.Count(character => character == '\n') - 1;

        public LspRange ToTextRange(SourceRange range)
        {
            var lsp = new LspRange(range.Start.Line, range.Start.Character, range.End.Line, range.End.Character);
            return IsProgram ? BasicProgramText.ToTextRange(lsp) : lsp;
        }

        public string Locate(SourcePosition position)
        {
            var text = ToTextRange(new SourceRange(position, position)).Start;
            if (IsProgram)
            {
                var line = Document.Text.Split('\n').ElementAtOrDefault(text.Line) ?? string.Empty;
                var number = new string([.. line.TakeWhile(char.IsDigit)]);
                if (number.Length > 0)
                {
                    return $"{Document.FileName} {number}";
                }
            }

            return $"{Document.FileName} {text.Line + 1}:{text.Character + 1}";
        }
    }
}
