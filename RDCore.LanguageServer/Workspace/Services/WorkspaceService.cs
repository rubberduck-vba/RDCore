using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;

namespace RDCore.LanguageServer.Workspace.Services;

/// <summary>
/// Defines methods for loading the workspace: its project file, its projects and their files, and the change of its folders.
/// </summary>
/// <remarks>
/// Synchronizes the in-memory representation of the workspace with the file system and the project file on disk.
/// </remarks>
internal interface IWorkspaceService
{
    /// <summary>
    /// Asynchronously loads the workspace from the specified root directory, including all modules and other files defined in the project file.
    /// </summary>
    Task LoadAsync(string workspaceRoot);

    /// <summary>
    /// The other files of every project loaded, from the project files as they are now: what a project lists as another file and no project lists as a
    /// module, held by a folder of the workspace.
    /// </summary>
    IReadOnlyList<TextDocumentIdentifier> OtherFilesOfTheProjects();

    /// <summary>
    /// Refuses the files the projects list, as their files are now, that lead to another machine (<see cref="IWorkspaceProjects.Refused"/>), and forgets the refusal
    /// of those no project lists any more.
    /// </summary>
    void RefuseWhatLeavesTheMachine();

    /// <summary>
    /// Loads the workspace a client opened with several folders: the project of the first, which is the one the server runs, and the project of each of the
    /// others that is a project folder (<see cref="RDCore.SDK.Workspace.WorkspaceFolderRoles"/>). A file a project lists that no folder holds is refused
    /// (<see cref="IWorkspaceProjects.Refused"/>).
    /// </summary>
    /// <param name="workspaceRoot">The first folder, the primary project's.</param>
    /// <param name="folders">The folders the client gave, the first included or not.</param>
    Task LoadAsync(string workspaceRoot, IReadOnlyList<string> folders);

    /// <summary>
    /// Loads the workspace as <see cref="LoadAsync(string, IReadOnlyList{string})"/> does, and offers the user to regenerate a project file that can't be read
    /// (<see cref="ProjectFileRegeneration"/>): when they accept, the file is kept next to itself, and the project is made again from the source files of its
    /// folder, and written.
    /// </summary>
    /// <param name="workspaceRoot">The first folder, the primary project's.</param>
    /// <param name="folders">The folders the client gave, the first included or not.</param>
    /// <param name="ask">
    /// Asks the user to choose among the buttons, and answers the one they chose, or <see langword="null"/>; <see langword="null"/> when nobody is there to ask
    /// (<see cref="RDCore.SDK.Platform.Protocol.RDCoreInitializationOptions.Unattended"/>), and a project file that can't be read is not loaded.
    /// </param>
    /// <param name="token">A token that cancels the question.</param>
    /// <param name="takeLanguage">
    /// Takes the language the primary project's file says the workspace is written in (<see cref="SupportedLanguages.OfProject"/>), once the file is read and
    /// before anything is loaded in that language; <see langword="null"/> when the client named the language, which wins. A project the server made up for a
    /// folder (<see cref="ProjectFile.IsSynthesized"/>) is made again once its language is taken, of that language's source files.
    /// </param>
    Task LoadAsync(string workspaceRoot, IReadOnlyList<string> folders, Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>>? ask, CancellationToken token = default,
        Action<SupportedLanguage>? takeLanguage = null);

    /// <summary>
    /// Whether what the client gave when it initialized was not loaded: the load failed, and the workspace is not up. <see cref="LoadAwaitedAsync"/> loads it.
    /// </summary>
    bool IsAwaitingProject { get; }

    /// <summary>
    /// Loads the workspace the client gave when it initialized, once the server runs and the load that was due then failed (a project file that could not be
    /// read), the way that load did, with the same root, folders and language, and with no question asked: the user is not at the initialize any more.
    /// </summary>
    /// <param name="token">A token that cancels the load.</param>
    /// <exception cref="InvalidOperationException">No load is awaited (<see cref="IsAwaitingProject"/>).</exception>
    /// <exception cref="InvalidDataException">The project file cannot be read; the workspace stays awaited.</exception>
    Task LoadAwaitedAsync(CancellationToken token = default);

