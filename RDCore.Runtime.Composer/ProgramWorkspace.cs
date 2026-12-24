using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;
using System.IO.Abstractions;

namespace RDCore.Runtime.Composer;

/// <summary>
/// A module of a program's workspace: its name and kind, as the module says them, and where it is.
/// </summary>
/// <param name="Name">The name the module declares (<c>Attribute VB_Name</c>), or its file name when it declares none.</param>
/// <param name="Type">A standard module or a class module, as its header says.</param>
/// <param name="RelativePath">Where the module is, relative to the root of the workspace.</param>
/// <param name="Source">The source of the module.</param>
/// <param name="Companion">
/// The content of the companion file its source names (a form's <c>.frx</c>), beside it; empty when it names none, when the file is not there, and when it
/// cannot be read.
/// </param>
/// <param name="CompanionProblem">Why the companion file could not be read; null when it was, when the module names none, and when the file is not there.</param>
internal sealed record class ProgramWorkspaceModule(string Name, ModuleType Type, string RelativePath, string Source, ReadOnlyMemory<byte> Companion = default,
    Exception? CompanionProblem = null)
{
    /// <summary>
    /// Every module the file declares (<see cref="ModuleKinds.ModulesOf(RDCoreModule, string?, SdkWorkspaceOptions)"/>): its own, which
    /// <see cref="Name"/> and <see cref="Type"/> are, then each block's.
    /// </summary>
    public IReadOnlyList<DeclaredModule> Declared { get; init; } = [new DeclaredModule(Name, Type, IsBlock: false)];
}

/// <summary>
/// A project of the workspace that the program's project references (<strong>RD-VBAL §2.2.3.2</strong>).
/// </summary>
/// <param name="Name">The name of the project, as the reference gives it.</param>
/// <param name="Workspace">The project's folder, read as a workspace of its own: its modules and its project file.</param>
internal sealed record class ReferencedProgramWorkspace(string Name, ProgramWorkspace Workspace);

/// <summary>
/// The code of a program, as <c>rdc bench</c>, <c>rdc run</c> and a composer read it: the modules of a workspace, and the project they make.
/// </summary>
/// <remarks>
/// A folder with a <c>.rdproj</c> is the project it describes: its modules, its references and its precompiler constants. A folder with none is the project
/// the language server makes of it (<see cref="IProjectFileLoader.LoadOrSynthesizeAsync"/>): every file under it that is written in the language, and a single
/// file is a project of that one module. The root of a workspace, a folder with a <c>.rdworkspace</c> and no <c>.rdproj</c>, is its primary project
/// (<see cref="WorkspaceFolderList.Primary"/>, <strong>RD-VBAL §2.2.3</strong>).
/// </remarks>
/// <param name="Root">The absolute path of the root of the workspace.</param>
/// <param name="Project">The project: what the session is composed from.</param>
/// <param name="Modules">The modules, in the order the project lists them.</param>
internal sealed record class ProgramWorkspace(string Root, RDCoreProject Project, IReadOnlyList<ProgramWorkspaceModule> Modules)
{
    /// <summary>
    /// The projects of the workspace the project references, in the order of its references: each one's name as the reference gives it, and its folder
    /// read as a workspace of its own, with the projects it references in turn (<see cref="ReferencedProjects"/>), those that close a circle excepted.
    /// </summary>
    public IReadOnlyList<ReferencedProgramWorkspace> ReferencedProjects { get; init; } = [];

