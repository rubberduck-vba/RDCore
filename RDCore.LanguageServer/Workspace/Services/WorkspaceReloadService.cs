using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.States;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.Text.Json;
using RDCore.SDK.Platform.Components;
using RDCore.Symbols;

namespace RDCore.LanguageServer.Workspace.Services;

/// <summary>
/// Makes the workspace what its project file lists now, once a client said the <c>.rdproj</c> changed: the files it lists that were not loaded are loaded and
/// parsed, the ones it no longer lists are taken out, and the whole workspace is defined again in the environment host, in its three phases.
/// </summary>
/// <remarks>
/// The project file is read when the server initializes (<see cref="IWorkspaceService.LoadAsync"/>); a client that rewrites it while the server runs says so with
/// <c>workspace/didChangeWatchedFiles</c>, and this is what is done about it. The client owns the file system: the server is told, and watches only for a client
/// that does not say it watches (<see cref="Server.Handlers.Workspace.WorkspaceFileSystemWatcher"/>).
/// <para>
/// The client is told of a workspace that is not what it was (<see cref="IWorkspaceRefresh"/>): what it shows of each document may be of what changed.
/// </para>
/// <para>
/// The server writes the project file itself when the client creates, renames or deletes a file of the workspace (<see cref="ChangeAsync"/>): it is the
/// project file's only writer. A client that watches the project file then says it changed, and reading it again changes nothing.
/// </para>
/// </remarks>
internal interface IWorkspaceReloadService
{
    /// <summary>
    /// Reads the project file again, and makes the workspace what it lists. A workspace that was not loaded when the server started, as its project file could
    /// not be read (<see cref="IWorkspaceService.IsAwaitingProject"/>), is loaded and brought up by the reload, as it is after initialize.
    /// </summary>
    /// <param name="token">A token that cancels the reload.</param>
    /// <returns>
    /// What the reload changed - <see cref="WorkspaceReloadResult.Unchanged"/> when the project file lists what the workspace is, as when the server wrote it -
    /// or <see langword="null"/> when the server is not running a workspace it could reload.
    /// </returns>
    /// <exception cref="InvalidDataException">The project file is not valid; the workspace is left as it was.</exception>
    Task<WorkspaceReloadResult?> ReloadAsync(CancellationToken token);

    /// <summary>
    /// Reads the project file again as <see cref="ReloadAsync"/> does, and returns once the workspace's documents are what it lists: the environment host and the symbols
    /// follow, as for <see cref="BeginChangeAsync"/>.
    /// </summary>
    /// <param name="token">A token that cancels the reload before the documents are made.</param>
    /// <returns>The reload, and when it is done; <see langword="null"/> when the server is not running a workspace it could reload.</returns>
    /// <exception cref="InvalidDataException">The project file is not valid; the workspace is left as it was.</exception>
    Task<WorkspaceReloadStep?> BeginReloadAsync(CancellationToken token);

    /// <summary>
    /// Changes the project, writes the project file, and makes the workspace what it lists.
    /// </summary>
    /// <remarks>
    /// A project the server made up for a folder with no project file (<see cref="ProjectFile.IsSynthesized"/>) is written on its first change, and is a
    /// project file from then on.
    /// </remarks>
    /// <param name="change">What the project is to be, from what it is.</param>
    /// <param name="token">A token that cancels the change.</param>
    /// <returns>
    /// What the change made of the workspace - <see cref="WorkspaceReloadResult.Unchanged"/>, and nothing written, when the project is what it was - or
    /// <see langword="null"/> when the server is not running a workspace it could change.
    /// </returns>
    /// <exception cref="ProjectFileNotWrittenException">The file system would not let the project file be written; the project is what it was.</exception>
    /// <exception cref="IOException">The project file was written, and a file it lists could not be read.</exception>
    Task<WorkspaceReloadResult?> ChangeAsync(Func<ProjectFile, ProjectFile> change, CancellationToken token);

    /// <summary>
    /// Changes the project as <see cref="ChangeAsync"/> does (and, as it does, throws <see cref="ProjectFileNotWrittenException"/> when the file system would not let the
    /// project file be written), and returns once the project file is written and the workspace's documents are what it lists: the
    /// environment host and the symbols follow, in the order the changes were made, with no one waiting for them.
    /// </summary>
    /// <remarks>
    /// A host that is not up, or is starting, does not hold up the next change, nor a client's notifications that are read one after another: they are not waiting
    /// for it. What is left to do is cancelled by <see cref="Stop"/>.
    /// </remarks>
    /// <param name="change">What the project is to be, from what it is.</param>
    /// <param name="token">A token that cancels the change before the project file is written.</param>
    /// <returns>The change, and when it is done; <see langword="null"/> when the server is not running a workspace it could change.</returns>
    Task<WorkspaceReloadStep?> BeginChangeAsync(Func<ProjectFile, ProjectFile> change, CancellationToken token);

    /// <summary>
    /// Cancels what is left to do of the changes made so far, and of those that are made from now on: the server is going away.
    /// </summary>
    void Stop();

    /// <summary>
    /// A task that completes once no change is being made: the documents of each change read, and the environment host and the symbols what they list - those of a
    /// change made while it waits included. What a program that waits is checked against is the workspace once it is.
    /// </summary>
    /// <param name="token">A token that cancels the wait, and not the changes.</param>
    Task WhenIdleAsync(CancellationToken token);