    /// <summary>
    /// Takes the language the primary project's file says once the file was read again, with what loading the workspace took it with: a project imported
    /// from a Visual Basic 6 project once the workspace is open is written in VB6 from then on.
    /// </summary>
    /// <returns>
    /// The language taken; <see langword="null"/> when it is the language the workspace was written in, when the file says none, and when the client named
    /// the language, which wins.
    /// </returns>
    SupportedLanguage? RetakeLanguage();

    /// <summary>
    /// What the client is told of the format the primary project's file says it is in (<see cref="ProjectFile.SchemaOf"/>), once the workspace is loaded: a
    /// format older or newer than this platform's, or no format's version, as the log says it too.
    /// </summary>
    /// <remarks>
    /// <see langword="null"/> when the file is in this platform's format, when it says no format, and when the folder has no project file.
    /// </remarks>
    LogMessageParams? FormatNote { get; }

    /// <summary>
    /// Makes the workspace what its folders are once the client added some or removed some (<strong>LSP 3.17</strong> <c>workspace/didChangeWorkspaceFolders</c>),
    /// as <see cref="LoadAsync(string, IReadOnlyList{string})"/> makes it of the folders the client gave when it initialized: an added folder that is a project
    /// folder (<see cref="RDCore.SDK.Workspace.WorkspaceFolderRoles"/>) is a project, a file a project lists is loaded once a folder holds it, and refused once
    /// none does (<see cref="IWorkspaceProjects.Refused"/>). The project of a folder that was removed is dropped, with its documents no project that is left
    /// lists; the primary project is never dropped, and its folder stays one of the workspace.
    /// </summary>
    /// <remarks>
    /// Only the documents the projects gain are loaded, and only those they no longer have are let go of: the others are as they were. What is made of them
    /// (parsed, defined in the environment host) is the caller's to do (<see cref="IWorkspaceReloadService.BeginChangeFoldersAsync"/>).
    /// </remarks>
    /// <param name="added">The folders the client added.</param>
    /// <param name="removed">The folders the client removed.</param>
    /// <param name="token">A token that cancels the change before a project or a document is loaded.</param>
    Task<WorkspaceFoldersChange> ChangeFoldersAsync(IReadOnlyList<string> added, IReadOnlyList<string> removed, CancellationToken token = default);
}

/// <summary>
/// What a change of the workspace's folders made of the documents of its projects (<see cref="IWorkspaceService.ChangeFoldersAsync"/>).
/// </summary>
/// <param name="Loaded">The documents of code the projects gained, which are to be parsed.</param>
/// <param name="LeftThePrimaryProject">The modules the primary project no longer has, with the name of their document: the environment host forgets them.</param>
/// <param name="Added">The files the projects have now that they did not.</param>
/// <param name="Removed">The files they no longer have.</param>
internal sealed record class WorkspaceFoldersChange(
    IReadOnlyList<TextDocumentIdentifier> Loaded,
    IReadOnlyList<(TextDocumentIdentifier Id, string Name)> LeftThePrimaryProject,
    int Added,
    int Removed)
{
    /// <summary>
    /// The folders are what they were, or what changed of them changed no file of a project.
    /// </summary>
    public static WorkspaceFoldersChange None { get; } = new([], [], 0, 0);

    /// <summary>
    /// Whether no project gained a file, nor lost one.
    /// </summary>
    public bool IsUnchanged => Added == 0 && Removed == 0;
}

