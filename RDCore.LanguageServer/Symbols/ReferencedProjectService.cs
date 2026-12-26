using Microsoft.Extensions.Options;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Symbols;

namespace RDCore.LanguageServer.Symbols;

/// <summary>
/// What a project of the workspace binds its names among: the libraries it references, and the projects of the workspace it references.
/// </summary>
internal interface IReferencedProjectService
{
    /// <summary>
    /// The symbols a project's names are bound among, addressed under its root: those of the libraries it references
    /// (<see cref="IReferencedLibraryService"/>), then the names each project of the workspace it references gives it
    /// (<see cref="ReferencedProjectSymbols"/>), at the precedence of the reference.
    /// </summary>
    /// <remarks>
    /// The list is the same one for as long as what it is made of is: the libraries, and the parses of the modules of each project referenced. A project that
    /// references none gets the libraries' own list.
    /// </remarks>
    /// <param name="workspaceRoot">The root the project's symbols are addressed under.</param>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <param name="token">Stops the collecting of the modules of a project referenced.</param>
    IReadOnlyList<Symbol> LibrariesOf(Uri workspaceRoot, string projectRoot, CancellationToken token = default);

    /// <summary>
    /// The projects of the workspace a project references, whose names <see cref="LibrariesOf"/> gives it: each reference that names one project of the
    /// workspace other than itself, in the order of the references.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    IReadOnlyList<ReferencedProject> ProjectsReferencedBy(string projectRoot) => [];

