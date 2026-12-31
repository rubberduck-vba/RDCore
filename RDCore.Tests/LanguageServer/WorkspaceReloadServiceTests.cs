using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Server;
using RDCore.LanguageServer.Server.Handlers.Workspace;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.SDK;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;
using RDCore.SDK.Platform.Components;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A project file the client rewrote while the server runs (<c>workspace/didChangeWatchedFiles</c>): the files it lists now are loaded and parsed, the ones it no
/// longer lists are taken out, the environment host composes its session again, and the workspace is defined again in its three phases.
/// </summary>
[TestClass]
public sealed class WorkspaceReloadServiceTests
{
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    // an absolute path the URI ctor accepts on both Windows and the Linux CI runner.
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-reload-ws");

    private readonly MockFileSystem _files = new();
    private readonly IServerStateProvider _state = Substitute.For<IServerStateProvider>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly ISymbolSyncService _symbols = Substitute.For<ISymbolSyncService>();
    private readonly IRDCoreClientApp _host = Substitute.For<IRDCoreClientApp>();
    private readonly IWorkspaceRefresh _refresh = Substitute.For<IWorkspaceRefresh>();
    private readonly DocumentStateProvider _documentStates = new(NullLogger<DocumentStateProvider>.Instance);
    private readonly ProjectFileService _projectFiles;
    private readonly WorkspaceDocumentService _documents;
    private readonly WorkspaceService _workspace;
    private readonly WorkspaceReloadService _sut;

