using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;
using RDCore.SDK.Platform.Components;
using RDCore.Symbols;
using System.Diagnostics.CodeAnalysis;
using System.IO.Abstractions;

namespace RDCore.LanguageServer.Debugging;

/// <summary>
/// The workspace of a debug adapter, on a platform of its own: the same components a language server brings up, owned by a process that is not a language server.
/// Its programs are the workspace's (<see cref="WorkspacePrograms"/>), started as a language server starts them.
/// </summary>
internal sealed class PlatformDebugWorkspace(
    IServiceProvider services,
    IServerStateProvider serverState,
    IPlatformOrchestrationService orchestration,
    IWorkspaceService workspace,
    IParsingClientService parsing,
    ISymbolSyncService symbols,
    WorkspacePrograms programs,
    IOptions<SdkAppOptions> options,
    WorkspaceSettled settled,
    IFileSystem fileSystem,
    IProjectFileLoader projects,
    ILogger<PlatformDebugWorkspace> logger) : IDebugWorkspace
{
    private readonly TaskCompletionSource<string> _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();

    public Task<string> Lost => _lost.Task;

    public async Task OpenAsync(CancellationToken token)
    {
        orchestration.RegisterCorePlatformComponents();

        var root = options.Value.Workspace.WorkspaceUri;
        IReadOnlyList<string> folders;
        try
        {
            // the workspace may only be loaded while the server initializes.
            serverState.OnInitialize();

            // a debug adapter's client names no language: the project file's is taken, as a language server takes it, before the components are started with it.
            folders = await FoldersOfTheProgramAsync(root, token);
            await workspace.LoadAsync(root, folders, ask: null, token, CoreLanguageServerApp.ProjectLanguageTaker(options.Value.Workspace));
            // a debug adapter's client is not a language client, and asks for no trace of its messages.
            serverState.OnInitialized(InitializeTrace.Off);
        }
        catch (Exception exception)
        {
            // a workspace that could not be opened settles nothing: no child waits for it.
            settled.Cancel();
            if (exception is OperationCanceledException)
            {
                throw;
            }

            throw new InvalidOperationException(string.Format(DebuggerMessages.WorkspaceCouldNotBeLoaded, root, exception.Message), exception);
        }

        // the root and the language are settled: the components are initialized with them (RDCoreServerProxy).
        settled.Settle();

        var parsingServer = BringUpAsync(DebuggerMessages.ComponentParsingServer, orchestration.ParsingService);
        var environmentHost = BringUpAsync(DebuggerMessages.ComponentEnvironmentHost, orchestration.RuntimeEnvironment);
        await Task.WhenAll(parsingServer, environmentHost).WaitAsync(token);

        await parsing.ParseWorkspaceAsync(token);
        await symbols.SyncWorkspaceAsync(token);

        // the #If blocks of a referenced project are decided by its own constants (MS-VBAL §3.4), which the host has once the sync gave it that project: its
        // modules were parsed before, and read as written. They are chosen again, and defined again when that makes another branch live.
        if (folders.Count > 1 && await parsing.RechooseAsync(token))
        {
            await symbols.SyncWorkspaceAsync(token, progress: null, replace: true);
        }

        programs.Map();
    }

    // the folders the program is made of, as rdc run reads them: the project's, those of the projects it references at any depth, and each other folder of the
    // workspace that holds a file one of them lists. The workspace's other projects are no part of the program: each would be parsed and analyzed, and one that
    // can't be read would refuse the launch. The folders of files come last: a folder with no project file is told by what the projects before it list
    // (WorkspaceFolderRoles).
    private async Task<IReadOnlyList<string>> FoldersOfTheProgramAsync(string root, CancellationToken token)
    {
        if (!projects.TryLocate(root, out _))
        {
            return [root];
        }

        var project = (await projects.LoadAsync(root, token)).ProjectInfo;
        var referenced = ReferencedNode.AtAnyDepth(await ProjectReferenceTree.ReferencedTreeAsync(fileSystem, projects, root, project, token));
        List<string> folders = [root, .. referenced.Select(each => each.Root)];

        // a project imported from a .vbp has its files wherever they are, and needs no folder for them.
        var elsewhere = referenced.Select(each => (each.Root, each.Project)).Prepend((Root: root, Project: project))
            .Where(each => !each.Project.IsImported)
            .SelectMany(each => new WorkspaceProject(each.Root, new ProjectFile(each.Root, each.Project)).ListedFiles(fileSystem))
            .Where(file => !folders.Any(folder => WorkspaceFolders.Holds(folder, file)))
            .ToArray();
        if (elsewhere.Length > 0)
        {
            folders.AddRange((WorkspaceFolderList.Read(fileSystem, root)?.Folders ?? []).Select(folder => folder.Path)
                .Where(folder => elsewhere.Any(file => WorkspaceFolders.Holds(folder, file))));
        }

        return folders;
    }

    // the component is started and waited for; a component that is lost for good afterwards ends the debugging, since a program cannot be debugged without it.
    private async Task BringUpAsync(string label, IRDCoreClientApp component)
    {
        await component.RunAsync(services, []);
        await component.WaitForReadyAsync(_lifetime.Token);
        logger.LogInformation("✅ {label} is ready", label);

        _ = WatchAsync(label, component);
    }

    private async Task WatchAsync(string label, IRDCoreClientApp component)
    {
        try
        {
            await component.WaitForTerminalAsync().WaitAsync(_lifetime.Token);
            logger.LogCritical("❌ {label} is unrecoverable.", label);
            _ = _lost.TrySetResult(label);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public bool TryGetFile(string path, [MaybeNullWhen(false)] out RDCoreDocument file) => programs.TryGetFile(path, out file);

    public bool TryGetPath(string moduleName, out string path) => programs.TryGetPath(moduleName, out path);

    public Task<HostEntryPointsResult> EntryPointAsync(string? entryPoint, CancellationToken token) => programs.EntryPointAsync(entryPoint, token);

    public Task<string?> OpenProgramFileAsync(string path, CancellationToken token) => programs.OpenProgramFileAsync(path, token);

    public Task<ExecuteResult> StartAsync(string moduleName, string entryPoint, CancellationToken token) => programs.StartAsync(moduleName, entryPoint, token);

    public Task<ExecuteResult> RunStatementAsync(string text, CancellationToken token) => programs.RunStatementAsync(text, token);

    public Task<string?> ReloadChangedAsync(CancellationToken token) => programs.ReloadChangedAsync(token);

    public async Task CloseAsync()
    {
        settled.Cancel();
        await _lifetime.CancelAsync();
        var components = new[] { orchestration.ParsingService, orchestration.RuntimeEnvironment }.Where(component => component is not null);
        await Task.WhenAll(components.Select(component => component.ShutdownAsync()));
    }
}