    /// <summary>
    /// The projects the project references, and those they reference in turn, at any depth, each once by name (<strong>RD-VBAL §2.2.3.2</strong>): the
    /// project's own references first, then each one's. A session that runs the project defines them all, each seen by the projects that reference it.
    /// </summary>
    public IReadOnlyList<ReferencedProgramWorkspace> ReferencedAtAnyDepth
    {
        get
        {
            var all = new List<ReferencedProgramWorkspace>();
            Add(ReferencedProjects);
            return all;

            void Add(IReadOnlyList<ReferencedProgramWorkspace> level)
            {
                foreach (var each in level)
                {
                    if (!all.Any(known => string.Equals(known.Name, each.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        all.Add(each);
                    }
                }

                foreach (var each in level)
                {
                    Add(each.Workspace.ReferencedProjects);
                }
            }
        }
    }

    /// <summary>
    /// The module of the file the workspace was loaded from, when that file is a module of the project of its folder (<see cref="LoadAsync"/>);
    /// <see langword="null"/> when the workspace was loaded from a folder or its project file, or from a file that is a project of its own.
    /// </summary>
    public ProgramWorkspaceModule? Given { get; init; }

    /// <summary>
    /// The name of the program a build or a composition of the workspace writes: its project's, or, for a module file that is a project of its own, the
    /// file's, its project being named as MS-VBA names a new one (<see cref="RDCoreProject.DefaultName"/>).
    /// </summary>
    public string ProgramName { get => _programName ?? Project.Name; init => _programName = value; }

    private readonly string? _programName;

    /// <summary>
    /// The root of the workspace as its <c>file</c> URI (<see cref="SymbolUri.Root"/>): what its modules are addressed under.
    /// </summary>
    public Uri RootUri => SymbolUri.Root(Root);

    /// <summary>
    /// The modules of the workspace as a built or composed program records them: each module of each file, as its source declares it.
    /// </summary>
    public BuiltModule[] BuiltModules => [.. Modules.SelectMany(module => module.Declared.Select(
        declared => new BuiltModule(module.RelativePath, declared.Name, declared.Kind) { IsBlock = declared.IsBlock, IsPartial = declared.IsPartial }))];

    /// <summary>
    /// The <c>file</c> URI of a module of the workspace: the document its parse, and the instructions made of it, say they are written in.
    /// </summary>
    /// <remarks>
    /// Written as its URI, never as its path, as <see cref="SymbolUri.Root"/> writes a root: a parse travels as JSON, and the text of a path that begins with
    /// <c>/</c> is read back as a relative URI.
    /// </remarks>
    /// <param name="module">A module of the workspace.</param>
    public Uri DocumentOf(ProgramWorkspaceModule module) => new(new Uri(Path.Combine(Root, module.RelativePath)).AbsoluteUri);

    /// <summary>
    /// The workspace at <paramref name="path"/>: a module file, a folder, or a project file (a <c>.rdproj</c> or a <c>.vbp</c>), which names its folder.
    /// </summary>
    /// <param name="fileSystem">The file system the workspace is on.</param>
    /// <param name="projects">Reads a <c>.rdproj</c>, and makes the project of a folder that has none.</param>
    /// <param name="path">The file or the folder; a project file is read as the folder it is in, which is its project's.</param>
    /// <param name="token">A token that cancels the reading.</param>
    /// <param name="language">The language whose files are the modules of a folder that has no <c>.rdproj</c>; RD-VBA when it is not given.</param>
    /// <param name="ansiCodePage">
    /// The code page of a module file that has no byte order mark and is not valid UTF-8 (<see cref="ModuleFileText.Decode(byte[], int)"/>): the
    /// environment's.
    /// </param>
    /// <param name="inItsProject">
    /// Whether a module file that the <c>.rdproj</c> of its folder lists is loaded as that project, the file's module being <see cref="Given"/>, as
    /// <c>rdc run</c> and <c>rdc build</c> load it; a module file is a project of its own otherwise.
    /// </param>
    /// <param name="workspace">
    /// The workspace's settings, which say the files that declare modules in blocks
    /// (<see cref="ModuleKinds.ModulesOf(RDCoreModule, string?, SdkWorkspaceOptions)"/>); the defaults when they are not given.
    /// </param>
    /// <exception cref="FileNotFoundException">There is no such file or folder.</exception>
    /// <exception cref="ProjectFileRefusedException">The file at <paramref name="path"/>, or one the project is read from, leads to another machine.</exception>
    /// <exception cref="InvalidOperationException">
    /// A reference of the project to a project names no project of the workspace, or more than one; or a module of it leads to another machine
    /// (<see cref="ProjectFilePaths"/>).
    /// </exception>
    public static async Task<ProgramWorkspace> LoadAsync(IFileSystem fileSystem, IProjectFileLoader projects, string path, CancellationToken token = default,
        SupportedLanguage? language = null, int ansiCodePage = ModuleFileText.DefaultAnsiCodePage, bool inItsProject = false,
        SdkWorkspaceOptions? workspace = null)
    {
        workspace ??= new SdkWorkspaceOptions();
        var full = fileSystem.Path.GetFullPath(path);

        // a project file or a module named by itself may be a link: one that leads to another machine is refused before the file system is asked whether it is
        // there. A folder is opened wherever it is: whoever names it chose it.
        var isProjectFile = string.Equals(fileSystem.Path.GetFileName(full), ProjectFile.FileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileSystem.Path.GetExtension(full), ".vbp", StringComparison.OrdinalIgnoreCase);
        if (isProjectFile || SupportedLanguages.All.Any(each => each.IsModuleFile(full)))
        {
            ProjectFilePaths.ThrowIfRefused(fileSystem, fileSystem.Path.GetDirectoryName(full) ?? full, fileSystem.Path.GetFileName(full));
        }

        // a project file is read as the folder it is in, which is its project's: a file is otherwise a module.
        if (isProjectFile && fileSystem.File.Exists(full))
        {
            full = fileSystem.Path.GetDirectoryName(full)!;
        }

        if (fileSystem.File.Exists(full))
        {
            var root = fileSystem.Path.GetDirectoryName(full)!;
            if (inItsProject && projects.TryLocate(root, out _))
            {
                var folder = await LoadAsync(fileSystem, projects, root, token, language, ansiCodePage, workspace: workspace);
                if (folder.Modules.FirstOrDefault(module => WorkspacePaths.Same(fileSystem.Path.Combine(root, module.RelativePath), full)) is { } given)
                {
                    return folder with { Given = given };
                }
            }

            // the project of a file that is no folder's is the one the language server makes of it (RDCoreProject.DefaultName): its name is the same wherever
            // the file runs (Err.Source), and is never the file's module's (MS-VBAL §5.6.10). What is built of it is named after the file.
            var module = new RDCoreModule { RelativeUri = fileSystem.Path.GetFileName(full) };
            return Compose(fileSystem, root, new RDCoreProject { Name = RDCoreProject.DefaultName }, [module], ansiCodePage, workspace) with
            {
                ProgramName = fileSystem.Path.GetFileNameWithoutExtension(full),
            };
        }

        if (!fileSystem.Directory.Exists(full))
        {
            var message = string.Format(CultureInfo.CurrentUICulture, Resources.ProgramWorkspace_NeitherModuleNorFolder, path);
            throw new FileNotFoundException(message, path);
        }

        // RD-VBAL §2.2.3: the root of a workspace is no project. The program is its primary project (WorkspaceFolderList.Primary, the first folder its
        // .rdworkspace loads), with the projects that one references; every other project of the workspace is analyzed and not run.
        if (!projects.TryLocate(full, out _) && WorkspaceFolderList.Read(fileSystem, full) is { } listed && WorkspacePaths.Same(listed.Root, full))
        {
            return listed.Primary is { } primary
                ? await LoadAsync(fileSystem, projects, primary.Path, token, language, ansiCodePage, workspace: workspace)
                : throw new InvalidOperationException(string.Join(Environment.NewLine,
                    [string.Format(CultureInfo.CurrentUICulture, Resources.ProgramWorkspace_NoProjectToRun, path, WorkspaceFile.FileName),
                     .. listed.Refused.Select(refused => refused.ToMessage(listed.WorkspaceFilePath))]));
        }

        // a folder with no .rdproj is a project of its own, with no references.
        var project = (await projects.LoadOrSynthesizeAsync(full, language ?? SupportedLanguages.RDVBA, token)).ProjectInfo;
        return Compose(fileSystem, full, project, ModulesOf(fileSystem, full, project), ansiCodePage, workspace) with
        {
            ReferencedProjects = projects.TryLocate(full, out _)
                ? await ReferencedAsync(fileSystem, projects, full, project, ansiCodePage, workspace, token)
                : [],
        };
    }

    /// <summary>
    /// The workspace at <paramref name="path"/>, as <see cref="LoadAsync"/> loads it, or why it was not loaded: there is no such file or folder, a file of it
    /// cannot be read, or its project is refused.
    /// </summary>
    /// <returns>The workspace, or <see langword="null"/> and the message that says why it was not loaded.</returns>
    public static async Task<(ProgramWorkspace? Workspace, string? Failure)> TryLoadAsync(IFileSystem fileSystem, IProjectFileLoader projects, string path,
        CancellationToken token, int ansiCodePage, bool inItsProject, SdkWorkspaceOptions workspace)
    {
        try
        {
            return (await LoadAsync(fileSystem, projects, path, token, ansiCodePage: ansiCodePage, inItsProject: inItsProject, workspace: workspace), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            return (null, exception.Message);
        }
    }

    // the projects of the workspace the project references (WorkspaceProjects.ReferencedAsync): a reference that names no project, or more than one, refuses
    // the load, naming it.
    // Each referenced project reads its own references in turn (the language server composes it with them, ReferencedProjectService), except those that
    // are being read, which close a circle; one of its references that names no project is no refusal of the load: the language server says it.
    private static async Task<IReadOnlyList<ReferencedProgramWorkspace>> ReferencedAsync(
        IFileSystem fileSystem, IProjectFileLoader projects, string root, RDCoreProject project, int ansiCodePage, SdkWorkspaceOptions options,
        CancellationToken token)
    {
        return [.. (await WorkspaceProjects.ReferencedTreeAsync(fileSystem, projects, root, project, token)).Select(Workspace)];

        ReferencedProgramWorkspace Workspace(ReferencedNode node)
            => new(node.Name, Compose(fileSystem, node.Root, node.Project, ModulesOf(fileSystem, node.Root, node.Project), ansiCodePage, options) with
            {
                ReferencedProjects = [.. node.References.Select(Workspace)],
            });
    }

    // the modules the project lists: one that leads to another machine is not opened, and refuses the load as one that is not there does, for a program does not
    // run without a module of it.
    private static RDCoreModule[] ModulesOf(IFileSystem fileSystem, string root, RDCoreProject project)
        => project.Modules.FirstOrDefault(module => ProjectFilePaths.LeavesTheMachine(fileSystem, root, module.RelativeUri)) is { } refused
            ? throw new InvalidOperationException(ProjectFilePaths.RefusalOf(root, refused.RelativeUri))
            : project.Modules;

    // the project lists the modules by where they are, and says which are document modules; the session reads the same files, in their own encoding, a form's
    // companion file with its module as the language server reads it, and the standard library is referenced first, as it always is.
    private static ProgramWorkspace Compose(
        IFileSystem fileSystem, string root, RDCoreProject project, IReadOnlyList<RDCoreModule> listed, int ansiCodePage, SdkWorkspaceOptions workspace)
    {
        var modules = listed.Select(module =>
        {
            var path = fileSystem.Path.Combine(root, module.RelativeUri);
            var source = ModuleFileText.Decode(fileSystem.File.ReadAllBytes(path), ansiCodePage).Text;
            var companion = FormDesigner.ReadCompanion(fileSystem, path, source, out var problem);
            var declared = ModuleKinds.ModulesOf(module, source, workspace);
            return new ProgramWorkspaceModule(declared[0].Name, declared[0].Kind, module.RelativeUri, source, companion, problem) { Declared = declared };
        }).ToArray();

        // the standard library is every project's own, and no reference of it.
        return new ProgramWorkspace(root, project with
        {
            Name = project.Name is { Length: > 0 } ? project.Name : "Bench",
            Modules = [.. listed.Select(module => new RDCoreModule { RelativeUri = module.RelativeUri, Super = module.Super })],
            References = [.. project.References.Where(reference => !reference.IsStandardLibrary)],
        }, modules);
    }
}