    public WorkspaceReloadServiceTests()
    {
        _state.State.Returns(ServerState.Running);
        _parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse((Uri)call[0], "Public Sub Foo()\r\nEnd Sub")));
        _host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        _host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(ProjectReload)] });
        HostAnswers(new HostProjectReloadResult { Composed = true });

        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(_host);

        _projectFiles = new ProjectFileService(NullLogger<ProjectFileService>.Instance, _files.Path, _files.File, TestProjectFileLoader.Of(_files),
            () => SupportedLanguages.RDVBA);
        _documents = new WorkspaceDocumentService(_documentStates, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);
        // the workspace of the one project the tests load: its folder is the primary one, as a language server started on it has it.
        var projects = new WorkspaceProjects(_projectFiles, _files);
        projects.Initialize(Root, [Root], [Root]);
        _workspace = new WorkspaceService(_state, NullLogger<WorkspaceService>.Instance, _files.Path, _files.File, _projectFiles, _documents,
            _documentStates, () => SupportedLanguages.RDVBA, projects, TestProjectFileLoader.Of(_files));
        _sut = new WorkspaceReloadService(_state, _projectFiles, _documents, _workspace, _documentStates, _parsing, _symbols, orchestration, _files.Path, _refresh,
            NullLogger<WorkspaceReloadService>.Instance, Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()));

        _files.AddFile(Path.Combine(Root, "A.bas"), new MockFileData("Attribute VB_Name = \"A\"\r\n"));
        _files.AddFile(Path.Combine(Root, "B.cls"), new MockFileData("Attribute VB_Name = \"B\"\r\n"));
    }

    private void HostAnswers(HostProjectReloadResult result)
        => _host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(result));

    private void WriteProject(params string[] modules) => WriteProject(modules, others: []);

    private void WriteProject(string[] modules, string[] others)
        => _files.AddFile(Path.Combine(Root, ProjectFile.FileName), new MockFileData(JsonSerializer.Serialize(new ProjectFile(Root, new RDCoreProject
        {
            Name = "Reloaded",
            Modules = [.. modules.Select(module => new RDCoreModule { RelativeUri = module })],
            OtherFiles = [.. others.Select(other => new RDCoreFile { RelativeUri = other })],
        }))));

    // the workspace as the server loads it when it initializes: the project file read, and each file it lists loaded.
    private async Task LoadAsync(params string[] modules)
    {
        WriteProject(modules);
        await _projectFiles.LoadAsync(Root);
        _documents.Initialize(Root);
        var ids = modules.Select(module => new TextDocumentIdentifier(Path.Combine(Root, module))).ToList();
        _documentStates.Initialize(ids);
        foreach (var id in ids)
        {
            await _documents.TryLoadAsync(id);
        }
    }

    private static Uri UriOf(string module) => new(Path.Combine(Root, module));

    [TestMethod]
    public async Task AModuleTheProjectGained_IsLoadedAndParsed_AndTheWholeWorkspaceIsDefinedAgain()
    {
        await LoadAsync("A.bas");
        WriteProject("A.bas", "B.cls");

        var result = await _sut.ReloadAsync(CancellationToken.None);

        Assert.AreEqual(new WorkspaceReloadResult(Added: 1, Removed: 0, IsHostComposed: true, IsProgramRunning: false), result);
        Assert.IsTrue(_documents.TryGetDocument(UriOf("B.cls"), out _));
        await _parsing.Received(1).ParseDocumentAsync(UriOf("B.cls"), Arg.Any<CancellationToken>());
        await _host.Received(1).SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>());
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
        _refresh.Received(1).Changed();
    }

    // a client opens a module while a reload defines the workspace: the parser hasn't answered for the client's text yet, and the module is one of the workspace
    // all the same: if it were left out, the others would have errors about its members.
    [TestMethod]
    public async Task AModuleOpened_WhileAReloadDefinesTheWorkspace_IsOneTheWorkspaceIsDefinedWith()
    {
        await LoadAsync("A.bas", "B.cls");
        var held = new TaskCompletionSource<PlatformJsonEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var isHeld = false;
        var parser = Substitute.For<IRDCoreClientApp>();
        parser.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(Arg.Any<ParseDocumentParams>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var request = call.Arg<ParseDocumentParams>();
            if (isHeld)
            {
                asked.TrySetResult();
                return held.Task;
            }

            return Task.FromResult(PlatformJsonEnvelope.Of(new ModuleParser().Parse(request.DocumentUri!, request.Fragment!)));
        });
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(_host);
        orchestration.ParsingService.Returns(parser);
        var parsing = new ParsingClientService(orchestration, _documents, NullLogger<ParsingClientService>.Instance);
        await parsing.ParseWorkspaceAsync(CancellationToken.None);
        var lifecycle = new DocumentLifecycleService(_documents, parsing, _symbols, Substitute.For<IDocumentDiagnosticsService>(),
            Substitute.For<IDiagnosticsPublisher>(), _refresh, NullLogger<DocumentLifecycleService>.Instance, TimeSpan.Zero);
        var reload = new WorkspaceReloadService(_state, _projectFiles, _documents, _workspace, _documentStates, parsing, _symbols, orchestration, _files.Path, _refresh,
            NullLogger<WorkspaceReloadService>.Instance, Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()));
        string[] defined = [];
        _symbols.SyncWorkspaceAsync(Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>(), Arg.Any<bool>()).Returns(async _ =>
        {
            isHeld = true;
            lifecycle.Opened(UriOf("A.bas"), "Attribute VB_Name = \"A\"\r\n", 1);
            await asked.Task;
            defined = [.. ProjectModules.Collect(_documents, parsing, Root, null, CancellationToken.None).Modules.Select(module => module.Name).Order()];
            return true;
        });

        _files.AddFile(Path.Combine(Root, "B.cls"), new MockFileData("Attribute VB_Name = \"B\"\r\nPublic Changed As Long\r\n"));
        await reload.ReloadFilesAsync([UriOf("B.cls")], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "A", "B" }, defined);
        held.SetCanceled();
        await lifecycle.WhenRefreshedAsync(UriOf("A.bas"));
    }

    // an editor may rename a file it has open and never say it closed it at its old path, as when a rename is done again: what it holds there has no file and is
    // no module, until an undo of the rename puts the file back, when its text is the client's again.
    [TestMethod]
    public async Task AFileRenamed_ThatIsNeverClosedAtItsOldPath_IsNoDocumentThere_UntilItIsBack()
    {
        await LoadAsync("A.bas");
        _documents.Open(UriOf("A.bas"), "Attribute VB_Name = \"A\"\r\n", 3);
        _files.File.Move(Path.Combine(Root, "A.bas"), Path.Combine(Root, "C.bas"));
        _documents.Open(UriOf("C.bas"), "Attribute VB_Name = \"A\"\r\n", 1);
        WriteProject("C.bas");

        await _sut.ReloadAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "C.bas" }, _documents.GetAllDocuments().Select(document => document.RelativePath).ToArray());
        Assert.IsFalse(_documents.TryGetDocument(UriOf("A.bas"), out _), "it has no findings to give");
        Assert.IsEmpty(_documents.GetOpenLoneDocuments());

        _files.File.Move(Path.Combine(Root, "C.bas"), Path.Combine(Root, "A.bas"));
        Assert.AreEqual(DocumentChangeOutcome.Applied, _documents.Change(UriOf("A.bas"), 4, [new TextDocumentContentChangeEvent { Text = "Attribute VB_Name = \"A\"\r\n'undone" }]));
        WriteProject("A.bas");
        await _sut.ReloadAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "A.bas" }, _documents.GetProjectDocuments(Root).Select(document => document.RelativePath).ToArray());
        Assert.IsTrue(_documents.TryGetDocument(UriOf("A.bas"), out var back));
        StringAssert.EndsWith(back.Text, "'undone");
        Assert.AreEqual(4, back.Version);
        Assert.IsFalse(_documents.TryGetDocument(UriOf("C.bas"), out _));
    }

    // a project imported from a Visual Basic 6 project once the workspace is open: its file says VB6, which the workspace is written in from then on, and
    // the host composes its session in it. A reload that keeps the language names none.
    [TestMethod]
    public async Task AProjectFileThatSaysAnotherLanguage_IsTheWorkspacesLanguage_AndTheHostsFromThisReloadOn()
    {
        var options = new RDCore.SDK.Server.Configuration.SdkWorkspaceOptions { WorkspaceUri = Root };
        var projectFiles = new ProjectFileService(NullLogger<ProjectFileService>.Instance, _files.Path, _files.File, TestProjectFileLoader.Of(_files), () => options.SupportedLanguage);
        var workspace = new WorkspaceService(_state, NullLogger<WorkspaceService>.Instance, _files.Path, _files.File, projectFiles, _documents,
            _documentStates, () => options.SupportedLanguage, new WorkspaceProjects(projectFiles, _files), TestProjectFileLoader.Of(_files));
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(_host);
        var sut = new WorkspaceReloadService(_state, projectFiles, _documents, workspace, _documentStates, _parsing, _symbols, orchestration, _files.Path, _refresh,
            NullLogger<WorkspaceReloadService>.Instance, Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()));
        WriteProject("A.bas");
        _state.State.Returns(ServerState.Initializing);
        await workspace.LoadAsync(Root, [Root], ask: null, CancellationToken.None, CoreLanguageServerApp.ProjectLanguageTaker(options));
        _state.State.Returns(ServerState.Running);

        _files.AddFile(Path.Combine(Root, ProjectFile.FileName), new MockFileData(JsonSerializer.Serialize(new ProjectFile(Root, new RDCoreProject
        {
            Name = "Reloaded",
            SourceProject = "Reloaded.vbp",
            Modules = [new RDCoreModule { RelativeUri = "A.bas" }, new RDCoreModule { RelativeUri = "B.cls" }],
        }))));
        await sut.ReloadAsync(CancellationToken.None);
        WriteProject("A.bas");
        await sut.ReloadAsync(CancellationToken.None);

        Assert.AreEqual(SupportedLanguages.VB6.Id, options.Language);
        Received.InOrder(() =>
        {
            _ = _host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Is<HostProjectReloadParams>(sent => sent.Language == SupportedLanguages.VB6.Id), Arg.Any<CancellationToken>());
            _ = _host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Is<HostProjectReloadParams>(sent => sent.Language == null), Arg.Any<CancellationToken>());
        });
    }

    // a resource file the project gained is a document of the workspace, and none of its code: it is never parsed.
    [TestMethod]
    public async Task AnOtherFileTheProjectGained_IsLoaded_AndNotParsed()
    {
        _files.AddFile(Path.Combine(Root, "res", "App.res"), new MockFileData([0x00, 0x00, 0x20, 0x00, 0xFF, 0xFF]));
        await LoadAsync("A.bas");
        WriteProject(["A.bas"], ["res/App.res"]);

        await _sut.ReloadAsync(CancellationToken.None);

        Assert.IsTrue(_documents.TryGetDocument(UriOf(Path.Combine("res", "App.res")), out _));
        CollectionAssert.AreEqual(new[] { "A.bas" }, _documents.GetAllDocuments().Select(document => document.RelativePath).ToArray());
        await _parsing.DidNotReceive().ParseDocumentAsync(UriOf(Path.Combine("res", "App.res")), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AnOtherFileTheProjectMadeAModule_IsCodeAgain()
    {
        await LoadAsync("A.bas");
        WriteProject(["A.bas"], ["B.cls"]);
        await _sut.ReloadAsync(CancellationToken.None);
        WriteProject("A.bas", "B.cls");

        await _sut.ReloadAsync(CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { "A.bas", "B.cls" }, _documents.GetAllDocuments().Select(document => document.RelativePath).ToArray());
    }

    [TestMethod]
    public async Task AModuleTheProjectLost_IsTakenOut_AndTheSessionComposedAgainHoldsNothingOfIt()
    {
        await LoadAsync("A.bas", "B.cls");
        WriteProject("A.bas");

        var result = await _sut.ReloadAsync(CancellationToken.None);

        Assert.AreEqual(new WorkspaceReloadResult(Added: 0, Removed: 1, IsHostComposed: true, IsProgramRunning: false), result);
        Assert.IsFalse(_documents.TryGetDocument(UriOf("B.cls"), out _));
        Assert.IsFalse(_documentStates.IsTracked(new TextDocumentIdentifier(UriOf("B.cls"))));
        await _symbols.DidNotReceiveWithAnyArgs().DiscardModuleAsync(default!, default);
        _symbols.Received(1).SessionComposedAnew();
    }

    [TestMethod]
    public async Task AModuleTheProjectLost_IsDiscarded_WhenTheHostKeepsItsSession_AProgramRunningInIt()
    {
        HostAnswers(new HostProjectReloadResult { IsProgramRunning = true });
        await LoadAsync("A.bas", "B.cls");
        WriteProject("A.bas");

        var result = await _sut.ReloadAsync(CancellationToken.None);

        Assert.AreEqual(new WorkspaceReloadResult(Added: 0, Removed: 1, IsHostComposed: false, IsProgramRunning: true), result);
        await _symbols.Received(1).DiscardModuleAsync("B", Arg.Any<CancellationToken>(), false);
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
        _symbols.DidNotReceive().SessionComposedAnew();
    }

    // a file of blocks is the text of several modules: losing it loses each of them, by the names its parse gave them. The workspace allows blocks in a
    // module file.
    [TestMethod]
    public async Task AFileOfBlocksTheProjectLost_HasEachOfItsModulesDiscarded_WhenTheHostKeepsItsSession()
    {
        HostAnswers(new HostProjectReloadResult { IsProgramRunning = true });
        await LoadAsync("A.bas", "B.cls");
        var parse = FileLevelStatementsOn.Parser().Parse(UriOf("B.cls"),
            "Attribute VB_Name = \"Backup\"\r\nClass Account\r\nEnd Class\r\nModule Helpers\r\nEnd Module\r\n");
        _parsing.TryGetCached(UriOf("B.cls"), out Arg.Any<ModuleParseResult>()).Returns(call => { call[1] = parse; return true; });
        WriteProject("A.bas");

        await _sut.ReloadAsync(CancellationToken.None);

        var discarded = _symbols.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(ISymbolSyncService.DiscardModuleAsync))
            .Select(call => (string)call.GetArguments()[0]!).ToArray();
        CollectionAssert.AreEqual(new[] { "Backup", "Account", "Helpers" }, discarded);
    }

    [TestMethod]
    public async Task AProjectFileThatIsNotValid_LeavesTheWorkspaceAsItWas()
    {
        await LoadAsync("A.bas");
        _files.AddFile(Path.Combine(Root, ProjectFile.FileName), new MockFileData("{ this is not a project"));

        var thrown = false;
        try
        {
            await _sut.ReloadAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            thrown = true;
        }

        Assert.IsTrue(thrown);
        Assert.IsTrue(_documents.TryGetDocument(UriOf("A.bas"), out _));
        Assert.AreEqual("A.bas", _projectFiles.Project.ProjectInfo.Modules.Single().RelativeUri);
        await _symbols.DidNotReceiveWithAnyArgs().SyncWorkspaceAsync(default, default, default);
    }

    [TestMethod]
    [DataRow(InitializeTrace.Off, DisplayName = "traced nothing (a client that asks for no trace)")]
    [DataRow(InitializeTrace.Messages, DisplayName = "traced messages")]
    [DataRow(InitializeTrace.Verbose, DisplayName = "traced verbosely")]
    public async Task AServerThatRuns_Reloads_WhateverTheTraceTheClientAskedFor(InitializeTrace trace)
    {
        _state.State.Returns(trace switch
        {
            InitializeTrace.Off => new RunningTracelessServerState(),
            InitializeTrace.Verbose => new RunningVerboseServerState(),
            _ => ServerState.Running,
        });
        await LoadAsync("A.bas");
        WriteProject("A.bas", "B.cls");

        var result = await _sut.ReloadAsync(CancellationToken.None);

        Assert.AreEqual(1, result?.Added);
    }

    [TestMethod]
    public async Task AProjectFileThatListsWhatTheWorkspaceIs_ChangesNothing()
    {
        await LoadAsync("A.bas");
        WriteProject("A.bas");

        var result = await _sut.ReloadAsync(CancellationToken.None);

        Assert.AreSame(WorkspaceReloadResult.Unchanged, result);
        await _host.DidNotReceiveWithAnyArgs().SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(default!, default);
        await _symbols.DidNotReceiveWithAnyArgs().SyncWorkspaceAsync(default, default, default);
        _refresh.DidNotReceive().Changed();
    }

    [TestMethod]
    public async Task AChange_IsWrittenToTheProjectFile_AndTheWorkspaceIsWhatItLists_AndReadingItBackChangesNothing()
    {
        await LoadAsync("A.bas");

        var result = await _sut.ChangeAsync(project => project.WithModule(new RDCoreModule { RelativeUri = "B.cls" }), CancellationToken.None);

        Assert.AreEqual(new WorkspaceReloadResult(Added: 1, Removed: 0, IsHostComposed: true, IsProgramRunning: false), result);
        var written = JsonSerializer.Deserialize<ProjectFile>(_files.File.ReadAllText(Path.Combine(Root, ProjectFile.FileName)))!;
        CollectionAssert.AreEqual(new[] { "A.bas", "B.cls" }, written.ProjectInfo.Modules.Select(module => module.RelativeUri).ToArray());
        Assert.IsTrue(_documents.TryGetDocument(UriOf("B.cls"), out _));

        // the client that watches the project file says it changed: it is the server's own write.
        Assert.AreSame(WorkspaceReloadResult.Unchanged, await _sut.ReloadAsync(CancellationToken.None));
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
        _refresh.Received(1).Changed();
    }

    // a project file that cannot be written leaves the project what it was - what is on disk, and what the workspace is - and says it was not written.
    [TestMethod]
    public async Task AChangeThatCannotBeWritten_LeavesTheProjectAsItWas()
    {
        await LoadAsync("A.bas");
        _files.File.SetAttributes(Path.Combine(Root, ProjectFile.FileName), FileAttributes.ReadOnly);

        var notWritten = await Assert.ThrowsAsync<ProjectFileNotWrittenException>(
            () => _sut.ChangeAsync(project => project.WithModule(new RDCoreModule { RelativeUri = "B.cls" }), CancellationToken.None));

        Assert.IsInstanceOfType<UnauthorizedAccessException>(notWritten.InnerException);

        CollectionAssert.AreEqual(new[] { "A.bas" }, _projectFiles.Project.ProjectInfo.Modules.Select(module => module.RelativeUri).ToArray());
        Assert.IsFalse(_documents.TryGetDocument(UriOf("B.cls"), out _));
    }

    [TestMethod]
    public async Task AChangeThatLeavesTheProjectAsItWas_WritesNothing()
    {
        await LoadAsync("A.bas");
        var before = _files.File.ReadAllText(Path.Combine(Root, ProjectFile.FileName));

        var result = await _sut.ChangeAsync(project => project, CancellationToken.None);

        Assert.AreSame(WorkspaceReloadResult.Unchanged, result);
        Assert.AreEqual(before, _files.File.ReadAllText(Path.Combine(Root, ProjectFile.FileName)));
        _refresh.DidNotReceive().Changed();
    }

    [TestMethod]
    public async Task AFolderWithNoProjectFile_IsLoadedAsTheProjectItHolds_AndWrittenOnItsFirstChange()
    {
        await _projectFiles.LoadAsync(Root);
        _documents.Initialize(Root);

        Assert.IsTrue(_projectFiles.Project.IsSynthesized);
        CollectionAssert.AreEqual(new[] { "A.bas", "B.cls" }, _projectFiles.Project.ProjectInfo.Modules.Select(module => module.RelativeUri).ToArray());
        Assert.IsFalse(_files.FileExists(Path.Combine(Root, ProjectFile.FileName)));

        await _sut.ChangeAsync(project => project.WithoutModule(project.ProjectInfo.Modules[1]), CancellationToken.None);

        Assert.IsFalse(_projectFiles.Project.IsSynthesized);
        var written = JsonSerializer.Deserialize<ProjectFile>(_files.File.ReadAllText(Path.Combine(Root, ProjectFile.FileName)))!;
        CollectionAssert.AreEqual(new[] { "A.bas" }, written.ProjectInfo.Modules.Select(module => module.RelativeUri).ToArray());
    }

    [TestMethod]
    public async Task BeforeTheServerRuns_NothingIsReloaded()
    {
        _state.State.Returns(ServerState.Initializing);
        await LoadAsync("A.bas");
        WriteProject("A.bas", "B.cls");

        Assert.IsNull(await _sut.ReloadAsync(CancellationToken.None));
        Assert.IsFalse(_documents.TryGetDocument(UriOf("B.cls"), out _));
    }

    // what a component logs, kept.
    private sealed class CapturingLogger : ILogger<WorkspaceReloadService>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception), exception));
            }
        }
    }

    private WorkspaceReloadService ServiceLogging(CapturingLogger log)
    {
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(_host);
        return new WorkspaceReloadService(_state, _projectFiles, _documents, _workspace, _documentStates, _parsing, _symbols, orchestration, _files.Path,
            _refresh, log,
            Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()));
    }

    // set when the environment host is first waited for: the work that waits for it has come as far as it can.
    private readonly TaskCompletionSource _hostWaitedFor = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // the environment host is ready when the test says so.
    private TaskCompletionSource HostGate()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            _hostWaitedFor.TrySetResult();
            return gate.Task.WaitAsync(call.Arg<CancellationToken>());
        });
        return gate;
    }

    private static Task<WorkspaceReloadStep?> Removing(WorkspaceReloadService sut, int index)
        => sut.BeginChangeAsync(project => project.WithoutModule(project.ProjectInfo.Modules[index]), CancellationToken.None);

    private static Task<WorkspaceReloadStep?> Adding(WorkspaceReloadService sut, string module, List<string> order)
        => sut.BeginChangeAsync(project =>
        {
            order.Add("+" + module);
            return project.WithModule(new RDCoreModule { RelativeUri = module });
        }, CancellationToken.None);

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task TwoChanges_WhileTheHostIsNotReady_AreBothMade_AndDoneTogether_WhenItIs()
    {
        await LoadAsync("A.bas");
        _files.AddFile(Path.Combine(Root, "C.bas"), new MockFileData("Attribute VB_Name = \"C\"\r\n"));
        _files.AddFile(Path.Combine(Root, "D.bas"), new MockFileData("Attribute VB_Name = \"D\"\r\n"));
        var gate = HostGate();
        var order = new List<string>();

        // the first change gains two modules, and the work for it is held at the host before the second change is made.
        var first = (await _sut.BeginChangeAsync(project => project.WithModule(new RDCoreModule { RelativeUri = "B.cls" }).WithModule(new RDCoreModule { RelativeUri = "D.bas" }), CancellationToken.None))!;
        await _hostWaitedFor.Task.WaitAsync(SafetyCap);
        var second = (await Adding(_sut, "C.bas", order))!;

        // the second change did not wait for the first one's host: both are in the workspace, and neither is done.
        Assert.IsTrue(_documents.TryGetDocument(UriOf("B.cls"), out _));
        Assert.IsTrue(_documents.TryGetDocument(UriOf("C.bas"), out _));
        Assert.IsFalse(first.Completed.IsCompleted);
        Assert.IsFalse(second.Completed.IsCompleted);

        gate.SetResult();
        Assert.AreEqual(new WorkspaceReloadResult(Added: 2, Removed: 0, IsHostComposed: true, IsProgramRunning: false), await first.Completed.WaitAsync(SafetyCap), "each change has its own result");
        Assert.AreEqual(new WorkspaceReloadResult(Added: 1, Removed: 0, IsHostComposed: true, IsProgramRunning: false), await second.Completed.WaitAsync(SafetyCap));

        // the host composes its session again, and the symbols are defined again, once for the changes that waited together.
        await _host.Received(1).SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>());
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task ChangesMadeAtTheSameTime_AreDoneInTheOrderTheyWereMade()
    {
        var names = Enumerable.Range(0, 24).Select(index => $"M{index}.bas").ToArray();
        await LoadAsync("A.bas");
        foreach (var name in names)
        {
            _files.AddFile(Path.Combine(Root, name), new MockFileData($"Attribute VB_Name = \"{Path.GetFileNameWithoutExtension(name)}\"\r\n"));
        }

        // every change is made on a thread of its own, and the file system here answers at once: the lock of the changes is passed from one to the next with nothing between.
        var made = new List<string>();
        var steps = await Task.WhenAll(names.Select(name => Task.Run(async () => await _sut.BeginChangeAsync(project =>
        {
            lock (made)
            {
                made.Add(name);
            }

            return project.WithModule(new RDCoreModule { RelativeUri = name });
        }, CancellationToken.None))));
        await Task.WhenAll(steps.Select(step => step!.Completed)).WaitAsync(SafetyCap);

        // each change's module is parsed once its work is done: the order of the parses is the order the work was done in.
        var parsed = _parsing.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IParsingClientService.ParseDocumentAsync))
            .Select(call => Path.GetFileName(((Uri)call.GetArguments()[0]!).LocalPath))
            .ToArray();
        CollectionAssert.AreEqual(made.ToArray(), parsed, "the changes are done in the order they were made");
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task ADocumentTheClientEdits_WhileAChangeWaitsForTheHost_KeepsItsText_WhenTheHostIsReady()
    {
        await LoadAsync("A.bas");
        var gate = HostGate();
        var step = (await Adding(_sut, "B.cls", []))!;
        _documents.Open(UriOf("B.cls"), "Attribute VB_Name = \"B\"\r\n'typed", 5);

        gate.SetResult();
        await step.Completed.WaitAsync(SafetyCap);

        Assert.IsTrue(_documents.TryGetDocument(UriOf("B.cls"), out var document));
        Assert.AreEqual("Attribute VB_Name = \"B\"\r\n'typed", document.Text, "what the client typed is the document, after the work that waited for the host was done");
        Assert.AreEqual(5, document.Version);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task WhenTheServerStops_WhatWaitsForTheHost_IsCancelled_AndNothingIsDefined()
    {
        await LoadAsync("A.bas");
        HostGate();
        var order = new List<string>();
        var first = (await Adding(_sut, "B.cls", order))!;
        var second = (await _sut.BeginChangeAsync(project => project.WithoutModule(project.ProjectInfo.Modules[0]), CancellationToken.None))!;

        _sut.Stop();

        await Assert.ThrowsAsync<OperationCanceledException>(() => first.Completed.WaitAsync(SafetyCap));
        await Assert.ThrowsAsync<OperationCanceledException>(() => second.Completed.WaitAsync(SafetyCap));
        await _symbols.DidNotReceiveWithAnyArgs().SyncWorkspaceAsync(default, default, default);
        _refresh.DidNotReceive().Changed();
    }

    // the server stops as the host is waited for, and the host, shut down with it, says so: the change is cancelled as the server stopping cancels it, and
    // nothing is logged as a failure.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task WhenTheServerStops_AHostShutDownAsItIsWaitedFor_CancelsTheChange_AndIsNotAFailure()
    {
        await LoadAsync("A.bas");
        var log = new CapturingLogger();
        var sut = ServiceLogging(log);
        _host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            sut.Stop();
            return Task.FromException(new ServerProtocolSdkException("The connection is shutting down."));
        });

        var step = (await Adding(sut, "B.cls", []))!;

        await Assert.ThrowsAsync<OperationCanceledException>(() => step.Completed.WaitAsync(SafetyCap));
        Assert.IsTrue(step.Completed.IsCanceled);
        lock (log.Entries)
        {
            CollectionAssert.AreEqual(Array.Empty<string>(), log.Entries.Where(entry => entry.Level >= LogLevel.Warning).Select(entry => entry.Message).ToArray());
        }

        await _symbols.DidNotReceiveWithAnyArgs().SyncWorkspaceAsync(default, default, default);
        _refresh.DidNotReceive().Changed();
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AChangeMadeAfterTheServerStopped_IsNotDefined_WhateverItHasToDo()
    {
        // no environment host at all: with nothing to wait for, the work that was left would otherwise be done.
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        var sut = new WorkspaceReloadService(_state, _projectFiles, _documents, _workspace, _documentStates, _parsing, _symbols, orchestration, _files.Path,
            _refresh, NullLogger<WorkspaceReloadService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()));
        await LoadAsync("A.bas");
        sut.Stop();

        var step = (await Adding(sut, "B.cls", []))!;

        Assert.IsTrue(_documents.TryGetDocument(UriOf("B.cls"), out _), "the documents are what the project lists");
        await Assert.ThrowsAsync<OperationCanceledException>(() => step.Completed.WaitAsync(SafetyCap));
        await _symbols.DidNotReceiveWithAnyArgs().SyncWorkspaceAsync(default, default, default);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task WhatIsMadeWhileABatchIsWorking_IsTheNextBatch()
    {
        await LoadAsync("A.bas");
        _files.AddFile(Path.Combine(Root, "C.bas"), new MockFileData("Attribute VB_Name = \"C\"\r\n"));
        var syncing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var syncs = 0;
        _symbols.SyncWorkspaceAsync(default, default, default).ReturnsForAnyArgs(_ =>
        {
            if (Interlocked.Increment(ref syncs) == 1)
            {
                syncing.SetResult();
                return release.Task.ContinueWith(_ => true, TaskScheduler.Default);
            }

            return Task.FromResult(true);
        });

        var first = (await Adding(_sut, "B.cls", []))!;
        await syncing.Task.WaitAsync(SafetyCap);
        var second = (await Adding(_sut, "C.bas", []))!;
        release.SetResult();

        await first.Completed.WaitAsync(SafetyCap);
        await second.Completed.WaitAsync(SafetyCap);
        await _host.Received(2).SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>());
        Assert.AreEqual(2, syncs, "the second change was not done with the batch that was already defining the workspace");
    }

    // what a program that waits is checked against is the workspace once no change is being made: a batch defining it, and one queued meanwhile, are waited for.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task Idle_IsOnceTheBatchBeingDone_AndTheOneMadeMeanwhile_AreDone()
    {
        await LoadAsync("A.bas");
        _files.AddFile(Path.Combine(Root, "C.bas"), new MockFileData("Attribute VB_Name = \"C\"\r\n"));
        var syncing = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        var release = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        var syncs = 0;
        _symbols.SyncWorkspaceAsync(default, default, default).ReturnsForAnyArgs(async _ =>
        {
            var call = Interlocked.Increment(ref syncs) - 1;
            syncing[call].TrySetResult();
            await release[call].Task;
            return true;
        });

        _ = (await Adding(_sut, "B.cls", []))!;
        await syncing[0].Task.WaitAsync(SafetyCap);
        var idle = _sut.WhenIdleAsync(CancellationToken.None);
        _ = (await Adding(_sut, "C.bas", []))!;
        release[0].SetResult();
        await syncing[1].Task.WaitAsync(SafetyCap);

        Assert.IsFalse(idle.IsCompleted, "the change made meanwhile is being done");
        release[1].SetResult();
        await idle.WaitAsync(SafetyCap);
    }

    [TestMethod]
    public async Task Idle_IsAtOnce_WhenNoChangeIsBeingMade()
    {
        await LoadAsync("A.bas");

        await _sut.WhenIdleAsync(CancellationToken.None).WaitAsync(SafetyCap);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AModuleTakenOutAndPutBackInOneBatch_IsInTheWorkspace_AndTheHostIsNotToldItIsGone_WhenItComposedAgain()
    {
        await LoadAsync("A.bas", "B.cls");
        var gate = HostGate();

        var removed = (await Removing(_sut, 1))!;
        await _hostWaitedFor.Task.WaitAsync(SafetyCap);
        var added = (await Adding(_sut, "B.cls", []))!;
        gate.SetResult();

        Assert.AreEqual(new WorkspaceReloadResult(Added: 0, Removed: 1, IsHostComposed: true, IsProgramRunning: false), await removed.Completed.WaitAsync(SafetyCap));
        Assert.AreEqual(new WorkspaceReloadResult(Added: 1, Removed: 0, IsHostComposed: true, IsProgramRunning: false), await added.Completed.WaitAsync(SafetyCap));
        Assert.IsTrue(_documents.TryGetDocument(UriOf("B.cls"), out _));
        await _symbols.DidNotReceiveWithAnyArgs().DiscardModuleAsync(default!, default);
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AModuleTakenOut_IsForgottenByAHostThatKeptItsSession_AndTheWorkspaceIsDefinedAfterwards()
    {
        await LoadAsync("A.bas", "B.cls");
        HostAnswers(new HostProjectReloadResult { Composed = false, IsProgramRunning = true });

        var removed = (await Removing(_sut, 1))!;
        await removed.Completed.WaitAsync(SafetyCap);

        await _symbols.Received(1).DiscardModuleAsync("B", Arg.Any<CancellationToken>());
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AModuleThatCannotBeParsed_IsTheFailureOfItsChangeOnly_AndTheWorkspaceIsDefinedAllTheSame()
    {
        await LoadAsync("A.bas");
        _files.AddFile(Path.Combine(Root, "C.bas"), new MockFileData("Attribute VB_Name = \"C\"\r\n"));
        var log = new CapturingLogger();
        var sut = ServiceLogging(log);
        _parsing.ParseDocumentAsync(Arg.Is<Uri>(uri => uri.LocalPath.EndsWith("B.cls", StringComparison.Ordinal)), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("the parse server is gone"));
        var gate = HostGate();

        var broken = (await Adding(sut, "B.cls", []))!;
        await _hostWaitedFor.Task.WaitAsync(SafetyCap);
        var fine = (await Adding(sut, "C.bas", []))!;
        gate.SetResult();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => broken.Completed.WaitAsync(SafetyCap));
        Assert.AreEqual("the parse server is gone", failure.Message);
        Assert.AreEqual(new WorkspaceReloadResult(Added: 1, Removed: 0, IsHostComposed: true, IsProgramRunning: false), await fine.Completed.WaitAsync(SafetyCap));
        await _host.Received(1).SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>());
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
        lock (log.Entries)
        {
            var line = log.Entries.Single(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("could not be parsed", StringComparison.Ordinal));
            StringAssert.Contains(line.Message, "B.cls");
            Assert.AreSame(failure, line.Exception);
        }
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task ARequestThatWasCancelled_ButNotByTheServerStopping_IsAFailure_AndIsLogged()
    {
        await LoadAsync("A.bas");
        var log = new CapturingLogger();
        var sut = ServiceLogging(log);
        _host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException("the connection to the host was lost"));

        var step = (await Adding(sut, "B.cls", []))!;
        var failed = await Assert.ThrowsAsync<OperationCanceledException>(() => step.Completed.WaitAsync(SafetyCap));

        Assert.AreEqual("the connection to the host was lost", failed.Message);
        Assert.IsTrue(step.Completed.IsFaulted, "it failed");
        Assert.IsFalse(step.Completed.IsCanceled, "it was not cancelled: only the server stopping does that");
        lock (log.Entries)
        {
            Assert.AreEqual(1, log.Entries.Count(entry => entry.Level == LogLevel.Error && ReferenceEquals(entry.Exception, failed)));
        }

        await _symbols.DidNotReceiveWithAnyArgs().SyncWorkspaceAsync(default, default, default);
        _refresh.Received(1).Changed();
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task ABatchWhoseHostWasLost_StillChangedTheWorkspace_SoTheClientIsToldOnce()
    {
        await LoadAsync("A.bas");
        _files.AddFile(Path.Combine(Root, "C.bas"), new MockFileData("Attribute VB_Name = \"C\"\r\n"));
        var gate = HostGate();
        _host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("the connection to the host was lost"));

        var first = (await Adding(_sut, "B.cls", []))!;
        await _hostWaitedFor.Task.WaitAsync(SafetyCap);
        var second = (await Adding(_sut, "C.bas", []))!;
        gate.SetResult();

        await Assert.ThrowsAsync<IOException>(() => first.Completed.WaitAsync(SafetyCap));
        await Assert.ThrowsAsync<IOException>(() => second.Completed.WaitAsync(SafetyCap));

        // the documents are made, and the generation moved on once for the batch: a pull is not answered unchanged.
        Assert.IsTrue(_documents.TryGetDocument(UriOf("B.cls"), out _));
        _refresh.Received(1).Changed();
    }

    [TestMethod]
    public async Task TheEndOfTheWork_IsLogged_WhenItFailedBeingCancelled_AndNotWhenTheServerStopped()
    {
        var server = Substitute.For<OmniSharp.Extensions.LanguageServer.Protocol.Server.ILanguageServerFacade>();
        var log = new CapturingLogger();

        var stopped = new TaskCompletionSource<WorkspaceReloadResult>();
        stopped.SetCanceled();
        await WorkspaceFileOperationFilters.ReportCompletedAsync(stopped.Task, server, log);

        var lost = new TaskCompletionSource<WorkspaceReloadResult>();
        lost.SetException(new OperationCanceledException("the connection to the host was lost"));
        await WorkspaceFileOperationFilters.ReportCompletedAsync(lost.Task, server, log);

        lock (log.Entries)
        {
            Assert.AreEqual(1, log.Entries.Count(entry => entry.Level == LogLevel.Error), "only the one that failed is logged");
        }
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task TheWatchedFileChanges_ReadTheFilesWithoutWaitingForTheHost_AndTellTheUserWhenTheWorkIsDone()
    {
        var reload = Substitute.For<IWorkspaceReloadService>();
        var done = new TaskCompletionSource<WorkspaceReloadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new WorkspaceReloadResult(0, 0, false, false, Reread: 1);
        reload.BeginReloadFilesAsync(Arg.Any<IReadOnlyList<Uri>>(), Arg.Any<CancellationToken>()).Returns(new WorkspaceReloadStep(started, done.Task));
        await LoadAsync("A.bas");
        var changes = new WatchedFileChanges(reload, _documents, NullLogger<WatchedFileChanges>.Instance);
        var server = Substitute.For<OmniSharp.Extensions.LanguageServer.Protocol.Server.ILanguageServerFacade>();
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Window.When(window => window.SendNotification(Arg.Any<MediatR.IRequest>())).Do(_ => told.TrySetResult());

        // the host is not ready: the call returns, and the user has not been told that a program kept its session.
        await changes.ChangedAsync([new FileEvent { Uri = DocumentUri.FromFileSystemPath(Path.Combine(Root, "A.bas")), Type = FileChangeType.Changed }], server);
        Assert.IsFalse(server.Window.ReceivedCalls().Any());

        done.SetResult(new WorkspaceReloadResult(0, 0, false, true, Reread: 1));
        // the cap only keeps a message that never comes from hanging the run: the wait ends when the user is told.
        await told.Task.WaitAsync(SafetyCap);
        Assert.IsTrue(server.Window.ReceivedCalls().Any(), "the user is told once the work is done");
    }

    [TestMethod]
    [DataRow(FileChangeType.Changed, true, DisplayName = "the project file, changed")]
    [DataRow(FileChangeType.Created, true, DisplayName = "the project file, created")]
    [DataRow(FileChangeType.Deleted, false, DisplayName = "the project file, deleted")]
    public async Task TheWatchedFileChanges_ReloadForTheWorkspacesOwnProjectFile_WrittenOnly(FileChangeType type, bool reloads)
    {
        var reload = Substitute.For<IWorkspaceReloadService>();
        await LoadAsync("A.bas");
        var changes = new WatchedFileChanges(reload, _documents, NullLogger<WatchedFileChanges>.Instance);

        await changes.ChangedAsync(
            [
                new FileEvent { Uri = DocumentUri.FromFileSystemPath(Path.Combine(Root, ProjectFile.FileName)), Type = type },
                new FileEvent { Uri = DocumentUri.FromFileSystemPath(Path.Combine(Root, "elsewhere", ProjectFile.FileName)), Type = FileChangeType.Changed },
            ], Substitute.For<OmniSharp.Extensions.LanguageServer.Protocol.Server.ILanguageServerFacade>());

        await reload.Received(reloads ? 1 : 0).BeginReloadAsync(Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task TheWatchedFileChanges_ReadTheOtherFilesAgain()
    {
        var reload = Substitute.For<IWorkspaceReloadService>();
        await LoadAsync("A.bas");
        var changes = new WatchedFileChanges(reload, _documents, NullLogger<WatchedFileChanges>.Instance);

        await changes.ChangedAsync([new FileEvent { Uri = DocumentUri.FromFileSystemPath(Path.Combine(Root, "A.bas")), Type = FileChangeType.Changed }],
            Substitute.For<OmniSharp.Extensions.LanguageServer.Protocol.Server.ILanguageServerFacade>());

        await reload.DidNotReceiveWithAnyArgs().BeginReloadAsync(default);
        await reload.Received(1).BeginReloadFilesAsync(Arg.Is<IReadOnlyList<Uri>>(files => files.Single() == UriOf("A.bas")), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AModuleChangedOutsideTheEditor_IsReadAgain_AndTheWorkspaceIsDefinedAgain()
    {
        await LoadAsync("A.bas", "B.cls");
        _files.AddFile(Path.Combine(Root, "A.bas"), new MockFileData("Attribute VB_Name = \"A\"\r\nPublic Sub Changed()\r\nEnd Sub\r\n"));

        Assert.IsTrue(_documents.TryGetDocument(UriOf("A.bas"), out var before));
        var result = await _sut.ReloadFilesAsync([UriOf("A.bas")], CancellationToken.None);

        Assert.AreEqual(1, result?.Reread);
        Assert.IsTrue(_documents.TryGetDocument(UriOf("A.bas"), out var document));
        StringAssert.Contains(document.Text, "Changed");
        // the next version: the parse of the text before is not taken for the parse of this one.
        Assert.IsGreaterThan(before.Version, document.Version);
        await _parsing.Received(1).ParseDocumentAsync(UriOf("A.bas"), Arg.Any<CancellationToken>());
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
        _refresh.Received(1).Changed();
    }

    // a form's module and the content of its companion file: the .xaml is bytes here, since no document is read by a test that does not parse.
    private async Task<TextDocumentIdentifier> LoadFormAsync(string module, string companion)
    {
        var header = module.EndsWith(".rdform", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : "VERSION 5.00\r\nBegin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Form1 \r\n   OleObjectBlob   =   \"Form1.frx\":0000\r\nEnd\r\n";
        _files.AddFile(Path.Combine(Root, module), new MockFileData(header + "Attribute VB_Name = \"Form1\"\r\n"));
        _files.AddFile(Path.Combine(Root, companion), new MockFileData("one control"u8.ToArray()));
        await LoadAsync(module);
        return new TextDocumentIdentifier(UriOf(module));
    }

    private byte[] CompanionOf(TextDocumentIdentifier id)
    {
        Assert.IsTrue(_documents.TryGetDocument(id.Uri.ToUri(), out var document));
        return document.Companion.ToArray();
    }

    [TestMethod]
    [DataRow("Form1.rdform", "Form1.xaml", false, DisplayName = "the .xaml of a closed .rdform")]
    [DataRow("Form1.rdform", "Form1.xaml", true, DisplayName = "the .xaml of an open .rdform")]
    [DataRow("Form1.frm", "Form1.frx", false, DisplayName = "the .frx of a closed .frm")]
    [DataRow("Form1.frm", "Form1.frx", true, DisplayName = "the .frx of an open .frm")]
    [DataRow("Form1.FRM", "Form1.frx", false, DisplayName = "a module spelled in upper case")]
    public async Task AChangedCompanionFile_IsReadAgain_AndTheModuleIsParsedAgain(string module, string companion, bool open)
    {
        var id = await LoadFormAsync(module, companion);
        if (open)
        {
            Assert.IsTrue(_documents.TryGetDocument(id.Uri.ToUri(), out var loaded));
            _documents.Open(id.Uri.ToUri(), loaded.Text + "' not saved\r\n", 5);
        }

        Assert.IsTrue(_documents.TryGetDocument(id.Uri.ToUri(), out var before));
        _files.AddFile(Path.Combine(Root, companion), new MockFileData("two controls"u8.ToArray()));

        var result = await _sut.ReloadFilesAsync([UriOf(companion)], CancellationToken.None);

        Assert.AreEqual(1, result?.Reread);
        CollectionAssert.AreEqual("two controls"u8.ToArray(), CompanionOf(id));
        Assert.IsTrue(_documents.TryGetDocument(id.Uri.ToUri(), out var after));
        Assert.AreEqual(before.Text, after.Text);
        Assert.AreEqual(before.Version, after.Version);
        await _parsing.Received(1).ParseDocumentAsync(id.Uri.ToUri(), Arg.Any<CancellationToken>());
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
        _refresh.Received(1).Changed();
    }

    [TestMethod]
    [DataRow(false, DisplayName = "closed")]
    [DataRow(true, DisplayName = "open")]
    public async Task ADeletedCompanionFile_IsGone_AndIsReadAgainWhenItIsBack(bool open)
    {
        var id = await LoadFormAsync("Form1.rdform", "Form1.xaml");
        if (open)
        {
            _documents.Open(id.Uri.ToUri(), "Attribute VB_Name = \"Form1\"\r\n", 5);
        }

        _files.RemoveFile(Path.Combine(Root, "Form1.xaml"));
        await _sut.ReloadFilesAsync([UriOf("Form1.xaml")], CancellationToken.None);
        Assert.IsEmpty(CompanionOf(id));

        _files.AddFile(Path.Combine(Root, "Form1.xaml"), new MockFileData("back"u8.ToArray()));
        await _sut.ReloadFilesAsync([UriOf("Form1.xaml")], CancellationToken.None);
        CollectionAssert.AreEqual("back"u8.ToArray(), CompanionOf(id));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "closed")]
    [DataRow(true, DisplayName = "open")]
    public async Task ACompanionFileThatIsWhatWasLoaded_ChangesNothing(bool open)
    {
        var id = await LoadFormAsync("Form1.rdform", "Form1.xaml");
        if (open)
        {
            _documents.Open(id.Uri.ToUri(), "Attribute VB_Name = \"Form1\"\r\n", 5);
        }

        Assert.AreSame(WorkspaceReloadResult.Unchanged, await _sut.ReloadFilesAsync([UriOf("Form1.xaml")], CancellationToken.None));
        await _parsing.DidNotReceive().ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task TheWatchedFileChanges_ReadACompanionFileAgain()
    {
        var reload = Substitute.For<IWorkspaceReloadService>();
        await LoadAsync("A.bas");
        var changes = new WatchedFileChanges(reload, _documents, NullLogger<WatchedFileChanges>.Instance);

        await changes.ChangedAsync([new FileEvent { Uri = DocumentUri.FromFileSystemPath(Path.Combine(Root, "Form1.xaml")), Type = FileChangeType.Changed }],
            Substitute.For<OmniSharp.Extensions.LanguageServer.Protocol.Server.ILanguageServerFacade>());

        await reload.Received(1).BeginReloadFilesAsync(Arg.Is<IReadOnlyList<Uri>>(files => files.Single() == UriOf("Form1.xaml")), Arg.Any<CancellationToken>());
    }

    // the workspace once the server loaded it, which is what the host composes its session of when it starts.
    private async Task LoadedAsync(params string[] modules)
    {
        await LoadAsync(modules);
        _sut.WorkspaceLoaded();
    }

    private static string Named(string name) => $"Attribute VB_Name = \"{name}\"\r\n";

    // what the host was asked to compose its session with, each time it was.
    private HostProjectReloadParams[] Asked => [.. _host.ReceivedCalls()
        .Where(call => call.GetMethodInfo().Name == nameof(IRDCoreClientApp.SendRequestAsync))
        .Select(call => call.GetArguments()[0]).OfType<HostProjectReloadParams>()];

    private static string NameSent(HostProjectReloadParams sent, string file) => sent.KnownModules![file].Single().Name;

    // the host makes a module of its session only as it composes it: a module a file names otherwise is not analyzed, nor run, until then. The document the
    // client has open is parsed before the workspace is defined with it.
    [TestMethod]
    public async Task AFileWhoseModuleIsNamedOtherwiseOnDisk_HasTheHostComposeAgain()
    {
        await LoadedAsync("A.bas", "B.cls");
        _documents.Open(UriOf("B.cls"), Named("B"), 1);
        _files.AddFile(Path.Combine(Root, "A.bas"), new MockFileData(Named("Renamed")));

        await _sut.ReloadFilesAsync([UriOf("A.bas")], CancellationToken.None);

        Assert.HasCount(1, Asked);
        Received.InOrder(() =>
        {
            _ = _parsing.ParseDocumentAsync(UriOf("B.cls"), Arg.Any<CancellationToken>());
            _symbols.SessionComposedAnew();
            _ = _symbols.SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
        });
    }

    [TestMethod]
    public async Task AFileChangedOnDisk_ThatKeepsItsName_ComposesNothing()
    {
        await LoadedAsync("A.bas", "B.cls");
        _files.AddFile(Path.Combine(Root, "A.bas"), new MockFileData(Named("A") + "Public Changed As Long\r\n"));

        await _sut.ReloadFilesAsync([UriOf("A.bas")], CancellationToken.None);

        Assert.IsEmpty(Asked);
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
    }

    // the file on disk has the old name: the host is told the one in the buffer. Once it is, the name is the one it has.
    [TestMethod]
    [DataRow(true, DisplayName = "the workspace is defined")]
    [DataRow(false, DisplayName = "the definition does not run to its end")]
    public async Task ADocumentRenamed_HasTheHostComposeAgain_WithTheNameInItsBuffer(bool defined)
    {
        _symbols.SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true).Returns(defined);
        await LoadedAsync("A.bas", "B.cls");
        _documents.Open(UriOf("A.bas"), Named("Renamed"), 1);

        var followed = await _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);
        var again = await _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);

        Assert.AreEqual(defined, followed);
        Assert.IsFalse(again);
        Assert.AreEqual("Renamed", NameSent(Asked.Single(), "A.bas"));
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task ADocumentRenamedAndNamedBack_BeforeTheHostIsAsked_ComposesNothing()
    {
        var workspaceDefined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _symbols.WorkspaceDefinedAsync(Arg.Any<CancellationToken>()).Returns(workspaceDefined.Task);
        await LoadedAsync("A.bas");
        _documents.Open(UriOf("A.bas"), Named("Renamed"), 1);

        // the workspace is still being brought up when the name is changed back.
        var following = _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);
        Assert.IsFalse(following.IsCompleted);
        _documents.Change(UriOf("A.bas"), 2, [new TextDocumentContentChangeEvent { Text = Named("A") }]);
        workspaceDefined.SetResult();
        await following.WaitAsync(SafetyCap);

        Assert.IsEmpty(Asked);
    }

    private WorkspaceReloadService ServiceAsking(RDCore.LanguageServer.Debugging.IEditStatusMonitor editStatus)
    {
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(_host);
        return new WorkspaceReloadService(_state, _projectFiles, _documents, _workspace, _documentStates, _parsing, _symbols, orchestration, _files.Path,
            _refresh, NullLogger<WorkspaceReloadService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()), editStatus);
    }

    // the host keeps the session a program waits in, and is not asked again at each edit made meanwhile.
    [TestMethod]
    public async Task AModuleRenamedWhileAProgramWaits_IsAskedOnce_ThenAgainOnceItIsOver()
    {
        var editStatus = Substitute.For<RDCore.LanguageServer.Debugging.IEditStatusMonitor>();
        editStatus.Current.Returns(new DebugEditStatusResult { Suspended = true });
        var sut = ServiceAsking(editStatus);
        await LoadAsync("A.bas");
        sut.WorkspaceLoaded();
        HostAnswers(new HostProjectReloadResult { IsProgramRunning = true });
        _documents.Open(UriOf("A.bas"), Named("Renamed"), 1);

        await sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);
        await sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);
        Assert.HasCount(1, Asked);

        editStatus.Current.Returns(new DebugEditStatusResult());
        HostAnswers(new HostProjectReloadResult { Composed = true });
        await sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);
        await sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);
        Assert.HasCount(2, Asked);
    }

    // the host is told the module is named back, and has the session it was composed of: nothing is left to ask once the program is over.
    [TestMethod]
    public async Task AModuleRenamedAndNamedBackWhileAProgramWaits_IsNotAskedAgainOnceItIsOver()
    {
        var editStatus = Substitute.For<RDCore.LanguageServer.Debugging.IEditStatusMonitor>();
        editStatus.Current.Returns(new DebugEditStatusResult { Suspended = true });
        var sut = ServiceAsking(editStatus);
        await LoadAsync("A.bas");
        sut.WorkspaceLoaded();
        HostAnswers(new HostProjectReloadResult { IsProgramRunning = true });
        _documents.Open(UriOf("A.bas"), Named("Renamed"), 1);
        await sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);
        _documents.Change(UriOf("A.bas"), 2, [new TextDocumentContentChangeEvent { Text = Named("A") }]);
        await sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);

        editStatus.Current.Returns(new DebugEditStatusResult());
        await sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "Renamed", "A" }, Asked.Select(sent => NameSent(sent, "A.bas")).ToArray());
    }

    // a program that runs without waiting, a web server, keeps the host's session: the host is asked again at each pause in typing, and the workspace is defined
    // again only for another name, or once the program is over.
    [TestMethod]
    public async Task AModuleRenamedWhileAProgramRuns_DefinesTheWorkspaceOnceForEachName_ThenOnceItIsOver()
    {
        _symbols.SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true).Returns(true);
        await LoadedAsync("A.bas");
        HostAnswers(new HostProjectReloadResult { IsProgramRunning = true });
        _documents.Open(UriOf("A.bas"), Named("Renamed"), 1);

        Assert.IsTrue(await _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None), "renamed");
        Assert.IsFalse(await _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None), "the next pause");
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
        _refresh.Received(1).Changed();

        _documents.Change(UriOf("A.bas"), 2, [new TextDocumentContentChangeEvent { Text = Named("Another") }]);
        Assert.IsTrue(await _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None), "renamed again");

        HostAnswers(new HostProjectReloadResult { Composed = true });
        Assert.IsTrue(await _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None), "the program is over");
    }

    // the host still keeps its session, asked with the names it was asked with: what changed on disk is defined all the same.
    [TestMethod]
    public async Task AFileChangedOnDisk_WhileAProgramRunsAndAModuleIsRenamed_HasTheWorkspaceDefined()
    {
        await LoadedAsync("A.bas", "B.cls");
        HostAnswers(new HostProjectReloadResult { IsProgramRunning = true });
        _documents.Open(UriOf("A.bas"), Named("Renamed"), 1);
        await _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);
        _symbols.ClearReceivedCalls();
        _files.AddFile(Path.Combine(Root, "B.cls"), new MockFileData(Named("B") + "Public Changed As Long\r\n"));

        await _sut.ReloadFilesAsync([UriOf("B.cls")], CancellationToken.None);

        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
    }

    // the name is taken out before another is typed: the module keeps the one it had meanwhile.
    [TestMethod]
    public async Task ANameHalfTyped_KeepsTheLastOne()
    {
        await LoadedAsync("A.bas");
        _documents.Open(UriOf("A.bas"), Named(string.Empty), 1);

        await _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);

        Assert.IsEmpty(Asked);
    }

    [TestMethod]
    public async Task ACaseOfTheNameAlone_ComposesAgain()
    {
        await LoadedAsync("A.bas");
        _documents.Open(UriOf("A.bas"), Named("a"), 1);

        await _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);

        Assert.AreEqual("a", NameSent(Asked.Single(), "A.bas"));
    }

    // a host that could not be asked has the names it had: the next pause in typing asks it again.
    [TestMethod]
    public async Task AHostThatCouldNotBeAsked_IsAskedAgain()
    {
        await LoadedAsync("A.bas");
        _host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<HostProjectReloadResult>(new IOException("the connection was lost")),
                _ => Task.FromResult(new HostProjectReloadResult { Composed = true }));
        _documents.Open(UriOf("A.bas"), Named("Renamed"), 1);

        await Assert.ThrowsAsync<IOException>(() => _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None));
        await _sut.FollowNamesAsync(UriOf("A.bas"), CancellationToken.None);

        Assert.HasCount(2, Asked);
    }

    [TestMethod]
    public async Task AFileWhoseTextIsWhatWasLoaded_ChangesNothing()
    {
        await LoadAsync("A.bas");

        Assert.AreSame(WorkspaceReloadResult.Unchanged, await _sut.ReloadFilesAsync([UriOf("A.bas")], CancellationToken.None));
        await _symbols.DidNotReceiveWithAnyArgs().SyncWorkspaceAsync(default, default, default);
        _refresh.DidNotReceive().Changed();
    }

    [TestMethod]
    public async Task AFileTheProjectDoesNotList_IsNothingOfTheWorkspace()
    {
        await LoadAsync("A.bas");
        _files.AddFile(Path.Combine(Root, "Elsewhere.bas"), new MockFileData("Attribute VB_Name = \"Elsewhere\"\r\n"));

        Assert.AreSame(WorkspaceReloadResult.Unchanged, await _sut.ReloadFilesAsync([UriOf("Elsewhere.bas"), UriOf("B.cls")], CancellationToken.None));
        Assert.IsFalse(_documents.TryGetDocument(UriOf("Elsewhere.bas"), out _));
    }

    [TestMethod]
    public async Task ADocumentTheClientHasOpen_IsTheClients_AndIsNotReadAgain()
    {
        await LoadAsync("A.bas");
        _documents.Open(UriOf("A.bas"), "Attribute VB_Name = \"A\"\r\n' the client's text\r\n", 1);
        _files.AddFile(Path.Combine(Root, "A.bas"), new MockFileData("Attribute VB_Name = \"A\"\r\n' the disk's text\r\n"));

        Assert.AreSame(WorkspaceReloadResult.Unchanged, await _sut.ReloadFilesAsync([UriOf("A.bas")], CancellationToken.None));
        Assert.IsTrue(_documents.TryGetDocument(UriOf("A.bas"), out var document));
        StringAssert.Contains(document.Text, "the client's text");
    }

    [TestMethod]
    public async Task AModuleWhoseFileIsGone_IsTakenOutOfTheHost_AndItsDocumentIsMissing()
    {
        await LoadAsync("A.bas", "B.cls");
        _files.RemoveFile(Path.Combine(Root, "B.cls"));

        var result = await _sut.ReloadFilesAsync([UriOf("B.cls")], CancellationToken.None);

        Assert.AreEqual(1, result?.Reread);
        Assert.IsInstanceOfType<MissingDocumentState>(_documentStates.GetCurrentState(new TextDocumentIdentifier(UriOf("B.cls"))));
        await _symbols.Received(1).DiscardModuleAsync("B", Arg.Any<CancellationToken>(), false);
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
    }
}
