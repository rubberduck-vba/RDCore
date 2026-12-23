using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Window;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;

namespace RDCore.LanguageServer.Symbols;

/// <summary>
/// The libraries the workspace's project references, and their symbols.
/// </summary>
internal interface IReferencedLibraryService
{
    /// <summary>
    /// The libraries the project references that were loaded, and the ones that could not be.
    /// </summary>
    ReferencedLibraries Libraries { get; }

    /// <summary>
    /// The symbols of the libraries, addressed under a workspace.
    /// </summary>
    /// <param name="workspaceRoot">The workspace.</param>
    IReadOnlyList<Symbol> SymbolsUnder(Uri workspaceRoot);

    /// <summary>
    /// The symbols of the libraries another project of the workspace references, addressed under its root: what its names are bound against, as the host's
    /// analysis session of it binds them.
    /// </summary>
    /// <param name="workspaceRoot">The project's root.</param>
    /// <param name="project">The project.</param>
    IReadOnlyList<Symbol> SymbolsOf(Uri workspaceRoot, RDCoreProject project);

    /// <summary>
    /// The libraries another project of the workspace references that were loaded, the ones that could not be, and the reference precedence of each,
    /// a reference to a project among them (<see cref="ReferencedLibraries.Priorities"/>).
    /// </summary>
    /// <param name="project">The project.</param>
    ReferencedLibraries LibrariesOf(RDCoreProject project) => ReferencedLibraries.None;

    /// <summary>
    /// The name of the project that references them, which qualifies the project's own names as a library's qualifies its own (<c>MVVM.AppContext</c>);
    /// <see langword="null"/> when no project is loaded.
    /// </summary>
    string? ProjectName => null;

    /// <summary>
    /// Gives the service the server whose client is told of the libraries the project references that could not be loaded, once for each change of the
    /// references (<c>window/showMessage</c>). Until then the problems are said in the log only.
    /// </summary>
    /// <param name="server">The server.</param>
    void Attach(ILanguageServerFacade server)
    {
    }

    /// <summary>
    /// The symbols of a library whether or not the project references it, and of the libraries it depends on, addressed under a workspace: what tooling knows of
    /// the class of an object created by name, and never names of the project (<see cref="LibrarySymbolProvider.ReadDescribed"/>).
    /// </summary>
    /// <param name="workspaceRoot">The workspace.</param>
    /// <param name="library">The name of the library.</param>
    /// <returns>The symbols; none when no description of the library can be loaded.</returns>
    IReadOnlyList<Symbol> DescribedSymbolsOf(Uri workspaceRoot, string library);
}

