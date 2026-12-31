using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.SDK.Server.Commands;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.LanguageServer.Workspace.Services;

/// <summary>
/// What the client's file operations made of the workspace.
/// </summary>
/// <param name="Reload">What the change of the project made of the documents of the workspace; the environment host and the symbols follow (<see cref="Completed"/>).</param>
/// <param name="NotAdded">The source files that are not in the project, and the module name the project has already, by their path relative to the workspace root.</param>
internal sealed record class WorkspaceFileOperationResult(WorkspaceReloadResult Reload, IReadOnlyList<(string RelativeUri, string ModuleName)> NotAdded)
{
    private Task<WorkspaceReloadResult>? _completed;

    /// <summary>
    /// Completes with what the change made of the workspace once the environment host composed its session and the symbols were defined; it does not complete while
    /// the host is not up, and is cancelled when the server stops.
    /// </summary>
    public Task<WorkspaceReloadResult> Completed
    {
        get => _completed ?? Task.FromResult(Reload);
        init => _completed = value;
    }
}

/// <summary>
/// <strong>LSP 3.17</strong> <c>workspace/didCreateFiles</c>, <c>workspace/didRenameFiles</c> and <c>workspace/didDeleteFiles</c>: the client created,
/// renamed or deleted files or folders of the workspace, and the project is made what the folder holds: written to its <c>.rdproj</c>, and loaded
/// (<see cref="IWorkspaceReloadService.ChangeAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// The server is the project file's only writer: a client tells it what it did to the file system, and does not write the project file itself. A source file
/// of the workspace's language is a module of the project, and a folder that holds one is a folder of the project; what a folder whose name starts with a dot
/// holds (<c>.git</c>, <c>.github</c>) is not, and neither is anything outside the workspace root. A created file is a module of the project whose folder holds it,
/// the closest one.
/// </para>
/// <para>
/// A companion file that was deleted on its own and is created again, as the undo of a deletion creates it, is listed in the workspace's first project as it
/// was there, or not at all when it was not.
/// Any other <c>.frx</c> that is created beside a form that project lists is one of its other files.
/// </para>
/// <para>
/// A module name is unique in a project (<strong>RD-VBAL §2.2.3.3</strong>): a file created with the <c>VB_Name</c> of a module the project has is not added
/// to it, and the client is told so.
/// </para>
/// <para>
/// A project file that cannot be read (<see cref="IProjectFileService.Unreadable"/>) is not written: the project the server keeps is not what the file says, and the
/// user's text is not replaced by it. The operation is refused with <see cref="ServerCommandRefusedException"/> and the client is told why.
/// The files the user created, renamed or deleted stay as they are on disk.
/// </para>
/// </remarks>
internal sealed class WorkspaceFileOperationService(
    IWorkspaceReloadService reload,
    IProjectFileService projectFiles,
    System.IO.Abstractions.IPath ioPath,
    System.IO.Abstractions.IFile ioFile,
    System.IO.Abstractions.IDirectory ioDirectory,
    Func<SupportedLanguage> language,
    IWorkspaceProjects workspaceProjects,
    IProjectFileWriter projectFileWriter,
    IWorkspaceDocumentService documents,
    States.IDocumentStateProvider documentStates,
    ILogger<WorkspaceFileOperationService> logger,
    IOptions<SdkAppOptions>? options = null)
{
    private static StringComparison PathComparison => WorkspacePaths.Comparison;

    // the entry in the primary project of each companion file the client deleted, and its place among the other files; no entry for one that was not listed.
    private readonly Dictionary<string, (int At, RDCoreFile? Entry)> _deletedCompanions = new(WorkspacePaths.Comparer);

    // a folder is added with every source file it holds. A companion file comes last: its form may be created with it.
    public async Task<WorkspaceFileOperationResult?> CreatedAsync(IEnumerable<Uri> uris, CancellationToken token)
    {
        var created = uris.OrderBy(IsCompanionFile).ToList();
        return await InOrderAsync(async () =>
        {
            // a file is a module of the project whose folder holds it. As for a rename, a primary project file that cannot be read does not leave the other
            // projects without theirs.
            var ofOthers = created.ToLookup(uri => OtherProjectOf(uri)?.Root);
            ServerCommandRefusedException? unreadable = null;
            WorkspaceFileOperationResult? result = null;
            try
            {
                result = await ChangeInOrderAsync((project, notAdded) =>
                {
                    foreach (var uri in ofOthers[null])
                    {
                        if (RelativeUriOf(project, uri) is { } path)
                        {
                            project = IsCompanionFile(uri) ? AddCompanion(project, path) : Add(project, path, notAdded);
                        }
                    }

                    return project;
                }, token);
            }
            catch (ServerCommandRefusedException refused)
            {
                unreadable = refused;
            }

            var refusedNames = await AddToOtherProjectsAsync(ofOthers, token);
            return unreadable is null ? result is null ? null : result with { NotAdded = [.. result.NotAdded, .. refusedNames] } : throw unreadable;
        });
    }

    // the project other than the primary one whose folder a file is in; none for a file of the primary project, and for one of no project.
    private WorkspaceProject? OtherProjectOf(Uri uri)
        => uri.IsFile && workspaceProjects.ClosestTo(uri.LocalPath) is { } closest && workspaceProjects.Projects.Skip(1).Any(other => ReferenceEquals(other, closest))
            ? closest
            : null;

    // the source files created in the folder of a project other than the primary one are modules of it, written to its own .rdproj, and its documents.
    private async Task<IReadOnlyList<(string RelativeUri, string ModuleName)>> AddToOtherProjectsAsync(ILookup<string?, Uri> created, CancellationToken token)
    {
        var notAdded = new List<(string, string)>();
        foreach (var project in workspaceProjects.Projects.Skip(1))
        {
            var changed = project.Project;
            foreach (var uri in created[project.Root].Where(uri => !IsCompanionFile(uri)))
            {
                if (RelativeUriOf(changed, uri) is { } path)
                {
                    changed = Add(changed, path, notAdded);
                }
            }

            var added = changed.ProjectInfo.Modules.Except(project.Project.ProjectInfo.Modules).ToList();
            if (added.Count == 0)
            {
                continue;
            }

            await projectFileWriter.SaveAsync(changed, token);
            workspaceProjects.Replace(project.Root, changed);
            foreach (var module in added)
            {
                var id = new TextDocumentIdentifier(new Uri(ioPath.GetFullPath(ioPath.Combine(project.Root, module.RelativeUri))));
                documentStates.Track(id);
                await documents.TryLoadAsync(id, project.Root);
            }

            logger.LogInformation("🗂️ Project '{project}' lists {files} file(s) more, which the client created.", project.Root, added.Count);
        }

        return notAdded;
    }

    private static bool IsCompanionFile(Uri uri)
        => FormDesigner.CompanionExtensions.Values.Contains(Path.GetExtension(uri.LocalPath), StringComparer.OrdinalIgnoreCase);

    // not for a rename: the .frx that takes the place of one set aside (StagedFile) is listed as that one was, or not at all.
    private ProjectFile AddCompanion(ProjectFile project, string path)
    {
        var info = project.ProjectInfo;
        if (info.OtherFiles.Any(file => IsPath(file.RelativeUri, path)))
        {
            return project;
        }

        var (at, entry) = _deletedCompanions.TryGetValue(path, out var deleted)
            ? deleted
            : (info.OtherFiles.Length, IsOfAForm(info, path) ? new RDCoreFile { RelativeUri = path } : null);
        return entry is null
            ? project
            : project with { ProjectInfo = info with { OtherFiles = [.. info.OtherFiles.Take(at), entry, .. info.OtherFiles.Skip(at)] } };
    }

    // a .frx has the name of its form, which is a .rdform while the client undoes its port.
    private static bool IsOfAForm(RDCoreProject info, string path)
    {
        var extension = FormDesigner.CompanionExtensions[".frm"];
        return path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            && info.Modules.Any(module => FormDesigner.CompanionExtensions.ContainsKey(Path.GetExtension(module.RelativeUri))
                && IsPath(Path.ChangeExtension(module.RelativeUri, extension), path));
    }

    private void RememberCompanions(ProjectFile project, IReadOnlyList<Uri> deleted)
    {
        var files = project.ProjectInfo.OtherFiles;
        foreach (var uri in deleted.Where(IsCompanionFile))
        {
            if (RelativeUriOf(project, uri) is { } path)
            {
                var at = Array.FindIndex(files, file => IsPath(file.RelativeUri, path));
                _deletedCompanions[path] = (at, at < 0 ? null : files[at]);
            }
        }
    }

    // a file or a folder renamed or moved; a folder is renamed with what it holds.
    public async Task<WorkspaceFileOperationResult?> RenamedAsync(IEnumerable<(Uri OldUri, Uri NewUri)> renames, CancellationToken token)
    {
        // a companion file renamed to what is no companion file was set aside, as a rename of a UserForm's control does with the .frx it replaces
        // (StagedFile): the client says so of that rename only, not of the file that takes its place, so the entry stays.
        var renamed = renames.Where(rename => !IsCompanionFile(rename.OldUri) || IsCompanionFile(rename.NewUri)).ToList();

        // the primary project and the others are one operation in the order the client did them: a second rename reads the projects the first made.
        return await InOrderAsync(async () =>
        {
            // the other projects are files of their own: a primary project file that cannot be read does not leave them listing the old paths.
            ServerCommandRefusedException? unreadable = null;
            WorkspaceFileOperationResult? result = null;
            try
            {
                result = await ChangeInOrderAsync((project, notAdded) => RenameInPrimaryProject(project, notAdded, renamed), token);
            }
            catch (ServerCommandRefusedException refused)
            {
                unreadable = refused;
            }

            await RenameInOtherProjectsAsync(renamed, token);
            return unreadable is null ? result : throw unreadable;
        });
    }

    private ProjectFile RenameInPrimaryProject(ProjectFile project, List<(string, string)> notAdded, IReadOnlyList<(Uri OldUri, Uri NewUri)> renamed)
    {
        foreach (var (oldUri, newUri) in renamed)
        {
            var oldPath = RelativeUriOf(project, oldUri);
            var newPath = RelativeUriOf(project, newUri);
            if (oldPath is not null && newPath is not null && Lists(project, oldPath))
            {
                project = Rename(project, oldPath, newPath);
            }
            else if (OutsideUriOf(project, oldUri) is { } listedOutside && Lists(project, listedOutside) && OutsideUriOf(project, newUri) is { } movedOutside)
            {
                // a file of another folder of the workspace that this project lists (..\Shared\Util.bas) is listed under its new path.
                project = Rename(project, listedOutside, movedOutside);
            }
            else
            {
                // moved in from outside the workspace, or out of it, or renamed from what was not a source file: it is what was created or deleted.
                project = oldPath is null ? project : Remove(project, oldPath);
                project = newPath is null ? project : Add(project, newPath, notAdded);
            }
        }

        return project;
    }

    // the projects other than the primary one list files too: what the client renamed is listed under its new path in each of them, written to its own .rdproj,
    // and the document of the file is moved to its new path, with its text and its version.
    private async Task RenameInOtherProjectsAsync(IReadOnlyList<(Uri OldUri, Uri NewUri)> renamed, CancellationToken token)
    {
        foreach (var project in workspaceProjects.Projects.Skip(1))
        {
            var changed = project.Project;
            var moved = new List<(string OldPath, string? NewPath)>();
            foreach (var (oldUri, newUri) in renamed.Where(rename => rename.OldUri.IsFile && rename.NewUri.IsFile))
            {
                changed = Retarget(changed, project.Root, oldUri.LocalPath, newUri.LocalPath, moved);
            }

            if (moved.Count == 0)
            {
                continue;
            }

            await projectFileWriter.SaveAsync(changed, token);
            workspaceProjects.Replace(project.Root, changed);
            foreach (var (oldPath, newPath) in moved)
            {
                var oldId = new TextDocumentIdentifier(new Uri(oldPath));
                if (newPath is null)
                {
                    documents.Leave(oldId, project.Root);
                    continue;
                }

                var newId = new TextDocumentIdentifier(new Uri(newPath));
                if (!documents.Move(oldId, newId))
                {
                    // another project that lists the file moved it already, or it is none yet: this project is a module of the document at its new path.
                    documentStates.Track(newId);
                    await documents.TryLoadAsync(newId, project.Root);
                }
            }

            logger.LogInformation("🗂️ Project '{project}' lists {files} file(s) under the path the client gave them.", project.Root, moved.Count);
        }
    }

    // every module and other file the project lists that is the renamed file, or under the renamed folder, is listed under the path it has now - a module renamed to what
    // is not a source file is no longer one - and so is every folder of the project that is the renamed folder, or under it.
    private ProjectFile Retarget(ProjectFile project, string root, string oldFull, string newFull, List<(string OldPath, string? NewPath)> moved)
    {
        (string Old, string Now, string Relative)? Moved(string relativeUri)
        {
            // a path that leads to another machine is no file of the project: it stays as the project lists it, and is not resolved.
            if (ProjectFilePaths.LeavesTheMachine(ioPath.FileSystem, root, relativeUri))
            {
                return null;
            }

            var full = ioPath.GetFullPath(ioPath.Combine(root, relativeUri));
            if (!WorkspaceFolders.Holds(oldFull, full))
            {
                return null;
            }

            var now = ioPath.GetFullPath(ioPath.Combine(newFull, ioPath.GetRelativePath(oldFull, full)));
            return (full, now, ioPath.GetRelativePath(root, now).Replace('\\', '/'));
        }

        var info = project.ProjectInfo;
        var modules = new List<RDCoreModule>();
        foreach (var module in info.Modules)
        {
            if (Moved(module.RelativeUri) is not { } target)
            {
                modules.Add(module);
            }
            else if (IsModuleFile(target.Relative))
            {
                modules.Add(module with { RelativeUri = target.Relative });
                moved.Add((target.Old, target.Now));
            }
            else
            {
                moved.Add((target.Old, null));
            }
        }

        var otherFiles = info.OtherFiles.Select(file =>
        {
            if (Moved(file.RelativeUri) is not { } target)
            {
                return file;
            }

            moved.Add((target.Old, target.Now));
            return file with { RelativeUri = target.Relative };
        }).ToArray();

        var folders = info.Folders.Select(folder => Moved(folder) is { } target ? target.Relative : folder).ToArray();

        return project with { ProjectInfo = info with { Modules = [.. modules], OtherFiles = otherFiles, Folders = folders } };
    }

    // a folder is removed with what it held, from the primary project and from the others.
    public async Task<WorkspaceFileOperationResult?> DeletedAsync(IEnumerable<Uri> uris, CancellationToken token)
    {
        var deleted = uris.ToList();
        return await InOrderAsync(async () =>
        {
            // as for a rename: a primary project file that cannot be read does not leave the other projects listing what is gone.
            ServerCommandRefusedException? unreadable = null;
            WorkspaceFileOperationResult? result = null;
            try
            {
                result = await ChangeInOrderAsync((project, _) =>
                {
                    RememberCompanions(project, deleted);
                    return RemoveDeleted(project, deleted);
                }, token);
            }
            catch (ServerCommandRefusedException refused)
            {
                unreadable = refused;
            }

            await RemoveFromOtherProjectsAsync(deleted, token);
            return unreadable is null ? result : throw unreadable;
        });
    }

    // what a project lists of what was deleted: a file or folder of its own, or one of another folder of the workspace (..\Shared\Util.bas).
    private ProjectFile RemoveDeleted(ProjectFile project, IReadOnlyList<Uri> deleted)
    {
        foreach (var uri in deleted)
        {
            if ((RelativeUriOf(project, uri) ?? OutsideUriOf(project, uri)) is { } path)
            {
                project = Remove(project, path);
            }
        }

        return project;
    }

    // the projects other than the primary one no longer list what was deleted, each written to its own .rdproj, and the documents are no longer theirs.
    private async Task RemoveFromOtherProjectsAsync(IReadOnlyList<Uri> deleted, CancellationToken token)
    {
        foreach (var project in workspaceProjects.Projects.Skip(1))
        {
            // a project whose own folder was deleted has no project file left to write, and writing one would bring the folder back.
            if (deleted.Any(uri => uri.IsFile && WorkspaceFolders.Holds(uri.LocalPath, project.Root)))
            {
                continue;
            }

            var changed = RemoveDeleted(project.Project, deleted);
            var (before, after) = (project.Project.ProjectInfo, changed.ProjectInfo);
            var files = FilesOf(before).Except(FilesOf(after)).ToList();
            if (files.Count == 0 && after.Folders.Length == before.Folders.Length)
            {
                continue;
            }

            await projectFileWriter.SaveAsync(changed, token);
            workspaceProjects.Replace(project.Root, changed);
            foreach (var file in files)
            {
                documents.Leave(new TextDocumentIdentifier(new Uri(ioPath.GetFullPath(ioPath.Combine(project.Root, file)))), project.Root);
            }

            logger.LogInformation("🗂️ Project '{project}' no longer lists {files} file(s) the client deleted.", project.Root, files.Count);
        }

        static IEnumerable<string> FilesOf(RDCoreProject info)
            => info.Modules.Select(module => module.RelativeUri).Concat(info.OtherFiles.Select(file => file.RelativeUri));
    }

    // the operations are done in the order the client did them, each from what the one before made of the project: a file created and then renamed is renamed.
    private readonly object _gate = new();
    private Task _last = Task.CompletedTask;

    private Task<TResult> InOrderAsync<TResult>(Func<Task<TResult>> operation)
    {
        lock (_gate)
        {
            var next = _last.ContinueWith(_ => operation(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            _last = next;
            return next;
        }
    }

    private async Task<WorkspaceFileOperationResult?> ChangeInOrderAsync(Func<ProjectFile, List<(string, string)>, ProjectFile> change, CancellationToken token)
    {
        var notAdded = new List<(string, string)>();
        // the project is written and its documents are made what it lists; the host and the symbols follow without this operation, or those the client sent after it, waiting for them.
        // The project the server keeps is not what the file says when the file no longer reads, and writing it would replace the user's text with a project they did
        // not write: asked under the lock of the changes, so the file is not read in between. When it is refused, the project the server keeps is not changed
        // and the project file is not written.
        if (await reload.BeginChangeAsync(project =>
            {
                if (projectFiles.Unreadable is { } unreadable)
                {
                    throw new ServerCommandRefusedException(string.Format(WorkspaceMessages.ProjectFileUnreadable, unreadable.Reason));
                }

                return change(project, notAdded);
            }, token) is not { } step)
        {
            return null;
        }

        var result = step.Started;
        if (logger.IsEnabled(LogLevel.Information) && !result.IsUnchanged)
        {
            logger.LogInformation("🗂️ The client's file operations changed the project: {added} file(s) added, {removed} removed.", result.Added, result.Removed);
        }

        return new WorkspaceFileOperationResult(result, notAdded) { Completed = step.Completed };
    }

    // a file is a module when it is a source file, and nothing of the project otherwise; a folder is added with what it holds.
    private ProjectFile Add(ProjectFile project, string path, List<(string, string)> notAdded)
    {
        var fullPath = ioPath.Combine(project.Uri, path);
        if (ioDirectory.Exists(fullPath))
        {
            var files = ioDirectory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories)
                .Select(file => ioPath.GetRelativePath(project.Uri, file).Replace('\\', '/'))
                .Where(file => !IsUnderADotFolder(file))
                .Order(StringComparer.Ordinal);
            foreach (var file in files)
            {
                project = AddModule(project, file, notAdded);
            }

            return project;
        }

        return AddModule(project, path, notAdded);
    }

    private ProjectFile AddModule(ProjectFile project, string path, List<(string, string)> notAdded)
    {
        if (!IsModuleFile(path) || project.ProjectInfo.Modules.Any(module => IsPath(module.RelativeUri, path)))
        {
            return project;
        }

        var name = ModuleName.Resolve(ReadSource(project, path), path);
        if (project.ProjectInfo.Modules.Any(module => string.Equals(NameOf(project, module), name, StringComparison.OrdinalIgnoreCase)))
        {
            notAdded.Add((path, name));
            return project;
        }

        project = project.WithModule(new RDCoreModule { RelativeUri = path });
        return WithFoldersOf(project, path);
    }

    // a folder holds what is under it: a path is the folder's when it is the folder or under it.
    private static ProjectFile Remove(ProjectFile project, string path)
    {
        var info = project.ProjectInfo;
        return project with
        {
            ProjectInfo = info with
            {
                Modules = [.. info.Modules.Where(module => !IsUnder(module.RelativeUri, path))],
                OtherFiles = [.. info.OtherFiles.Where(file => !IsUnder(file.RelativeUri, path))],
                Folders = [.. info.Folders.Where(folder => !IsUnder(folder, path))],
            },
        };
    }

    // what the project lists keeps what it is (a document module keeps its document class) and is listed under its new path; a module renamed to what is not a
    // source file is no longer a module.
    private ProjectFile Rename(ProjectFile project, string oldPath, string newPath)
    {
        var info = project.ProjectInfo;
        project = project with
        {
            ProjectInfo = info with
            {
                Modules = [.. info.Modules
                    .Select(module => IsUnder(module.RelativeUri, oldPath) ? module with { RelativeUri = Moved(module.RelativeUri, oldPath, newPath) } : module)
                    .Where(module => IsModuleFile(module.RelativeUri))],
                OtherFiles = [.. info.OtherFiles
                    .Select(file => IsUnder(file.RelativeUri, oldPath) ? file with { RelativeUri = Moved(file.RelativeUri, oldPath, newPath) } : file)],
                Folders = [.. info.Folders.Select(folder => IsUnder(folder, oldPath) ? Moved(folder, oldPath, newPath) : folder)],
            },
        };

        return WithFoldersOf(project, newPath);
    }

    // every folder a listed path is in is a folder of the project.
    private static ProjectFile WithFoldersOf(ProjectFile project, string path)
    {
        // a file of another folder of the workspace is in no folder of this project.
        if (path.StartsWith("../", StringComparison.Ordinal))
        {
            return project;
        }

        var folders = project.ProjectInfo.Folders.ToList();
        for (var separator = path.IndexOf('/'); separator > 0; separator = path.IndexOf('/', separator + 1))
        {
            var folder = path[..separator];
            if (!folders.Any(existing => IsPath(existing, folder)))
            {
                folders.Add(folder);
            }
        }

        return folders.Count == project.ProjectInfo.Folders.Length
            ? project
            : project with { ProjectInfo = project.ProjectInfo with { Folders = [.. folders.Order(StringComparer.Ordinal)] } };
    }

    private static bool Lists(ProjectFile project, string path)
        => project.ProjectInfo.Modules.Any(module => IsUnder(module.RelativeUri, path))
            || project.ProjectInfo.OtherFiles.Any(file => IsUnder(file.RelativeUri, path))
            || project.ProjectInfo.Folders.Any(folder => IsUnder(folder, path));

    // the path relative to the workspace root, separated by '/'; nothing for what is outside it, the project file, or what a dot folder holds.
    private string? RelativeUriOf(ProjectFile project, Uri uri)
    {
        if (!uri.IsFile)
        {
            return null;
        }

        var relative = ioPath.GetRelativePath(project.Uri, uri.LocalPath).Replace('\\', '/');
        return relative == "." || relative.StartsWith("../", StringComparison.Ordinal) || relative == ".." || ioPath.IsPathRooted(relative) || IsUnderADotFolder(relative)
            ? null
            : relative;
    }

    // the path, relative to the project's folder, of a file another folder of the workspace holds (../Shared/Util.bas); nothing for a file no folder of the workspace
    // holds, and nothing for one the project's own folder holds.
    private string? OutsideUriOf(ProjectFile project, Uri uri)
    {
        if (!uri.IsFile || !workspaceProjects.Folders.Contains(uri.LocalPath))
        {
            return null;
        }

        var relative = ioPath.GetRelativePath(project.Uri, uri.LocalPath).Replace('\\', '/');
        return relative.StartsWith("../", StringComparison.Ordinal) ? relative : null;
    }

    private static bool IsUnderADotFolder(string relativePath) => relativePath.Split('/').Any(segment => segment.StartsWith('.'));

    // a module of the workspace is a file of one of its language's module types: a BASIC workspace's are .bas, .cls, .frm and .doccls files, not the
    // shell's programs.
    private bool IsModuleFile(string path)
    {
        return language().IsModuleFile(path);
    }

    private string NameOf(ProjectFile project, RDCoreModule module)
        => ModuleName.Resolve(ReadSource(project, module.RelativeUri), module.RelativeUri);

    // a file that leads to another machine is not read, as one that is not there.
    private string? ReadSource(ProjectFile project, string relativeUri)
    {
        if (ProjectFilePaths.LeavesTheMachine(ioPath.FileSystem, project.Uri, relativeUri))
        {
            return null;
        }

        var path = ioPath.Combine(project.Uri, relativeUri);
        try
        {
            return ioFile.Exists(path)
                ? ModuleFileText.Decode(ioFile.ReadAllBytes(path), options?.Value.Environment.AnsiCodePage ?? ModuleFileText.DefaultAnsiCodePage).Text
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogTrace(exception, "Could not read '{path}' to resolve its module name; the file name is its name.", path);
            return null;
        }
    }

    private static string Normalized(string path) => path.Replace('\\', '/');

    private static bool IsPath(string path, string other) => string.Equals(Normalized(path), other, PathComparison);

    private static bool IsUnder(string path, string folder)
    {
        var normalized = Normalized(path);
        return string.Equals(normalized, folder, PathComparison) || normalized.StartsWith(folder + "/", PathComparison);
    }

    private static string Moved(string path, string oldPath, string newPath) => newPath + Normalized(path)[oldPath.Length..];
}