    /// <summary>
    /// Reads again the files of the project that changed outside the editor - a <c>git checkout</c>, a module exported from the VBE - and defines the workspace
    /// again when one of them is not what was loaded.
    /// </summary>
    /// <remarks>
    /// Only a file the project lists is read: the project file says what the workspace is. A document the client has open is the client's, and its text is not
    /// read. A form's companion file (its <c>.frx</c>, its <c>.xaml</c>) is not the client's: one that changed reads again that of the listed module of the
    /// same name, open or not. A file whose text and companion are what was loaded is nothing changed, as when the server wrote it. A module whose file is gone
    /// is taken out of the environment host, and its document is missing until the project file no longer lists it.
    /// </remarks>
    /// <param name="files">The files that changed, created or were deleted.</param>
    /// <param name="token">A token that cancels the reload.</param>
    /// <returns>
    /// What was read again - <see cref="WorkspaceReloadResult.Unchanged"/> when no file is other than it was - or <see langword="null"/> when the server is not
    /// running a workspace.
    /// </returns>
    Task<WorkspaceReloadResult?> ReloadFilesAsync(IReadOnlyList<Uri> files, CancellationToken token);

    /// <summary>
    /// Reads the files again as <see cref="ReloadFilesAsync"/> does, and returns once their documents are read: the environment host and the symbols follow, as for
    /// <see cref="BeginChangeAsync"/>.
    /// </summary>
    /// <param name="files">The files that changed, created or were deleted.</param>
    /// <param name="token">A token that cancels the reload before the documents are read.</param>
    /// <returns>The reload, and when it is done; <see langword="null"/> when the server is not running a workspace.</returns>
    Task<WorkspaceReloadStep?> BeginReloadFilesAsync(IReadOnlyList<Uri> files, CancellationToken token);

    /// <summary>
    /// Makes the workspace what its folders are once a client added some or removed some (<strong>LSP 3.17</strong> <c>workspace/didChangeWorkspaceFolders</c>),
    /// and returns once the documents are what the projects list: the documents the projects gained are parsed, the modules the primary project no longer has are
    /// taken out of the environment host, and the symbols follow, as for <see cref="BeginChangeAsync"/>. The project file is what it was: the host composes its
    /// session again only when the files it lists name other modules than the host has, as a file no folder held until now does.
    /// </summary>
    /// <param name="change">Makes the projects and their documents what the folders are (<see cref="IWorkspaceService.ChangeFoldersAsync"/>), one change at a time
    /// with the others.</param>
    /// <param name="token">A token that cancels the change before the documents are made.</param>
    /// <returns>The change, and when it is done; <see langword="null"/> when the server is not running a workspace.</returns>
    Task<WorkspaceReloadStep?> BeginChangeFoldersAsync(Func<CancellationToken, Task<WorkspaceFoldersChange>> change, CancellationToken token);

    /// <summary>
    /// Says that the workspace was loaded, and that no client has a document of it open yet: the modules its files name now are those the environment host composes
    /// its session of when it starts, which a later change of a name is told from.
    /// </summary>
    void WorkspaceLoaded();

    /// <summary>
    /// Has the environment host compose its session again, and the workspace defined in it, when the text of a document names other modules than the host was last
    /// asked to compose its session of: the host makes a module of a session only as it composes it.
    /// </summary>
    /// <remarks>
    /// A name that is empty, as it is while it is typed, is no other name. A session the host kept, a program being in progress, is composed again by the first
    /// call once no program waits.
    /// </remarks>
    /// <param name="document">The document, whose text now is parsed.</param>
    /// <param name="token">A token that cancels the wait, and not what was begun.</param>
    /// <returns>
    /// Whether the whole workspace was defined again, the document as it is among it; <see langword="false"/> when there was nothing to do, or when the
    /// definition did not run to its end.
    /// </returns>
    Task<bool> FollowNamesAsync(Uri document, CancellationToken token);
}

/// <summary>
/// A change of the project that was made: the documents are what the project lists, and the host and the symbols follow.
/// </summary>
/// <param name="Started">What the change made of the documents: <see cref="WorkspaceReloadResult.IsHostComposed"/> is not known yet.</param>
/// <param name="Completed">Completes with what the change made of the workspace once the host composed its session and the symbols were defined; it is cancelled with the server.</param>
internal sealed record class WorkspaceReloadStep(WorkspaceReloadResult Started, Task<WorkspaceReloadResult> Completed);

/// <summary>
/// The file system would not let the project file be written (<see cref="IWorkspaceReloadService.ChangeAsync"/>): what it threw is the inner exception. Told
/// apart from a failure to read the files the project lists once it is written, which is another refusal.
/// </summary>
internal sealed class ProjectFileNotWrittenException(Exception cause) : IOException(cause.Message, cause);

/// <summary>
/// What reloading the project file changed.
/// </summary>
/// <param name="Added">The files the project lists now that it did not.</param>
/// <param name="Removed">The files it no longer lists.</param>
/// <param name="IsHostComposed">Whether the environment host composed its runtime session again from the project file (<see cref="ProjectReload"/>).</param>
/// <param name="IsProgramRunning">Whether the host kept its session, a program running or waiting in it.</param>
/// <param name="Reread">The files of the project that were read again, changed outside the editor.</param>
internal sealed record class WorkspaceReloadResult(int Added, int Removed, bool IsHostComposed, bool IsProgramRunning, int Reread = 0)
{
    /// <summary>The project is what it was: nothing was loaded, taken out, or defined again.</summary>
    public static WorkspaceReloadResult Unchanged { get; } = new(0, 0, false, false) { IsUnchanged = true };

    /// <summary>Whether the project is what it was, and nothing was done.</summary>
    public bool IsUnchanged { get; private init; }
}