internal class WorkspaceService(IServerStateProvider serverStateProvider,
    ILogger<WorkspaceService> logger,
    System.IO.Abstractions.IPath ioPath,
    System.IO.Abstractions.IFile ioFile,
    IProjectFileService projectFileService,
    IWorkspaceDocumentService documentService,
    States.IDocumentStateProvider documentStateProvider,
    Func<SupportedLanguage> language,
    IWorkspaceProjects projects,
    RDCore.SDK.Workspace.IProjectFileLoader projectFileLoader) : IWorkspaceService
{
    private readonly IWorkspaceProjects _projects = projects;
    private RDCoreProject ProjectInfo => projectFileService.Project.ProjectInfo!;


    // what takes the language the project's file says, when the client named none: what the workspace was loaded with.
    private Action<SupportedLanguage>? _takeLanguage;

    public SupportedLanguage? RetakeLanguage()
    {
        if (_takeLanguage is null || SupportedLanguages.OfProject(ProjectInfo) is not { } said || said.Id == language().Id)
        {
            return null;
        }

        _takeLanguage(said);
        logger.LogInformation("The workspace is written in {language} ('{id}') from now on, as its project file says.", said.Name, said.Id);
        return said;
    }

    public Task LoadAsync(string workspaceRoot) => LoadAsync(workspaceRoot, [workspaceRoot]);

    public Task LoadAsync(string workspaceRoot, IReadOnlyList<string> folders) => LoadAsync(workspaceRoot, folders, ask: null);

    public async Task LoadAsync(string workspaceRoot, IReadOnlyList<string> folders, Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>>? ask, CancellationToken token = default,
        Action<SupportedLanguage>? takeLanguage = null)
    {
        if (serverStateProvider.State.Value != ServerStateValue.Initializing)
        {
            logger.LogWarning("Operation is invalid in the current state, workspace will not be loaded; an exception will be thrown.");
            throw new InvalidServerStateException();
        }

        // what the client gave is kept until the workspace is loaded: a project file that cannot be read leaves the server running with no workspace, and it is
        // loaded the same way once the file is fixed.
        _awaited = new Start(workspaceRoot, folders, takeLanguage);
        await LoadStartAsync(_awaited, ask, token);
    }

    // what the client gave when it initialized, of a workspace that is not loaded yet.
    private sealed record Start(string Root, IReadOnlyList<string> Folders, Action<SupportedLanguage>? TakeLanguage);

    private volatile Start? _awaited;

    public bool IsAwaitingProject => _awaited is not null;

    public Task LoadAwaitedAsync(CancellationToken token = default)
        => LoadStartAsync(_awaited ?? throw new InvalidOperationException("No workspace is awaited."), ask: null, token);

    private async Task LoadStartAsync(Start start, Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>>? ask, CancellationToken token)
    {
        var (workspaceRoot, folders, takeLanguage) = start;

        // the root is the workspace's before its project file is read: a project file that can't be read loads no project, and what the client runs is still run
        // there, as in a folder with no modules.
        documentService.Initialize(workspaceRoot);
        await LoadProjectFileAsync(workspaceRoot, ask, token);
        LogSchemaOf(projectFileService.Project);

        // the source files and the libraries are the language's: what the project file says of it is taken before either is loaded.
        _takeLanguage = takeLanguage;
        if (takeLanguage is not null && SupportedLanguages.OfProject(ProjectInfo) is { } said)
        {
            var madeIn = language();
            takeLanguage(said);
            logger.LogInformation("The workspace is written in {language} ('{id}'), as its project file says.", said.Name, said.Id);

            // a project made up for a folder holds the source files of the language it was made in: one whose .vbp says it is VB6's is made again, of
            // VB6's source files.
            if (projectFileService.Project.IsSynthesized && said.Id != madeIn.Id)
            {
                await projectFileService.LoadAsync(workspaceRoot);
            }
        }

        // the root is a folder of the workspace whether or not the client lists it among its folders.
        string[] all = [workspaceRoot, .. folders];
        _projects.Initialize(workspaceRoot, folders, all.Where(HoldsAProject));
        await LoadOtherProjectsAsync(known: []);
        await LoadWorkspaceFilesAsync();

        _awaited = null;
        logger.LogInformation("✅ LoadAsync completed. Workspace was loaded successfully.");
    }

    // a project file that can't be read is regenerated from the source files of its folder, when the user says to; the file is kept next to it first.
    private async Task LoadProjectFileAsync(string workspaceRoot, Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>>? ask, CancellationToken token)
    {
        try
        {
            await projectFileService.LoadAsync(workspaceRoot);
            return;
        }
        catch (InvalidDataException exception) when (ask is not null)
        {
            var path = ioPath.Combine(workspaceRoot, ProjectFile.FileName);

            // a name that a link to another machine has is taken, and the link is not followed.
            var backup = ProjectFileRegeneration.BackupPathOf(path, name =>
                ProjectFilePaths.LeavesTheMachine(ioPath.FileSystem, workspaceRoot, ioPath.GetFileName(name)) || ioFile.Exists(name));
            if (!await ProjectFileRegeneration.AskAsync(path, backup, exception, TextOf(path), ask, token))
            {
                logger.LogWarning("⚠️ The project file can't be read, and was not regenerated: the workspace will not be loaded.");
                throw;
            }

            ioFile.Move(path, backup);
            logger.LogWarning("⚠️ The project file can't be read: it is kept as '{backup}', and regenerated from the source files of its folder.", backup);
            try
            {
                // the folder has no project file now: its project is the one its source files make, which is written.
                await projectFileService.LoadAsync(workspaceRoot);
                await projectFileService.SaveAsync();
            }
            catch (Exception regeneration)
            {
                // a project file that could not be written in its place is put back as it was: a folder left without one would be made up again at the next start,
                // without a word, and without what only the file said. The project its folder made is let go of, as for a project file the user would not have
                // regenerated: a change to it would otherwise be written over the file that was put back.
                projectFileService.Unload();
                try
                {
                    if (ioFile.Exists(path))
                    {
                        ioFile.Delete(path);
                    }

                    ioFile.Move(backup, path);
                    logger.LogError("❌ The project file could not be regenerated, and is back as it was: {reason}", regeneration.Message);
                }
                catch (Exception restore)
                {
                    logger.LogError("❌ The project file could not be regenerated ({reason}), nor put back: it is kept as '{backup}' ({restore}).",
                        regeneration.Message, backup, restore.Message);
                    // the user is the one to put it back: the load fails with where the file is, which the client is shown.
                    throw new ProjectFileNotPutBackException(path, backup, regeneration, restore);
                }

                throw;
            }
        }
    }

    // the text of a project file that couldn't be read as a project, for the question to say where it stops being valid in characters; none when it can't be read
    // at all, and the question then says it in the reader's bytes.
    private string? TextOf(string path)
    {
        try
        {
            return ioFile.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public LogMessageParams? FormatNote { get; private set; }

    // a project file is loaded whatever format it says it is in: a format that is not this platform's is said in the log, and to the client (FormatNote).
    private void LogSchemaOf(ProjectFile project)
    {
        FormatNote = null;
        switch (ProjectFile.SchemaOf(project.Version))
        {
            case ProjectFileSchemaMatch.Older:
                logger.LogInformation("📄 The project file is in the format {version}, older than this platform's {schema}: it is written in {schema} when it is next saved.",
                    project.Version, ProjectFile.SchemaVersion, ProjectFile.SchemaVersion);
                FormatNote = NoteOf(MessageType.Info, WorkspaceMessages.ProjectFileFormatOlder, project.Version);
                break;
            case ProjectFileSchemaMatch.NewerMinor:
                logger.LogWarning("⚠️ The project file is in the format {version}, newer than this platform's {schema}: what this platform doesn't know of it is kept as it is.",
                    project.Version, ProjectFile.SchemaVersion);
                FormatNote = NoteOf(MessageType.Warning, WorkspaceMessages.ProjectFileFormatNewerMinor, project.Version);
                break;
            case ProjectFileSchemaMatch.NewerMajor:
                logger.LogWarning("⚠️ The project file is in the format {version}, a major newer than this platform's {schema}: it was read as this platform reads its own, and may not say all it means to.",
                    project.Version, ProjectFile.SchemaVersion);
                FormatNote = NoteOf(MessageType.Warning, WorkspaceMessages.ProjectFileFormatNewerMajor, project.Version);
                break;
            case ProjectFileSchemaMatch.Unparseable:
                logger.LogWarning("⚠️ The project file says its format is '{version}', which is no format's version: it was read as this platform's {schema}.",
                    project.Version, ProjectFile.SchemaVersion);
                FormatNote = NoteOf(MessageType.Warning, WorkspaceMessages.ProjectFileFormatUnparseable, project.Version);
                break;
        }
    }

    private static LogMessageParams NoteOf(MessageType type, string format, string? version)
        => new() { Type = type, Message = string.Format(System.Globalization.CultureInfo.CurrentCulture, format, version, ProjectFile.SchemaVersion) };

    private bool HoldsAProject(string folder) => projectFileLoader.TryLocate(folder, out _);

    // the other folders of the workspace that are project folders, in the order the client gave them: whether a folder is one depends on what the projects before it list.
    // a folder that has its project already keeps it; one that was a folder of the workspace before (known) was said to be no project then.
    private async Task LoadOtherProjectsAsync(IReadOnlyList<string> known)
    {
        var primary = _projects.Projects[0].Root;
        foreach (var root in _projects.Folders.Roots.Where(root => !WorkspacePaths.Same(primary, root)))
        {
            if (_projects.Projects.Any(project => WorkspacePaths.Same(project.Root, root)))
            {
                continue;
            }

            if (_projects.Roles().First(entry => WorkspacePaths.Same(entry.Root, root)).Role != WorkspaceFolderRole.Project)
            {
                if (!known.Any(folder => WorkspacePaths.Same(folder, root)))
                {
                    logger.LogInformation("📁 '{folder}' holds sources a project lists, and is no project.", root);
                }

                continue;
            }

            var project = await projectFileLoader.LoadOrSynthesizeAsync(root, language());
            _projects.Add(new WorkspaceProject(root, project));
            logger.LogInformation("📁 Project '{name}' was loaded from '{folder}'.", project.ProjectInfo.Name, root);
        }
    }

    // a file a project lists: the project's folder, the file's address, whether it is an other file and no module, and the host document of a document module.
    private readonly record struct Listed(string Root, TextDocumentIdentifier Id, bool IsOther, DocClassType? Super);

    // a file a project lists is the same file of the same project whichever way the folder is spelled.
    private sealed class ListedComparer : IEqualityComparer<Listed>
    {
        public static ListedComparer Instance { get; } = new();

        public bool Equals(Listed x, Listed y) => WorkspacePaths.Same(x.Root, y.Root) && x.Id == y.Id;

        public int GetHashCode(Listed obj) => HashCode.Combine(WorkspacePaths.Comparer.GetHashCode(WorkspacePaths.Normalized(obj.Root)), obj.Id);
    }

    // each project's files: a path that climbs out of its folder (..\Shared\Util.bas) or is absolute is one only if a folder of the workspace holds it, and is refused
    // otherwise. A project imported from a .vbp lists any path, as VB6 does. One that leads to another machine is refused in every project, before it is resolved.
    private (List<Listed> Files, List<RefusedFile> Refused) Listing()
    {
        var listed = new List<Listed>();
        var refused = new List<RefusedFile>();
        foreach (var project in _projects.Projects)
        {
            var info = project.Project.ProjectInfo;
            foreach (var (file, isOther) in info.Modules.Select(module => ((RDCoreFile)module, false))
                .Concat(info.OtherFiles.Select(other => (other, !info.Modules.Any(module => string.Equals(module.RelativeUri, other.RelativeUri, WorkspacePaths.Comparison))))))
            {
                if (ProjectFilePaths.LeavesTheMachine(ioPath.FileSystem, project.Root, file.RelativeUri))
                {
                    refused.Add(new RefusedFile(project.Root, file.RelativeUri, LeavesTheMachine: true));
                    continue;
                }

                var path = ioPath.Combine(project.Root, file.RelativeUri);
                if (ioPath.IsPathRooted(file.RelativeUri) || WorkspacePaths.Climbs(file.RelativeUri))
                {
                    path = ioPath.GetFullPath(path);
                    if (!info.IsImported &&!_projects.Folders.Contains(path))
                    {
                        refused.Add(new RefusedFile(project.Root, file.RelativeUri));
                        continue;
                    }
                }

                listed.Add(new Listed(project.Root, new TextDocumentIdentifier(path), isOther, (file as RDCoreModule)?.Super));
            }
        }

        return (listed, refused);
    }

    private void Refuse(RefusedFile file)
    {
        _projects.Refuse(file);
        if (file.LeavesTheMachine)
        {
            logger.LogWarning("⚠️ '{file}' is listed by project '{project}' and leads to another machine: it is refused.", file.RelativeUri, file.Project);
        }
        else
        {
            logger.LogWarning("⚠️ '{file}' is listed by project '{project}' and no folder of the workspace holds it: it is refused.", file.RelativeUri, file.Project);
        }
    }

    // a file that was refused and that a folder holds now is no longer refused, nor one no project lists any more; one that is refused now and was not is.
    private void MakeRefused(IReadOnlyList<RefusedFile> now, Func<RefusedFile, bool> isRefusedAnew)
    {
        foreach (var file in _projects.Refused.Except(now))
        {
            _projects.Admit(file);
            logger.LogInformation("📁 '{file}' is listed by project '{project}', and is no longer refused.", file.RelativeUri, file.Project);
        }

        foreach (var file in now.Except(_projects.Refused).Where(isRefusedAnew).ToList())
        {
            Refuse(file);
        }
    }

    public void RefuseWhatLeavesTheMachine() => MakeRefused(Listing().Refused, file => file.LeavesTheMachine);

    public IReadOnlyList<TextDocumentIdentifier> OtherFilesOfTheProjects() => OtherFilesOf(Listing().Files);

    // a file one project lists as another file and another project as a module is a module: it is code.
    private static List<TextDocumentIdentifier> OtherFilesOf(List<Listed> listed)
        => [.. listed.Where(entry => entry.IsOther).Select(entry => entry.Id).Except(listed.Where(entry => !entry.IsOther).Select(entry => entry.Id))];

    // what the projects list as other files, and what they say their document modules are, said to the document service before any of their files is loaded.
    private void SayWhatTheProjectsList(List<Listed> listed)
    {
        // what a project lists as other files is loaded and tracked, and never parsed as code: a resource file, a README.
        documentService.SetOtherFiles(OtherFilesOf(listed));

        // what the projects say their document modules are, before any is loaded: the first project that lists a file says it.
        foreach (var project in listed.GroupBy(entry => entry.Root))
        {
            documentService.SetDocumentModules(project.Key, project.Where(entry => !entry.IsOther && entry.Super is not null)
                .Select(entry => KeyValuePair.Create(entry.Id, entry.Super!.Value)));
        }
    }

    private async Task LoadWorkspaceFilesAsync()
    {
        var (listed, refused) = Listing();
        foreach (var file in refused)
        {
            Refuse(file);
        }

        var files = listed.Select(entry => entry.Id).Distinct().ToList();

        // seed every known document as Unloaded before loading: the document service transitions
        // state per file and each transition is only valid from a tracked Unloaded state.
        documentStateProvider.Initialize(files);
        SayWhatTheProjectsList(listed);

        // the projects load their files one after the other, so that the project that lists a file first is the one the document belongs to; the files of one
        // project load together.
        foreach (var project in listed.GroupBy(entry => entry.Root))
        {
            await Task.WhenAll(project.Select(entry => documentService.TryLoadAsync(entry.Id, project.Key)));
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("✅ LoadWorkspaceFiles completed ({files} tasks).", files.Count);
        }
    }

    public async Task<WorkspaceFoldersChange> ChangeFoldersAsync(IReadOnlyList<string> added, IReadOnlyList<string> removed, CancellationToken token = default)
    {
        // a workspace that was not loaded has no folders to change: it is loaded when the server is started again.
        if (projectFileService.Project?.ProjectInfo is null || _projects.Projects.Count == 0)
        {
            logger.LogInformation("The workspace folders changed, and no workspace is loaded: nothing is done.");
            return WorkspaceFoldersChange.None;
        }

        var primary = _projects.Projects[0].Root;
        var known = _projects.Folders.Roots;
        bool IsKnown(string folder) => known.Any(root => WorkspacePaths.Same(root, folder));

        // the folder the server was started on is the primary project's, which the environment host runs: it stays a folder of the workspace, and its project stays.
        foreach (var folder in removed.Where(folder => WorkspacePaths.Same(folder, primary)))
        {
            logger.LogWarning("⚠️ The client removed '{folder}', the folder of the primary project: the project the server runs is kept, and its folder with it.", folder);
        }

        var gone = removed.Where(folder => !WorkspacePaths.Same(folder, primary) && IsKnown(folder)).ToList();
        var come = added.Where(folder => !IsKnown(folder) || gone.Any(other => WorkspacePaths.Same(other, folder))).Distinct(WorkspacePaths.Comparer).ToList();
        if (gone.Count == 0 && come.Count == 0)
        {
            return WorkspaceFoldersChange.None;
        }

        token.ThrowIfCancellationRequested();
        var before = Listing();

        // the folders that are gone go first, and their projects with them; those that came are folders after the ones that are left, as at initialize.
        _projects.RemoveFolders(gone);
        var dropped = new List<string>();
        foreach (var root in gone)
        {
            var project = _projects.Projects.FirstOrDefault(candidate => WorkspacePaths.Same(candidate.Root, root));
            if (project is not null && _projects.Remove(project.Root))
            {
                dropped.Add(project.Root);
                logger.LogInformation("📁 Project '{name}' was dropped: its folder '{folder}' is no folder of the workspace now.", project.Project.ProjectInfo.Name, project.Root);
            }
        }

        _projects.AddFolders(come, come.Where(HoldsAProject));

        // a folder that came is a project's as one given at initialize is; one that was a source folder of a project that is gone may be one now.
        await LoadOtherProjectsAsync(known: [.. known.Where(root => !gone.Any(folder => WorkspacePaths.Same(folder, root)))]);

        var after = Listing();
        var had = new HashSet<Listed>(before.Files, ListedComparer.Instance);
        var has = new HashSet<Listed>(after.Files, ListedComparer.Instance);
        var gained = after.Files.Where(entry => !had.Contains(entry)).Distinct(ListedComparer.Instance).ToList();
        var lost = before.Files.Where(entry => !has.Contains(entry)).Distinct(ListedComparer.Instance).ToList();

        MakeRefused(after.Refused, _ => true);
        SayWhatTheProjectsList(after.Files);
        foreach (var root in dropped)
        {
            documentService.SetDocumentModules(root, []);
        }

        // only the documents the projects gained are loaded: those loaded already keep the text, the version and the state they have, and a file another project
        // loaded before is one more project's. The projects load them one after the other, as at initialize.
        var loaded = new List<TextDocumentIdentifier>();
        foreach (var project in gained.GroupBy(entry => entry.Root))
        {
            var results = await Task.WhenAll(project.Select(async entry =>
            {
                var wasADocument = documentService.TryGetDocument(entry.Id.Uri.ToUri(), out _);
                documentStateProvider.Track(entry.Id);
                return (Entry: entry, IsNew: !wasADocument, IsLoaded: await documentService.TryLoadAsync(entry.Id, project.Key));
            }));

            // a document another project had was parsed already, and one the client has open was parsed when it was opened.
            loaded.AddRange(results.Where(result => result.IsNew && result.IsLoaded && !result.Entry.IsOther && !documentService.IsOpen(result.Entry.Id))
                .Select(result => result.Entry.Id));
        }

        // what a project no longer has is let go of once the others have what they gained: a document another project lists stays, one the client has open too.
        var leftThePrimaryProject = new List<(TextDocumentIdentifier Id, string Name)>();
        foreach (var entry in lost)
        {
            if (!entry.IsOther && WorkspacePaths.Same(entry.Root, primary) && documentService.TryGetDocument(entry.Id.Uri.ToUri(), out var document))
            {
                leftThePrimaryProject.Add((entry.Id, document.Name));
            }

            documentService.Leave(entry.Id, entry.Root);
        }

        logger.LogInformation("📁 The workspace folders changed ({come} added, {gone} removed): {gained} file(s) of its projects loaded, {lost} let go of.",
            come.Count, gone.Count, gained.Count, lost.Count);
        return new WorkspaceFoldersChange([.. loaded.Distinct()], leftThePrimaryProject, gained.Count, lost.Count);
    }
}