    /// <summary>
    /// The projects a project references (<see cref="ProjectsReferencedBy"/>) and those they reference in turn, at any depth, each once by name: a
    /// project's own references first, then each one's, at the precedence of the first reference that names it. The project itself, which a circle
    /// of references brings back, is none of them. A session that runs the project defines them all.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    IReadOnlyList<ReferencedProject> ProjectsReferencedAtAnyDepth(string projectRoot)
    {
        var all = new List<ReferencedProject>();
        Add(ProjectsReferencedBy(projectRoot));
        return all;

        void Add(IReadOnlyList<ReferencedProject> level)
        {
            var added = level
                .Where(each => !WorkspacePaths.Same(each.Project.Root, projectRoot)
                    && !all.Any(known => string.Equals(known.Name, each.Name, StringComparison.OrdinalIgnoreCase)))
                .DistinctBy(each => each.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            all.AddRange(added);
            foreach (var each in added)
            {
                Add(ProjectsReferencedBy(each.Project.Root));
            }
        }
    }

    /// <summary>
    /// The name a project is composed under (<see cref="Compose"/>), as its project file gives it; the primary project's, which a document of no project's
    /// has too, is the server's project's. None when the file gives none.
    /// </summary>
    /// <param name="projectRoot">The folder of the project; empty for a document of no project's.</param>
    string? NameOf(string projectRoot);

    /// <summary>
    /// A project composed of its modules, as every service that binds its names composes it: among what it references (<see cref="LibrariesOf"/>), under its
    /// name, each document module with the host document it is the code of, and each module of parts with the directives its parts state.
    /// </summary>
    /// <param name="workspaceRoot">The root the project's symbols are addressed under.</param>
    /// <param name="projectRoot">The folder of the project; empty for a document of no project's, which references what the server's project does.</param>
    /// <param name="modules">The project's modules, each assembled from its parts (<see cref="ParsedModule.Assemble"/>).</param>
    /// <param name="compositions">Where the composition is taken from when it is made of the very same; none composes it anew.</param>
    /// <param name="token">Stops the collecting of the modules of a project referenced.</param>
    /// <param name="referenced">
    /// The symbols of projects it references, by the name of each, that an edit would compose them of, in place of their modules as they are parsed; none
    /// composes each as it is.
    /// </param>
    /// <param name="asItIs">
    /// Whether <paramref name="modules"/> are the project as it is, with nothing changed for a request (such as a line taken out):
    /// <paramref name="compositions"/> then keeps this composition in place of the previous such one of the same project.
    /// </param>
    WorkspaceComposition Compose(Uri workspaceRoot, string projectRoot, IReadOnlyList<ParsedModule> modules, WorkspaceCompositionCache? compositions = null,
        CancellationToken token = default, IReadOnlyDictionary<string, IReadOnlyList<Symbol>>? referenced = null, bool asItIs = false);
}

/// <summary>
/// A project of the workspace that a project references.
/// </summary>
/// <param name="Project">The project referenced.</param>
/// <param name="Name">Its name, as the reference names it.</param>
/// <param name="Priority">The reference precedence of the project among the referencing project's references.</param>
internal sealed record class ReferencedProject(WorkspaceProject Project, string Name, int Priority);

/// <inheritdoc cref="IReferencedProjectService"/>
/// <remarks>
/// A reference to a project names it (MS-VBAL §4.1): the one project of the workspace with that name (<see cref="ProjectReferences.Resolve"/>), composed
/// of its modules as they are parsed, among what it references itself. A name no project has, or two projects share, names none. A project on a circular
/// reference of projects is reported (RDC31001); the reference that closes the circle gives no names, and the others give theirs.
/// </remarks>
internal sealed class ReferencedProjectService(
    IReferencedLibraryService libraries,
    IWorkspaceProjects projects,
    IWorkspaceDocumentService documents,
    IParsingClientService parsing,
    ISymbolResolver resolver,
    IOptions<SdkAppOptions> options) : IReferencedProjectService
{
    // a few projects, each composed as a referenced project: those used last.
    private readonly WorkspaceCompositionCache _compositions = new(capacity: 8);
    private readonly object _sync = new();
    private readonly Dictionary<(string Root, string Project), Combined> _combined = [];

    // what a project's list is made of, and the list.
    private sealed record class Combined(IReadOnlyList<Symbol> Libraries, IReadOnlyList<ComposedReference> Projects, IReadOnlyList<Symbol> Symbols)
    {
        public bool IsMadeOf(IReadOnlyList<Symbol> libraries, IReadOnlyList<ComposedReference> projects)
            => ReferenceEquals(Libraries, libraries) && Projects.Count == projects.Count
                && Projects.Zip(projects).All(pair => ReferenceEquals(pair.First.Symbols, pair.Second.Symbols) && pair.First.Priority == pair.Second.Priority
                    && string.Equals(pair.First.Name, pair.Second.Name, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<Symbol> LibrariesOf(Uri workspaceRoot, string projectRoot, CancellationToken token = default)
        => LibrariesOf(workspaceRoot, projectRoot, new HashSet<string>(StringComparer.OrdinalIgnoreCase), token);

    // the projects being composed, each for the one before it, are those a reference to closes a circle. A project referenced that an edit gives the symbols
    // of is composed of them, and the list made of them is not kept: the workspace as it is has other symbols.
    private IReadOnlyList<Symbol> LibrariesOf(Uri workspaceRoot, string projectRoot, HashSet<string> composing, CancellationToken token,
        IReadOnlyDictionary<string, IReadOnlyList<Symbol>>? given = null)
    {
        // a document of a server with no workspace is a project of its own, which references what the server's project does.
        if (projectRoot.Length == 0 || documents.WorkspaceRoot.Length == 0)
        {
            return libraries.SymbolsUnder(workspaceRoot);
        }

        var primary = WorkspacePaths.Same(projectRoot, documents.WorkspaceRoot);
        var project = projects.Projects.FirstOrDefault(candidate => WorkspacePaths.Same(candidate.Root, projectRoot))?.Project.ProjectInfo;
        var own = primary || project is null ? libraries.SymbolsUnder(workspaceRoot) : libraries.SymbolsOf(workspaceRoot, project);
        var references = project?.References ?? [];
        if (project is null || !references.Any(reference => reference.IsProject))
        {
            return own;
        }

        var priorities = (primary ? libraries.Libraries : libraries.LibrariesOf(project)).Priorities;
        var referenced = ReferencedProjectSymbols.ReferencesOf(
            project.Name ?? string.Empty, references.Where(reference => reference.IsProject).Select(reference => reference.Name), priorities, composing,
            reference => given?.GetValueOrDefault(reference) ?? SymbolsOf(reference, composing, token));
        if (given is not null)
        {
            return [.. own, .. referenced.SelectMany(other => ReferencedProjectSymbols.Of(workspaceRoot, other.Name, other.Symbols, other.Priority))];
        }

        var key = (workspaceRoot.AbsoluteUri, projectRoot);
        lock (_sync)
        {
            if (_combined.TryGetValue(key, out var combined) && combined.IsMadeOf(own, referenced))
            {
                return combined.Symbols;
            }

            IReadOnlyList<Symbol> symbols =
            [
                .. own,
                .. referenced.SelectMany(other => ReferencedProjectSymbols.Of(workspaceRoot, other.Name, other.Symbols, other.Priority)),
            ];
            _combined[key] = new Combined(own, referenced, symbols);
            return symbols;
        }
    }

    public IReadOnlyList<ReferencedProject> ProjectsReferencedBy(string projectRoot)
    {
        // a project that references no project of the workspace has none to look up among its libraries.
        if (projectRoot.Length == 0 || documents.WorkspaceRoot.Length == 0
            || projects.Projects.FirstOrDefault(candidate => WorkspacePaths.Same(candidate.Root, projectRoot))?.Project.ProjectInfo is not { } project
            || !(project.References ?? []).Any(reference => reference.IsProject))
        {
            return [];
        }

        var primary = WorkspacePaths.Same(projectRoot, documents.WorkspaceRoot);
        var priorities = (primary ? libraries.Libraries : libraries.LibrariesOf(project)).Priorities;
        return
        [
            .. (project.References ?? [])
                .Where(reference => reference.IsProject && !string.Equals(reference.Name, project.Name, StringComparison.OrdinalIgnoreCase))
                .Select(reference => (reference, Named: NamedProject(reference.Name)))
                .Where(pair => pair.Named is not null && priorities.ContainsKey(pair.reference.Name))
                .Select(pair => new ReferencedProject(pair.Named!, pair.reference.Name, priorities[pair.reference.Name])),
        ];
    }

    // the one project of the workspace with the name, as every component resolves a reference to a project (ProjectReferences.Resolve); none when no
    // project, or more than one, has it.
    private WorkspaceProject? NamedProject(string projectName)
    {
        var all = projects.Projects;
        var resolution = ProjectReferences.Resolve(
            new RDCoreReference { Name = projectName, IsProject = true }, [.. all.Select(candidate => candidate.Project.ProjectInfo)]);
        return resolution.IsResolved ? all[resolution.Index] : null;
    }

    // the symbols of the composition of the one project of the workspace with the name; none when no project, or more than one, has it.
    private IReadOnlyList<Symbol>? SymbolsOf(string projectName, HashSet<string> composing, CancellationToken token)
    {
        if (NamedProject(projectName) is not { } project)
        {
            return null;
        }

        var root = SymbolUri.Root(WorkspacePaths.Same(project.Root, documents.WorkspaceRoot) ? documents.WorkspaceRoot : project.Root);
        var (_, modules) = ProjectModules.Collect(documents, parsing, project.Root, root, token);
        return Compose(root, project.Root, modules, LibrariesOf(root, project.Root, composing, token), _compositions).Symbols ?? [];
    }

    public WorkspaceComposition Compose(Uri workspaceRoot, string projectRoot, IReadOnlyList<ParsedModule> modules,
        WorkspaceCompositionCache? compositions = null, CancellationToken token = default,
        IReadOnlyDictionary<string, IReadOnlyList<Symbol>>? referenced = null, bool asItIs = false)
        => Compose(workspaceRoot, projectRoot, modules,
            LibrariesOf(workspaceRoot, projectRoot, new HashSet<string>(StringComparer.OrdinalIgnoreCase), token, referenced), compositions, asItIs);

    private WorkspaceComposition Compose(
        Uri workspaceRoot, string projectRoot, IReadOnlyList<ParsedModule> modules, IReadOnlyList<Symbol> symbols, WorkspaceCompositionCache? compositions,
        bool asItIs = false)
    {
        IReadOnlyList<(Uri, ModuleType, ModuleParseResult)> parsed = [.. modules.Select(module => (module.Uri, module.Kind, module.Parse))];
        var name = NameOf(projectRoot);
        var scope = options.Value.Workspace.SupportedLanguage.ImplicitDeclarationScope;
        var is64Bit = options.Value.Environment.Is64Bit;
        var hosts = HostsOf(modules);
        var directives = ParsedModule.DirectivesOf(modules);
        return compositions is null ? WorkspaceSymbolResolver.ComposeWithScopes(workspaceRoot, parsed, resolver, is64Bit, name, scope, symbols, hosts, directives)
            : asItIs ? compositions.GetOrComposeAsItIs(workspaceRoot, parsed, resolver, is64Bit, name, scope, symbols, hosts, directives)
            : compositions.GetOrCompose(workspaceRoot, parsed, resolver, is64Bit, name, scope, symbols, hosts, directives);
    }

    public string? NameOf(string projectRoot)
    {
        var name = projects.Projects.FirstOrDefault(candidate => projectRoot.Length > 0 && WorkspacePaths.Same(candidate.Root, projectRoot))
                ?.Project.ProjectInfo.Name
            ?? (projectRoot.Length == 0 || WorkspacePaths.Same(projectRoot, documents.WorkspaceRoot) ? libraries.ProjectName : null);
        return string.IsNullOrEmpty(name) ? null : name;
    }

    // what host document each document module is the code of, by the module's name: a host document is the code of the file's own module, which has the
    // name the file's parse declares, or else the file's name.
    private Dictionary<string, DocClassType> HostsOf(IEnumerable<ParsedModule> modules)
    {
        var hosts = new Dictionary<string, DocClassType>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in modules)
        {
            if (module.Document is { } file && documents.TryGetDocument(file, out var document) && document.Super is { } super
                && string.Equals(module.Name, (parsing.TryGetCached(file, out var parse) ? parse.SyntaxTree?.GetDeclaredName() : null) ?? document.Name,
                    StringComparison.OrdinalIgnoreCase))
            {
                hosts.TryAdd(module.Name, super);
            }
        }

        return hosts;
    }
}