internal sealed class WorkspaceReloadService(
    IServerStateProvider serverStateProvider,
    IProjectFileService projectFiles,
    IWorkspaceDocumentService documents,
    IWorkspaceService workspace,
    IDocumentStateProvider documentStates,
    IParsingClientService parsing,
    ISymbolSyncService symbols,
    IPlatformOrchestrationService orchestration,
    System.IO.Abstractions.IPath ioPath,
    IWorkspaceRefresh refresh,
    ILogger<WorkspaceReloadService> logger,
    IOptions<SdkAppOptions> options,
    RDCore.LanguageServer.Debugging.IEditStatusMonitor? editStatus = null,
    ProjectFileDiagnostics? projectFileDiagnostics = null) : IWorkspaceReloadService
{
    // one reload at a time: a client that writes the project file twice in a row is told about it twice, and the second reload reads what the second write
    // left.
    private readonly SemaphoreSlim _reloading = new(1, 1);

    // The environment host and the symbols follow the documents, in the order the changes were made, and not under the lock of the changes: the host may be down or
    // starting, and a change that is waiting for it is no reason for the next to wait before it has the documents it lists. What is left to do of the changes that wait
    // is done once for all of them: each ends in a full definition of the workspace, which the one after it would only do again.
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _queue = new();
    private readonly List<Pending> _waiting = [];
    private bool _draining;
    private Task _drained = Task.CompletedTask;

    // The modules the environment host was last asked to compose its session of, null until the workspace is loaded. The texts are read and what is asked is
    // recorded in one step, under the lock: a document that changes meanwhile finds the name it had recorded, or has the one it has now read.
    private readonly object _asking = new();
    private HostModules? _hostModules;

    // a file the project lists, as its text was: whether the client had it open, and the modules it declares (null for a file there is no document of).
    private sealed record class FileModules(RDCoreModule File, bool IsOpen, IReadOnlyList<DeclaredModule>? Modules);

    // Asked: what the host was last asked with; Composed: what the session it has was composed of; IsKept: it kept its session, which was composed of others.
    private sealed record class HostModules(
        IReadOnlyDictionary<TextDocumentIdentifier, FileModules> Asked, IReadOnlyDictionary<TextDocumentIdentifier, FileModules> Composed, bool IsKept);

    /// <inheritdoc/>
    public async Task WhenIdleAsync(CancellationToken token)
    {
        while (true)
        {
            // a change whose documents are being read has its work queued once they are: the lock of the changes is taken once it is let go.
            await _reloading.WaitAsync(token);
            _reloading.Release();

            Task drained;
            lock (_queue)
            {
                if (!_draining)
                {
                    return;
                }

                drained = _drained;
            }

            // a change made while the batch was done is done after it: the wait goes on until none is left.
            await drained.WaitAsync(token);
        }
    }

    /// <inheritdoc/>
    public void Stop()
    {
        // under the lock of the queue, with the last check of a batch and the completing of its changes: a change is done before the server stopped, or not at all.
        lock (_queue)
        {
            _lifetime.Cancel();
        }
    }

    public async Task<WorkspaceReloadResult?> ReloadAsync(CancellationToken token)
        => await BeginReloadAsync(token) is { } step ? await step.Completed.WaitAsync(token) : null;

    public async Task<WorkspaceReloadStep?> BeginReloadAsync(CancellationToken token)
    {
        if (!IsRunningAWorkspace())
        {
            if (serverStateProvider.State is RunningServerState && workspace.IsAwaitingProject)
            {
                return await BeginLoadAwaitedAsync(token);
            }

            logger.LogInformation("The project file changed before a workspace was loaded; it is read when the workspace is.");
            return null;
        }

        await _reloading.WaitAsync(token);
        try
        {
            var project = projectFiles.Project;

            // a project file that is not valid leaves the workspace as it was: the loader throws, and nothing was changed yet.
            var wasUnreadable = projectFiles.Unreadable is not null;
            try
            {
                await projectFiles.LoadAsync(project.Uri);
            }
            catch (InvalidDataException) when (projectFileDiagnostics is not null)
            {
                // said of the file, as the client is told the reload failed.
                await projectFileDiagnostics.PublishAsync(token);
                throw;
            }

            if (IsTheSame(project, projectFiles.Project))
            {
                logger.LogTrace("The project file lists what the workspace is; nothing is done.");
                if (wasUnreadable && projectFileDiagnostics is not null)
                {
                    await projectFileDiagnostics.PublishAsync(token);
                }

                return new WorkspaceReloadStep(WorkspaceReloadResult.Unchanged, Task.FromResult(WorkspaceReloadResult.Unchanged));
            }

            // queued before the next change takes the lock: what is left to do is done in the order the changes were made.
            return Queued(await ApplyDocumentsAsync(project, token));
        }
        finally
        {
            _reloading.Release();
        }
    }


    public async Task<WorkspaceReloadResult?> ChangeAsync(Func<ProjectFile, ProjectFile> change, CancellationToken token)
        => await BeginChangeAsync(change, token) is { } step ? await step.Completed.WaitAsync(token) : null;

    // The workspace the client gave when it initialized, which was not loaded because its project file could not be read, once that file is read: loaded as it
    // was due, and brought up as it is after initialize - every document parsed, the host composed, the symbols defined, the client refreshed.
    private async Task<WorkspaceReloadStep?> BeginLoadAwaitedAsync(CancellationToken token)
    {
        await _reloading.WaitAsync(token);
        try
        {
            if (!workspace.IsAwaitingProject)
            {
                // the load was done while this waited for the lock.
                return null;
            }

            try
            {
                await workspace.LoadAwaitedAsync(token);
            }
            catch (InvalidDataException) when (projectFileDiagnostics is not null)
            {
                await projectFileDiagnostics.PublishAsync(token);
                throw;
            }

            var loaded = documents.GetAllDocuments().Select(document => document.Id).ToList();
            var started = new WorkspaceReloadResult(loaded.Count, 0, false, false);
            return Queued(new Applied(started, new FinishWork(loaded, [], [], ComposeHost: true, (composed, programRunning) =>
            {
                logger.LogInformation("🔄 The project file was read: the workspace is loaded, {added} file(s); the environment host {host}.",
                    loaded.Count, composed ? "composed its session" : programRunning ? "kept its session, a program runs" : "was not asked to compose");
                return new WorkspaceReloadResult(loaded.Count, 0, composed, programRunning);
            })));
        }
        finally
        {
            _reloading.Release();
        }
    }

    public async Task<WorkspaceReloadStep?> BeginChangeAsync(Func<ProjectFile, ProjectFile> change, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!IsRunningAWorkspace())
        {
            logger.LogInformation("The workspace changed before it was loaded; what the project lists is read when it is.");
            return null;
        }

        await _reloading.WaitAsync(token);
        try
        {
            var project = projectFiles.Project;
            var changed = change(project);
            if (IsTheSame(project, changed))
            {
                return new WorkspaceReloadStep(WorkspaceReloadResult.Unchanged, Task.FromResult(WorkspaceReloadResult.Unchanged));
            }

            // the environment host reads the project file to compose its session, so it is written first. A project file that cannot be written leaves the
            // project what it was - what is on disk, and what the workspace is - rather than one that is neither.
            projectFiles.Update(changed);
            try
            {
                await projectFiles.SaveAsync();
            }
            catch (Exception exception)
            {
                projectFiles.Update(project);
                if (exception is UnauthorizedAccessException or IOException)
                {
                    throw new ProjectFileNotWrittenException(exception);
                }

                throw;
            }

            return Queued(await ApplyDocumentsAsync(project, token));
        }
        finally
        {
            _reloading.Release();
        }
    }

    public async Task<WorkspaceReloadResult?> ReloadFilesAsync(IReadOnlyList<Uri> files, CancellationToken token)
        => await BeginReloadFilesAsync(files, token) is { } step ? await step.Completed.WaitAsync(token) : null;

    // running, whatever the trace a client asked for: a server that is traced nothing is RunningTraceless, and still running.
    public async Task<WorkspaceReloadStep?> BeginReloadFilesAsync(IReadOnlyList<Uri> files, CancellationToken token)
    {
        if (!IsRunningAWorkspace())
        {
            logger.LogInformation("Files changed before a workspace was loaded; they are read when the workspace is.");
            return null;
        }

        await _reloading.WaitAsync(token);
        try
        {
            return Queued(await ReloadListedFilesAsync(files, token));
        }
        finally
        {
            _reloading.Release();
        }
    }

    public async Task<WorkspaceReloadStep?> BeginChangeFoldersAsync(Func<CancellationToken, Task<WorkspaceFoldersChange>> change, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!IsRunningAWorkspace())
        {
            logger.LogInformation("The workspace folders changed before a workspace was loaded; they are read when it is.");
            return null;
        }

        await _reloading.WaitAsync(token);
        try
        {
            var changed = await change(token);
            if (changed.IsUnchanged)
            {
                return new WorkspaceReloadStep(WorkspaceReloadResult.Unchanged, Task.FromResult(WorkspaceReloadResult.Unchanged));
            }

            // the names the modules of each document the primary project no longer has were defined under, which are read from what was parsed of it.
            var removedModules = changed.LeftThePrimaryProject.SelectMany(module => ModuleNamesOf(module.Id, module.Name)).ToList();

            var started = new WorkspaceReloadResult(changed.Added, changed.Removed, false, false);
            return Queued(new Applied(started, new FinishWork(changed.Loaded, [], removedModules, ComposeHost: false, (_, _) =>
            {
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation("🔄 The workspace folders changed: {added} file(s) of its projects added, {removed} removed.", changed.Added, changed.Removed);
                }

                return started;
            })));
        }
        finally
        {
            _reloading.Release();
        }
    }

    /// <inheritdoc/>
    public void WorkspaceLoaded()
    {
        if (projectFiles.Project?.ProjectInfo is null)
        {
            return;
        }

        var listed = Opened(projectFiles.Project).Modules;
        lock (_asking)
        {
            var loaded = ModulesNow(listed);
            _hostModules = new HostModules(loaded, loaded, IsKept: false);
        }
    }

    /// <inheritdoc/>
    public async Task<bool> FollowNamesAsync(Uri document, CancellationToken token)
    {
        if (!IsRunningAWorkspace() || !IsNamedOtherwise(new TextDocumentIdentifier(document)))
        {
            return false;
        }

        // the bring-up defines the workspace in the session the host has: it is not composed again in the middle of it.
        await symbols.WorkspaceDefinedAsync(token);

        // the batch decides whether the host composes its session: a name changed back before it is done is the name the host has.
        var defined = false;
        WorkspaceReloadStep step;
        await _reloading.WaitAsync(token);
        try
        {
            step = Queued(new Applied(WorkspaceReloadResult.Unchanged, new FinishWork([], [], [], ComposeHost: false, (_, _) => WorkspaceReloadResult.Unchanged)
            {
                Defined = all => defined = all,
            }));
        }
        finally
        {
            _reloading.Release();
        }

        await step.Completed.WaitAsync(token);
        return defined;
    }

    // asked at each pause in typing: only the file that was edited is read. One the host was not asked with yet is of a change that is still to be done, which
    // reads its text then.
    private bool IsNamedOtherwise(TextDocumentIdentifier id)
    {
        lock (_asking)
        {
            return _hostModules is { } host && host.Asked.TryGetValue(id, out var asked) && (IsAskedAgain(host) || IsOther(asked, ModulesOf(id, asked.File)));
        }
    }

    // a program that waits keeps the session it runs in, however often the host is asked: it is asked again once none does.
    private bool IsAskedAgain(HostModules host) => host.IsKept && editStatus?.Current.Suspended != true;

    // a file with no document says nothing of its modules, and neither does a name that is not typed yet. A name in another case is another name, which the
    // session has it spelled as.
    private static bool IsOther(FileModules? before, FileModules now)
        => now.Modules is { } modules && modules.All(module => module.Name.Length > 0)
            && before?.Modules?.Select(module => module.Name).SequenceEqual(modules.Select(module => module.Name), StringComparer.Ordinal) != true;

    private static bool AreOther(IReadOnlyDictionary<TextDocumentIdentifier, FileModules> before, IReadOnlyDictionary<TextDocumentIdentifier, FileModules> now)
        => now.Any(file => IsOther(before.GetValueOrDefault(file.Key), file.Value));

    // the modules of each file the project lists, read from its text as the host reads them (ModuleKinds.ModulesOf).
    private Dictionary<TextDocumentIdentifier, FileModules> ModulesNow(IEnumerable<RDCoreModule> listed)
    {
        var root = projectFiles.Project.Uri;
        var now = new Dictionary<TextDocumentIdentifier, FileModules>();
        foreach (var file in listed)
        {
            var id = IdOf(root, file.RelativeUri);
            now[id] = ModulesOf(id, file);
        }

        return now;
    }

    private FileModules ModulesOf(TextDocumentIdentifier id, RDCoreModule file)
        => new(file, documents.IsOpen(id),
            documents.TryGetDocument(id.Uri.ToUri(), out var document) ? ModuleKinds.ModulesOf(file, document.Text, options.Value.Workspace) : null);

    // What is left to do is queued by whoever made the change, before the lock of the changes is released: the order of the queue is the order of the changes.
    private WorkspaceReloadStep Queued(Applied applied)
    {
        if (applied.Work is null)
        {
            return new WorkspaceReloadStep(applied.Started, Task.FromResult(applied.Started));
        }

        var pending = new Pending(applied.Work);

        // whoever stops waiting for it, a fault of the work is observed all the same.
        _ = pending.Done.Task.ContinueWith(done => done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        lock (_queue)
        {
            if (_lifetime.IsCancellationRequested)
            {
                pending.Done.TrySetCanceled(_lifetime.Token);
            }
            else
            {
                _waiting.Add(pending);
                if (!_draining)
                {
                    _draining = true;
                    _drained = Task.Run(DrainAsync);
                }
            }
        }

        return new WorkspaceReloadStep(applied.Started, pending.Done.Task);
    }

    // One batch at a time: what came while the last was waiting for the host is done with it, and what came while it was working is the next.
    private async Task DrainAsync()
    {
        while (true)
        {
            List<Pending> batch;
            lock (_queue)
            {
                if (_waiting.Count == 0)
                {
                    _draining = false;
                    return;
                }

                batch = [.. _waiting];
                _waiting.Clear();
            }

            try
            {
                await FinishAsync(batch, _lifetime.Token);
            }
            catch (Exception) when (_lifetime.IsCancellationRequested)
            {
                // only the server stopping cancels what the changes left to do; and once it is stopping, what fails because the components are going away
                // - a host shut down as it is waited for - is not a failure but the same end.
                foreach (var pending in batch)
                {
                    pending.Done.TrySetCanceled(_lifetime.Token);
                }
            }
            catch (Exception exception)
            {
                // a request that was cancelled for another reason - the connection to the host was lost - is a failure like any other.
                logger.LogError(exception, "❌ The environment host and the symbols could not be made what the project lists.");

                // the documents of the batch were made all the same: what the client shows of the others is of a workspace that is not what it was.
                lock (_queue)
                {
                    if (!_lifetime.IsCancellationRequested)
                    {
                        refresh.Changed();
                    }

                    foreach (var pending in batch)
                    {
                        pending.Done.TrySetException(exception);
                    }
                }
            }
        }
    }

    // The batch is done when the server is not stopping: once it is, nothing is reported, whatever was left to do.
    private async Task FinishAsync(List<Pending> batch, CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        if (batch.Any(pending => pending.Work.ComposeHost) && orchestration.RuntimeEnvironment is { } host)
        {
            await host.WaitForReadyAsync(stopping);
        }

        // what was made while the host was not ready is done with this batch.
        lock (_queue)
        {
            batch.AddRange(_waiting);
            _waiting.Clear();
        }

        stopping.ThrowIfCancellationRequested();
        var work = batch.Select(pending => pending.Work).ToList();

        // a module that cannot be parsed is left out and is the failure of the change that gained it: the others are made all the same, and the workspace is defined.
        var failed = new Dictionary<TextDocumentIdentifier, Exception>();
        foreach (var id in work.SelectMany(each => each.ToParse).Distinct())
        {
            stopping.ThrowIfCancellationRequested();
            if (!documents.TryGetDocument(id.Uri.ToUri(), out _))
            {
                continue;
            }

            if (await ParseFailureAsync(id, stopping) is { } exception)
            {
                failed[id] = exception;
            }
        }

        // the host makes the modules of its session as it composes it, by the names the files have then: it composes it again when they name others.
        var compose = work.Any(each => each.ComposeHost);
        var listed = Opened(projectFiles.Project).Modules;
        HostModules? before, asked = null;
        lock (_asking)
        {
            before = _hostModules;
            var now = ModulesNow(listed);
            if (!compose && before is not null && (IsAskedAgain(before) || AreOther(before.Asked, now)))
            {
                compose = true;
                logger.LogInformation("🔄 The files of the project name other modules than the environment host has: it is asked to compose its session again.");
            }

            if (compose)
            {
                _hostModules = asked = new HostModules(now, before?.Composed ?? now, IsKept: false);
            }
        }

        // the workspace is defined from the parse of each document: that of one the client has open is of the text its names were read from, or of a later one.
        foreach (var id in asked?.Asked.Where(file => file.Value.IsOpen).Select(file => file.Key) ?? [])
        {
            stopping.ThrowIfCancellationRequested();
            _ = await ParseFailureAsync(id, stopping);
        }

        // the language the last of the changes made the workspace's, which a change after it that kept its language keeps.
        var language = work.Select(each => each.Language).LastOrDefault(id => id is not null);
        var (composed, programRunning) = asked is null ? (false, false) : await ComposeHostAsync(language, before, asked, stopping);
        if (composed)
        {
            symbols.SessionComposedAnew();
        }

        // a host asked again only for the names, with those it was asked with, and which still keeps the session its program runs in: the workspace is what it was
        // when it was last defined, and is not defined again at each pause in typing until the program is over.
        if (programRunning
            && work.All(each => each.Defined is not null)
            && before is not null && asked is not null && !AreOther(before.Asked, asked.Asked))
        {
            lock (_queue)
            {
                stopping.ThrowIfCancellationRequested();
                batch.ForEach(pending => pending.Done.TrySetResult(pending.Work.Result(composed, programRunning)));
            }

            return;
        }

        foreach (var module in work.SelectMany(each => each.ToDiscard).Distinct())
        {
            await symbols.DiscardModuleAsync(module, stopping);
        }

        // a session composed again holds nothing of what was defined in it; one that was kept still holds what the removed modules declared.
        if (!composed)
        {
            foreach (var module in work.SelectMany(each => each.RemovedModules).Distinct())
            {
                await symbols.DiscardModuleAsync(module, stopping);
            }
        }

        // what branches are dead is the project's constants' answer, which the reload may have changed: asked again, before any module is defined again.
        await parsing.RechooseAsync(stopping);

        // every module is defined again, in the three phases: a class the project gained is a type another module's declarations name.
        var defined = await symbols.SyncWorkspaceAsync(stopping, progress: null, replace: true);
        foreach (var each in work)
        {
            each.Defined?.Invoke(defined);
        }

        // the projects may reference one another differently now (RDC31001).
        if (projectFileDiagnostics is not null)
        {
            await projectFileDiagnostics.PublishAsync(stopping);
        }

        // a program that waits may not have what the batch changed: it is said, before the batch is done.
        if (editStatus is not null)
        {
            await editStatus.CheckAsync(stopping, afterLoad: true);
        }

        // the definition of the symbols ends quietly when the server stops: it is not a definition that was made. The last check and the completing are one step with
        // Stop, so that nothing is reported after the server stopped.
        lock (_queue)
        {
            stopping.ThrowIfCancellationRequested();

            // the client is told of a workspace that is not what it was once it is: the host and the symbols are what the documents are, once for all the changes of the
            // batch, and before any of them is done.
            refresh.Changed();
            foreach (var pending in batch)
            {
                var failure = pending.Work.ToParse.Select(id => failed.GetValueOrDefault(id)).FirstOrDefault(exception => exception is not null);
                if (failure is not null)
                {
                    pending.Done.TrySetException(failure);
                }
                else
                {
                    pending.Done.TrySetResult(pending.Work.Result(composed, programRunning));
                }
            }
        }
    }

    // what the parse of a document failed with, which is logged; null when it is parsed.
    private async Task<Exception?> ParseFailureAsync(TextDocumentIdentifier id, CancellationToken stopping)
    {
        try
        {
            await parsing.ParseDocumentAsync(id.Uri.ToUri(), stopping);
            return null;
        }
        catch (Exception exception) when (!stopping.IsCancellationRequested)
        {
            logger.LogWarning(exception, "⚠️ '{uri}' could not be parsed; it is left out, and the workspace is defined without it.", id.Uri);
            return exception;
        }
    }

    private async Task<Applied> ReloadListedFilesAsync(IReadOnlyList<Uri> files, CancellationToken token)
    {
        var root = projectFiles.Project.Uri;
        var listed = FilesOf(projectFiles.Project)
            .ToDictionary(file => file.Key.Replace('\\', '/'), file => file.Value, StringComparer.OrdinalIgnoreCase);

        var reread = 0;
        var toParse = new List<TextDocumentIdentifier>();
        var toDiscard = new List<string>();
        var relativePaths = files.Where(file => file.IsFile)
            .Select(file => ModuleOf(ioPath.GetRelativePath(root, file.LocalPath).Replace('\\', '/'), listed.Keys))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var relativePath in relativePaths)
        {
            token.ThrowIfCancellationRequested();
            if (!listed.TryGetValue(relativePath, out var isModule))
            {
                continue;
            }

            var id = IdOf(root, relativePath);
            if (documentStates.IsTracked(id) && documentStates.GetCurrentState(id) is OpenedDocumentState)
            {
                // the text is the client's; the companion file is not.
                if (documents.ReloadCompanion(id))
                {
                    reread++;
                    parsing.Invalidate(id.Uri.ToUri());
                    if (isModule)
                    {
                        toParse.Add(id);
                    }
                }

                continue;
            }

            var before = documents.TryGetDocument(id.Uri.ToUri(), out var document) ? document : null;
            var moduleNames = before is not null ? ModuleNamesOf(id, before.Name) : null;

            // a document is loaded from an Unloaded state only: whatever it was - loaded, missing, unreadable - it is read anew, unless the client opened it meanwhile.
            var wasLoaded = documentStates.IsTracked(id) && documentStates.GetCurrentState(id) is LoadedDocumentState;
            if (!documents.Reset(id))
            {
                continue;
            }

            var loaded = await documents.TryLoadAsync(id);
            if (documentStates.IsTracked(id) && documentStates.GetCurrentState(id) is OpenedDocumentState)
            {
                continue;
            }

            var after = documents.TryGetDocument(id.Uri.ToUri(), out document) ? document : null;
            if (loaded == wasLoaded && string.Equals(before?.Text, after?.Text, StringComparison.Ordinal))
            {
                if ((before?.Companion ?? default).Span.SequenceEqual((after?.Companion ?? default).Span))
                {
                    continue;
                }

                // the same text is the same version: the parse kept, with the controls of the old companion, would be taken for this one's.
                parsing.Invalidate(id.Uri.ToUri());
            }

            reread++;
            if (!loaded)
            {
                // the module's file is gone: what the host holds of its modules goes with it.
                if (isModule && moduleNames is not null)
                {
                    toDiscard.AddRange(moduleNames);
                }

                continue;
            }

            if (isModule)
            {
                toParse.Add(id);
            }
        }

        if (reread == 0)
        {
            logger.LogTrace("The files that changed are what was loaded; nothing is done.");
            return new Applied(WorkspaceReloadResult.Unchanged, null);
        }

        var started = new WorkspaceReloadResult(0, 0, false, false, reread);
        return new Applied(started, new FinishWork(toParse, toDiscard, [], ComposeHost: false, (_, _) =>
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("🔄 {reread} file(s) of the project changed outside the editor, and were read again.", reread);
            }

            return started;
        }));
    }

    // the path a change of this one is read under: a designer's companion file is read as the listed module of the same name, spelled as the project lists it
    // (null when it lists none); any other file as itself.
    private static string? ModuleOf(string relativePath, IEnumerable<string> listed)
    {
        if (!FormDesigner.CompanionExtensions.Values.Contains(Path.GetExtension(relativePath), StringComparer.OrdinalIgnoreCase))
        {
            return relativePath;
        }

        return listed.FirstOrDefault(module => FormDesigner.CompanionExtensions.TryGetValue(Path.GetExtension(module), out var companion)
            && string.Equals(Path.ChangeExtension(module, companion), relativePath, StringComparison.OrdinalIgnoreCase));
    }

    // the names the host has a document's modules under, read off what was parsed of it: its own (fallbackName when its text names none), then its blocks'.
    private IReadOnlyList<string> ModuleNamesOf(TextDocumentIdentifier id, string fallbackName)
        => ParsedModules.NamesOf(parsing.TryGetCached(id.Uri.ToUri(), out var parse) ? parse : null, fallbackName);

    private bool IsRunningAWorkspace() => serverStateProvider.State is RunningServerState && projectFiles.Project?.ProjectInfo is not null;

    // what a project file would hold: the same text is the same project.
    private static bool IsTheSame(ProjectFile project, ProjectFile other)
        => string.Equals(JsonSerializer.Serialize(project), JsonSerializer.Serialize(other), StringComparison.Ordinal);

    // The documents are made what the project lists: the files it gained are read, those it lost are taken out. What is left to do is the host's and the symbols' - the
    // environment host composes its session, and every module is defined again.
    private async Task<Applied> ApplyDocumentsAsync(ProjectFile project, CancellationToken token)
    {
        var root = project.Uri;
        var before = FilesOf(project);
        var after = FilesOf(projectFiles.Project);

        // a project file that says another language makes the workspace that language's before what it gained is loaded, and the host's session too.
        var language = workspace.RetakeLanguage()?.Id;

        // what the projects now list as other files is no code, whatever it was before: the other files of every project, since they are set as one, and a
        // project that is not the one reloaded keeps its own.
        documents.SetOtherFiles(workspace.OtherFilesOfTheProjects());

        // a file the project's file now lists that leads to another machine is refused, as when the workspace is loaded.
        workspace.RefuseWhatLeavesTheMachine();

        // and what it says its document modules are: a module whose Super changed is the kind it says now, when every module is defined again.
        documents.SetDocumentModules(projectFiles.Project.Uri, Opened(projectFiles.Project).Modules.Where(module => module.Super is not null)
            .Select(module => KeyValuePair.Create(IdOf(projectFiles.Project.Uri, module.RelativeUri), module.Super!.Value)));

        var removed = before.Keys.Where(path => !after.ContainsKey(path)).ToList();
        var added = after.Keys.Where(path => !before.ContainsKey(path)).ToList();

        // the names the modules of each removed document were defined under, which are read from what was parsed of it, before it goes.
        var removedModules = new List<string>();
        foreach (var path in removed)
        {
            var id = IdOf(root, path);
            if (before[path] && documents.TryGetDocument(id.Uri.ToUri(), out var document))
            {
                removedModules.AddRange(ModuleNamesOf(id, document.Name));
            }

            // a document another project lists stays that project's, and one the client has open stays too.
            documents.Leave(id, root);
        }

        var toParse = new List<TextDocumentIdentifier>();
        foreach (var path in added)
        {
            token.ThrowIfCancellationRequested();
            var id = IdOf(root, path);
            documentStates.Track(id);

            // a document the client has open is the client's: what is on disk is not its text, and only its companion is read. It is parsed when the host is
            // told its names. It is a module of the project from here on, if it was one of none.
            var isOpen = documentStates.GetCurrentState(id) is OpenedDocumentState;
            var isLoaded = await documents.TryLoadAsync(id);
            if (isOpen)
            {
                _ = documents.ReloadCompanion(id);
                continue;
            }

            if (isLoaded && after[path])
            {
                toParse.Add(id);
            }
        }

        var started = new WorkspaceReloadResult(added.Count, removed.Count, false, false);
        return new Applied(started, new FinishWork(toParse, [], removedModules, ComposeHost: true, (composed, programRunning) =>
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("🔄 Project file reloaded: {added} file(s) added, {removed} removed; the environment host {host}.",
                    added.Count, removed.Count, composed ? "composed its session again" : programRunning ? "kept its session, a program runs" : "was not asked to compose");
            }

            return new WorkspaceReloadResult(added.Count, removed.Count, composed, programRunning);
        }) { Language = language });
    }

    // What is left to do once the documents are what the project lists: the documents to parse, the modules the host forgets, whether the host composes its session
    // again, and what the change made of the workspace once that is done. Language is the identifier of the language the project's file made the
    // workspace's, which the host composes its session in from then on; null when the workspace kept its language. Defined is told whether the definition of
    // the workspace ran to its end: only work that is for the names alone has it (FollowNamesAsync).
    private sealed record class FinishWork(
        IReadOnlyList<TextDocumentIdentifier> ToParse,
        IReadOnlyList<string> ToDiscard,
        IReadOnlyList<string> RemovedModules,
        bool ComposeHost,
        Func<bool, bool, WorkspaceReloadResult> Result)
    {
        public string? Language { get; init; }

        public Action<bool>? Defined { get; init; }
    }

    private sealed record class Applied(WorkspaceReloadResult Started, FinishWork? Work);

    private sealed class Pending(FinishWork work)
    {
        public FinishWork Work { get; } = work;

        public TaskCompletionSource<WorkspaceReloadResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // the environment host composes its session from the project file, and a class module's symbol is the project's: it composes it again, unless a program
    // runs in it. What it was asked with is recorded already: a host that could not be asked has what it was asked with before.
    private async Task<(bool Composed, bool ProgramRunning)> ComposeHostAsync(string? language, HostModules? before, HostModules asked, CancellationToken token)
    {
        try
        {
            var (composed, programRunning) = await AskHostAsync(language, asked.Asked.Values, token);
            lock (_asking)
            {
                _hostModules = programRunning
                    ? asked with { IsKept = asked.Composed.Count != asked.Asked.Count || AreOther(asked.Composed, asked.Asked) }
                    : asked with { Composed = asked.Asked };
            }

            return (composed, programRunning);
        }
        catch
        {
            lock (_asking)
            {
                _hostModules = before;
            }

            throw;
        }
    }

    private async Task<(bool Composed, bool ProgramRunning)> AskHostAsync(string? language, IEnumerable<FileModules> files, CancellationToken token)
    {
        var host = orchestration.RuntimeEnvironment;
        if (host is null)
        {
            return (false, false);
        }

        await host.WaitForReadyAsync(token);
        if (host.PlatformInfo?.Provides<ProjectReload>() != true)
        {
            logger.LogWarning("The environment host does not provide the ProjectReload capability; a class the project gained is not a type until it restarts.");
            return (false, false);
        }

        var result = await host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(
            new HostProjectReloadParams
            {
                WorkspaceRoot = SymbolUri.Root(documents.WorkspaceRoot),
                Language = language,
                KnownModules = ModulesOfOpenDocuments(files),
            }, token);
        return (result.Composed, result.IsProgramRunning);
    }

    // a file that is open has its text in the client's buffer, which the host cannot read: a class created in an editor is an empty file on disk until it is
    // saved.
    private static Dictionary<string, IReadOnlyList<DeclaredModule>>? ModulesOfOpenDocuments(IEnumerable<FileModules> files)
    {
        var known = new Dictionary<string, IReadOnlyList<DeclaredModule>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (file is { IsOpen: true, Modules: { } modules })
            {
                known[file.File.RelativeUri] = modules;
            }
        }

        return known.Count == 0 ? null : known;
    }

    // the project without the files that lead to another machine: no path of those is resolved, nor opened.
    private RDCoreProject Opened(ProjectFile project) => ProjectFilePaths.WithoutRefused(ioPath.FileSystem, project.Uri, project.ProjectInfo);

    // what the project lists, by the path relative to the workspace root it is listed under, and whether it is a module (a source file) or another file.
    private Dictionary<string, bool> FilesOf(ProjectFile project)
    {
        var info = Opened(project);
        var files = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in info.Modules)
        {
            files[module.RelativeUri] = true;
        }

        foreach (var file in info.OtherFiles)
        {
            files.TryAdd(file.RelativeUri, false);
        }

        return files;
    }

    // a path that climbs out of the project's folder (../Shared/Util.bas) is the file it names: the address the document has.
    private TextDocumentIdentifier IdOf(string root, string relativePath)
        => new(WorkspacePaths.Climbs(relativePath) ? ioPath.GetFullPath(ioPath.Combine(root, relativePath)) : ioPath.Combine(root, relativePath));
}
