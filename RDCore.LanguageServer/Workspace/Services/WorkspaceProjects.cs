using System.IO.Abstractions;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.SDK.Workspace;

namespace RDCore.LanguageServer.Workspace.Services;

/// <summary>
/// A project of the workspace: the folder it is in, and its project file.
/// </summary>
/// <param name="root">The absolute path of the project's folder, as a workspace folder of the client.</param>
/// <param name="project">The project file: the <c>.rdproj</c> of the folder, or the project the platform made up for it.</param>
internal sealed class WorkspaceProject(string root, ProjectFile project)
{
    private IReadOnlySet<string>? _listedFiles;

    /// <summary>
    /// The absolute path of the project's folder, as a workspace folder of the client.
    /// </summary>
    public string Root => root;

    /// <summary>
    /// The project file: the <c>.rdproj</c> of the folder, or the project the platform made up for it.
    /// </summary>
    public ProjectFile Project => project;

    /// <summary>
    /// The absolute paths of the files the project lists - its modules and its other files - which are the files of the project, wherever they are: a path that
    /// climbs out of the project's folder (<c>..\Shared\Util.bas</c>) is the file it names, and one that leads to another machine is none
    /// (<see cref="ProjectFilePaths"/>). Worked out once for the project file the project has.
    /// </summary>
    /// <param name="fileSystem">The file system the project is on.</param>
    public IReadOnlySet<string> ListedFiles(IFileSystem fileSystem)
    {
        if (_listedFiles is null)
        {
            var info = ProjectFilePaths.WithoutRefused(fileSystem, root, project.ProjectInfo);
            _listedFiles = new HashSet<string>(
                info.Modules.Concat(info.OtherFiles).Select(file => Path.GetFullPath(Path.Combine(root, file.RelativeUri))), WorkspacePaths.Comparer);
        }

        return _listedFiles;
    }
}

/// <summary>
/// A file a project lists that the project does not have.
/// </summary>
/// <param name="Project">The root of the project that lists it.</param>
/// <param name="RelativeUri">The path as the project lists it.</param>
/// <param name="LeavesTheMachine">
/// Whether it is refused because it leads to another machine (<see cref="ProjectFilePaths.LeavesTheMachine"/>), and not because no workspace folder holds it.
/// </param>
internal readonly record struct RefusedFile(string Project, string RelativeUri, bool LeavesTheMachine = false);

/// <summary>
/// The projects of the workspace (<strong>RD-VBAL §2.2.3</strong>): one for each folder the client gave that is a project's, and the bounds of the workspace.
/// </summary>
/// <remarks>
/// <para>
/// The first project is the primary one: the folder the language server was started on, which is the project the environment host runs. The others are
/// analyzed - diagnostics, navigation, completion - and not run.
/// </para>
/// <para>
/// A folder is a project's, or only holds sources some project lists, as <see cref="WorkspaceFolderRoles"/> tells. A file is a module of every project that lists
/// it, each with a copy of its own as in Visual Basic 6; a file no project lists is none, wherever it is.
/// </para>
/// </remarks>
internal interface IWorkspaceProjects
{
    /// <summary>
    /// The folders the client gave; the bounds of the workspace. Only the primary one before <see cref="Initialize"/>.
    /// </summary>
    WorkspaceFolders Folders { get; }

    /// <summary>
    /// The projects, the primary one first.
    /// </summary>
    IReadOnlyList<WorkspaceProject> Projects { get; }

    /// <summary>
    /// Says which folders the client gave.
    /// </summary>
    /// <param name="primaryRoot">The folder the language server was started on.</param>
    /// <param name="folders">The workspace folders the client gave; the primary one is among them, whether the client lists it or not.</param>
    /// <param name="foldersWithProject">The folders that hold a <c>.rdproj</c>.</param>
    void Initialize(string primaryRoot, IEnumerable<string> folders, IEnumerable<string> foldersWithProject);

    /// <summary>
    /// Takes in folders the client added to the workspace once it was initialized (<strong>LSP 3.17</strong> <c>workspace/didChangeWorkspaceFolders</c>): they
    /// are folders of the workspace after those it has, and whether each is a project's folder is told by the same rule as for those (<see cref="Roles"/>).
    /// </summary>
    /// <param name="folders">The folders added; one the workspace has already stays where it is.</param>
    /// <param name="foldersWithProject">Those of them that hold a <c>.rdproj</c>.</param>
    void AddFolders(IEnumerable<string> folders, IEnumerable<string> foldersWithProject);

    /// <summary>
    /// Lets go of folders the client removed from the workspace: they are no longer folders of it. The folder of the primary project stays one, whatever the client
    /// says: it is the project the server runs.
    /// </summary>
    /// <param name="folders">The folders removed.</param>
    void RemoveFolders(IEnumerable<string> folders);

    /// <summary>
    /// Makes a project of a folder.
    /// </summary>
    void Add(WorkspaceProject project);

    /// <summary>
    /// Drops a project that is not the primary one: its folder left the workspace.
    /// </summary>
    /// <param name="root">The folder of the project.</param>
    /// <returns><see langword="false"/> when the folder is the primary project's, or no project's.</returns>
    bool Remove(string root);

    /// <summary>
    /// Replaces the project file of a project that is not the primary one: its file was changed.
    /// </summary>
    /// <param name="root">The folder of the project.</param>
    /// <param name="project">The project file as it is now.</param>
    void Replace(string root, ProjectFile project);