/// <inheritdoc cref="IReferencedLibraryService"/>
/// <remarks>
/// The libraries are read when they are first asked for, and again when the references of the project are not the ones they were read for. A library that
/// cannot be loaded is said once, in the log and to the client, each time the references change. The symbols asked for last are kept, a list for each root
/// and each reading of the libraries (<see cref="ReferencedLibraryService.ListsKept"/>): roots asked for in turn each get their own list again.
/// </remarks>
internal sealed class ReferencedLibraryService(
    IProjectFileService project,
    ILibrarySource source,
    IOptions<SdkAppOptions> options,
    ILogger<ReferencedLibraryService> logger) : IReferencedLibraryService
{
    /// <summary>
    /// How many lists of symbols are kept: those asked for last. A workspace of more projects than this has its lists made again at each round of them.
    /// </summary>
    internal const int ListsKept = 32;

    private readonly object _loading = new();
    private ILanguageServerFacade? _server;
    private (string Key, ReferencedLibraries Libraries)? _loaded;
    private readonly Dictionary<(string Root, string Library), IReadOnlyList<Symbol>> _described = [];
    private readonly Dictionary<string, ReferencedLibraries> _othersLoaded = [];

    // the one asked for last first.
    private readonly LinkedList<(string Root, ReferencedLibraries Libraries, IReadOnlyList<Symbol> Symbols)> _symbols = new();

    public string? ProjectName => project.Project?.ProjectInfo?.Name is { Length: > 0 } name ? name : null;

    public ReferencedLibraries Libraries
    {
        get
        {
            var info = project.Project?.ProjectInfo ?? new RDCoreProject();
            var key = KeyOf(info);

            lock (_loading)
            {
                if (_loaded is not { } loaded || loaded.Key != key)
                {
                    var libraries = LibrarySymbolProvider.Load(source, info, options.Value.Workspace.SupportedLanguage);
                    foreach (var problem in libraries.Problems)
                    {
                        logger.LogWarning("📚 The library '{library}' could not be loaded ({kind}{related}); a type of it is not a type of the project.",
                            problem.Name, problem.Kind, problem.Related.IsEmpty ? string.Empty : ": " + string.Join(problem.Kind == LibraryProblemKind.Cyclic ? " → " : ", ", problem.Related));
                    }

                    TellProblems(info, libraries);
                    _loaded = loaded = (key, libraries);
                }

                return loaded.Libraries;
            }
        }
    }

    public void Attach(ILanguageServerFacade server) => _server = server;

    // the user hears of the libraries that did not load as the log does, once for each change of the references: all of them in one message.
    private void TellProblems(RDCoreProject info, ReferencedLibraries libraries)
    {
        var problems = libraries.Problems.Select(problem => $"{problem.Name} ({problem.Kind})").ToArray();
        if (_server is null || problems.Length == 0)
        {
            return;
        }

        var folder = project.Project?.Uri;
        var file = folder is { Length: > 0 } ? Path.Combine(folder, ProjectFile.FileName) : ProjectFile.FileName;
        _server.Window.ShowMessage(new ShowMessageParams
        {
            Type = MessageType.Warning,
            Message = string.Format(WorkspaceMessages.ProjectReferencesNotLoaded, info.Name, string.Join(", ", problems), file),
        });
    }

    public IReadOnlyList<Symbol> SymbolsUnder(Uri workspaceRoot) => KeptSymbolsOf(workspaceRoot, Libraries);

    public IReadOnlyList<Symbol> SymbolsOf(Uri workspaceRoot, RDCoreProject project) => KeptSymbolsOf(workspaceRoot, LibrariesOf(project));

    // the list made before for this root of these very libraries: libraries that were loaded again may describe other things, and have their symbols made
    // again.
    private IReadOnlyList<Symbol> KeptSymbolsOf(Uri workspaceRoot, ReferencedLibraries libraries)
    {
        var root = workspaceRoot.AbsoluteUri;
        lock (_loading)
        {
            for (var node = _symbols.First; node is not null; node = node.Next)
            {
                if (node.Value.Root == root && ReferenceEquals(node.Value.Libraries, libraries))
                {
                    _symbols.Remove(node);
                    _symbols.AddFirst(node);
                    return node.Value.Symbols;
                }
            }

            IReadOnlyList<Symbol> symbols = [.. new LibrarySymbolProvider(workspaceRoot, libraries, options.Value.Environment.Is64Bit).ProvideSymbols()];
            _symbols.AddFirst((root, libraries, symbols));
            if (_symbols.Count > ListsKept)
            {
                _symbols.RemoveLast();
            }

            return symbols;
        }
    }

    public ReferencedLibraries LibrariesOf(RDCoreProject project)
    {
        var key = KeyOf(project);
        lock (_loading)
        {
            if (!_othersLoaded.TryGetValue(key, out var libraries))
            {
                libraries = LibrarySymbolProvider.Load(source, project, options.Value.Workspace.SupportedLanguage);
                foreach (var problem in libraries.Problems)
                {
                    logger.LogWarning("📚 The library '{library}' that {project} references could not be loaded ({kind}); a type of it is not a type of that project.",
                        problem.Name, project.Name, problem.Kind);
                }

                _othersLoaded[key] = libraries;
            }

            return libraries;
        }
    }

    // a reference is the library its identity finds: the same name of another type library or version is another library, and a reference to a project of
    // the workspace finds that project, never a library of the same name. The key includes the implicit references, so a project that gains or loses an
    // RDForms form, or a script, loads its libraries again.
    private string KeyOf(RDCoreProject project)
    {
        var language = options.Value.Workspace.SupportedLanguage;
        var modules = (project.Modules ?? []).Select(module => module?.RelativeUri).ToArray();
        return string.Join('\n', [
            .. language.ImplicitReferencesOf(modules),
            .. (project.References ?? []).Select(reference => $"{reference.Name}|{reference.Guid}|{reference.Major}|{reference.Minor}|{reference.IsProject}"),
            .. language.TrailingImplicitReferencesOf(modules)]);
    }

    public IReadOnlyList<Symbol> DescribedSymbolsOf(Uri workspaceRoot, string library)
    {
        var key = (workspaceRoot.AbsoluteUri, library.ToUpperInvariant());
        lock (_loading)
        {
            if (!_described.TryGetValue(key, out var symbols))
            {
                _described[key] = symbols = LibrarySymbolProvider.ReadDescribed(source, workspaceRoot, library, options.Value.Environment.Is64Bit);
            }

            return symbols;
        }
    }
}