    /// <summary>
    /// The projects that list a file, the one that was loaded first first.
    /// </summary>
    /// <param name="path">The absolute path of the file.</param>
    IReadOnlyList<WorkspaceProject> Listing(string path);

    /// <summary>
    /// The role of each folder the client gave, as it is told by what the projects loaded so far list.
    /// </summary>
    IReadOnlyList<(string Root, WorkspaceFolderRole Role)> Roles();

    /// <summary>
    /// Takes note of a file a project lists that is outside every workspace folder, or that leads to another machine, which the project does not have: it is
    /// refused, and said to the client.
    /// </summary>
    void Refuse(RefusedFile file);

    /// <summary>
    /// Forgets a file that was refused (<see cref="Refuse"/>): a folder of the workspace holds it now, or no project lists it any more.
    /// </summary>
    void Admit(RefusedFile file);

    /// <summary>
    /// The files that were refused.
    /// </summary>
    IReadOnlyList<RefusedFile> Refused { get; }
}

internal sealed class WorkspaceProjects(IProjectFileService primary, IFileSystem fileSystem) : IWorkspaceProjects
{
    private readonly object _sync = new();
    private readonly List<WorkspaceProject> _secondary = [];
    private readonly List<RefusedFile> _refused = [];
    private volatile WorkspaceFolders _folders = new([]);
    private volatile string _primaryRoot = string.Empty;
    private WorkspaceProject? _primaryProject;
    private volatile IReadOnlyList<string> _withProject = [];

    public WorkspaceFolders Folders => _folders;

    // the primary project is read live: the project file service holds it, and replaces it as it changes - and the files it lists are worked out again then, not at each ask.
    public IReadOnlyList<WorkspaceProject> Projects
    {
        get
        {
            lock (_sync)
            {
                if (primary.Project is not { } project || _primaryRoot.Length == 0)
                {
                    return [.. _secondary];
                }

                if (_primaryProject is null || !ReferenceEquals(_primaryProject.Project, project) || _primaryProject.Root != _primaryRoot)
                {
                    _primaryProject = new WorkspaceProject(_primaryRoot, project);
                }

                return [_primaryProject, .. _secondary];
            }
        }
    }

    public IReadOnlyList<RefusedFile> Refused
    {
        get
        {
            lock (_sync)
            {
                return [.. _refused];
            }
        }
    }

    public void Initialize(string primaryRoot, IEnumerable<string> folders, IEnumerable<string> foldersWithProject)
    {
        lock (_sync)
        {
            // the primary project is addressed by the root exactly as it arrived: whatever addresses a symbol derives it from the same string.
            _primaryRoot = primaryRoot;
            _folders = new WorkspaceFolders([primaryRoot, .. folders]);
            _withProject = [.. foldersWithProject];
            _secondary.Clear();
            _primaryProject = null;
            _refused.Clear();
        }
    }

    public void AddFolders(IEnumerable<string> folders, IEnumerable<string> foldersWithProject)
    {
        lock (_sync)
        {
            _folders = new WorkspaceFolders([.. _folders.Roots, .. folders]);
            _withProject = [.. _withProject, .. foldersWithProject];
        }
    }

    public void RemoveFolders(IEnumerable<string> folders)
    {
        lock (_sync)
        {
            var removed = folders.Where(folder => !WorkspacePaths.Same(folder, _primaryRoot)).ToList();
            bool IsRemoved(string root) => removed.Any(folder => WorkspacePaths.Same(folder, root));

            // a folder that holds a .rdproj is told by the folder that holds it: one that is gone would be said of a folder of the workspace it is in.
            _folders = new WorkspaceFolders(_folders.Roots.Where(root => !IsRemoved(root)));
            _withProject = [.. _withProject.Where(folder => !IsRemoved(folder))];
        }
    }

    public void Add(WorkspaceProject project)
    {
        lock (_sync)
        {
            _secondary.Add(project);
        }
    }

    public bool Remove(string root)
    {
        lock (_sync)
        {
            return _secondary.RemoveAll(project => WorkspacePaths.Same(project.Root, root)) > 0;
        }
    }

    public void Replace(string root, ProjectFile project)
    {
        lock (_sync)
        {
            var index = _secondary.FindIndex(candidate => WorkspacePaths.Same(candidate.Root, root));
            if (index >= 0)
            {
                _secondary[index] = new WorkspaceProject(_secondary[index].Root, project);
            }
        }
    }

    public IReadOnlyList<WorkspaceProject> Listing(string path)
    {
        var full = Path.GetFullPath(path);
        return [.. Projects.Where(project => project.ListedFiles(fileSystem).Contains(full))];
    }

    public IReadOnlyList<(string Root, WorkspaceFolderRole Role)> Roles()
    {
        var projects = Projects.ToDictionary(project => WorkspacePaths.Normalized(project.Root), project => project, WorkspacePaths.Comparer);
        return new WorkspaceFolderRoles(_folders, _withProject).Roles(root => projects.TryGetValue(root, out var project) ? project.ListedFiles(fileSystem) : []);
    }

    public void Refuse(RefusedFile file)
    {
        lock (_sync)
        {
            _refused.Add(file);
        }
    }

    public void Admit(RefusedFile file)
    {
        lock (_sync)
        {
            _refused.RemoveAll(refused => WorkspacePaths.Same(refused.Project, file.Project) && string.Equals(refused.RelativeUri, file.RelativeUri, WorkspacePaths.Comparison));
        }
    }
}
