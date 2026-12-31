using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Progress;
using RDCore.SDK.Server.Progress;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A <c>.rdproj</c> that cannot be read as the server starts leaves it running with no workspace; the reload its fixed file is saved with loads the
/// workspace the client gave when it initialized, and brings it up as the server does after initialize.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §2.2.3 ProjectFile")]
public sealed class ProjectFileAwaitedAtStartTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-awaited-ws");
    private static readonly string ProjectFilePath = Path.Combine(Root, ProjectFile.FileName);

    private const string Unreadable = """{ "ProjectInfo": { "Name": "A", "References": [ 42 ] } }""";

    private readonly MockFileSystem _files = new();
    private readonly IServerStateProvider _state = Substitute.For<IServerStateProvider>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly ISymbolSyncService _symbols = Substitute.For<ISymbolSyncService>();
    private readonly IRDCoreClientApp _host = Substitute.For<IRDCoreClientApp>();
    private readonly IWorkspaceRefresh _refresh = Substitute.For<IWorkspaceRefresh>();
    private readonly DocumentStateProvider _documentStates = new(NullLogger<DocumentStateProvider>.Instance);
    private readonly ProjectFileService _projectFiles;
    private readonly WorkspaceProjects _projects;
    private readonly WorkspaceDocumentService _documents;
    private readonly WorkspaceService _workspace;
    private readonly ProjectFileDiagnostics _diagnostics;
    private readonly WorkspaceReloadService _sut;

    public ProjectFileAwaitedAtStartTests()
    {
        _state.State.Returns(ServerState.Initializing);
        _parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse((Uri)call[0], "Public Sub Foo()\r\nEnd Sub")));
        _host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        _host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(ProjectReload)] });
        _host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new HostProjectReloadResult { Composed = true }));
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(_host);

        _projectFiles = new ProjectFileService(NullLogger<ProjectFileService>.Instance, _files.Path, _files.File, TestProjectFileLoader.Of(_files),
            () => SupportedLanguages.RDVBA);
        _documents = new WorkspaceDocumentService(_documentStates, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);
        _projects = new WorkspaceProjects(_projectFiles, _files);
        _workspace = new WorkspaceService(_state, NullLogger<WorkspaceService>.Instance, _files.Path, _files.File, _projectFiles, _documents,
            _documentStates, () => SupportedLanguages.RDVBA, _projects, TestProjectFileLoader.Of(_files));
        _diagnostics = new ProjectFileDiagnostics(_projects, Substitute.For<IDiagnosticsPublisher>(), projectFile: _projectFiles, refresh: _refresh);
        _sut = new WorkspaceReloadService(_state, _projectFiles, _documents, _workspace, _documentStates, _parsing, _symbols, orchestration, _files.Path,
            _refresh, NullLogger<WorkspaceReloadService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()), projectFileDiagnostics: _diagnostics);

        _files.AddFile(Path.Combine(Root, "A.bas"), new MockFileData("Attribute VB_Name = \"A\"\r\n"));
        _files.AddFile(Path.Combine(Root, "B.bas"), new MockFileData("Attribute VB_Name = \"B\"\r\n"));
    }

    private void Write(string text) => _files.AddFile(ProjectFilePath, new MockFileData(text));

    private void WriteReadable()
        => Write(JsonSerializer.Serialize(new ProjectFile(Root, new RDCoreProject
        {
            Name = "Fixed",
            Modules = [new RDCoreModule { RelativeUri = "A.bas" }, new RDCoreModule { RelativeUri = "B.bas" }],
        })));

    // the server as it initializes with a project file that cannot be read, and then runs.
    private async Task StartUnreadableAsync()
    {
        Write(Unreadable);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => _workspace.LoadAsync(Root, [Root]));
        _state.State.Returns(ServerState.Running);
    }

    private static string FindingsOf(
        IReadOnlyList<(OmniSharp.Extensions.LanguageServer.Protocol.DocumentUri Uri, IReadOnlyList<Diagnostic> Diagnostics)> reports)
        => string.Join(",", reports.SelectMany(report => report.Diagnostics).Select(diagnostic => diagnostic.Code?.String));

    [TestMethod]
    public async Task AProjectFileThatIsFixed_BringsTheWorkspaceUp_WithTheReload()
    {
        await StartUnreadableAsync();
        Assert.IsTrue(_workspace.IsAwaitingProject);
        StringAssert.Contains(FindingsOf(await _diagnostics.CurrentAsync(CancellationToken.None)), "RDC31003");

        WriteReadable();
        var result = await _sut.ReloadAsync(CancellationToken.None);

        Assert.IsFalse(_workspace.IsAwaitingProject);
        Assert.AreEqual(new WorkspaceReloadResult(Added: 2, Removed: 0, IsHostComposed: true, IsProgramRunning: false), result);
        Assert.AreEqual("Fixed", _projects.Projects.Single().Project.ProjectInfo.Name);
        foreach (var module in new[] { "A.bas", "B.bas" })
        {
            var uri = new Uri(Path.Combine(Root, module));
            Assert.IsTrue(_documents.TryGetDocument(uri, out _), module);
            await _parsing.Received(1).ParseDocumentAsync(uri, Arg.Any<CancellationToken>());
        }

        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
        _refresh.Received().Changed();
        Assert.IsNull(_projectFiles.Unreadable);
        Assert.DoesNotContain("RDC31003", FindingsOf(await _diagnostics.CurrentAsync(CancellationToken.None)));
    }

    [TestMethod]
    public async Task AProjectFileSavedStillBroken_StaysUnreadable_AndTheDiagnosticIsUpdated()
    {
        await StartUnreadableAsync();
        Write("{ \"ProjectInfo\": { \"Name\": \"A\"\r\n");

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => _sut.ReloadAsync(CancellationToken.None));

        Assert.IsTrue(_workspace.IsAwaitingProject);
        Assert.IsNotNull(_projectFiles.Unreadable);
        var reports = await _diagnostics.CurrentAsync(CancellationToken.None);
        StringAssert.Contains(FindingsOf(reports), "RDC31003");
        StringAssert.Contains(reports.SelectMany(report => report.Diagnostics).Single(diagnostic => diagnostic.Code?.String == "RDC31003").Message,
            _projectFiles.Unreadable.Reason);
        await _symbols.DidNotReceive().SyncWorkspaceAsync(Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>(), Arg.Any<bool>(), Arg.Any<bool>());

        // and the file fixed after that is read as the first fix is.
        WriteReadable();
        Assert.IsNotNull(await _sut.ReloadAsync(CancellationToken.None));
        Assert.IsFalse(_workspace.IsAwaitingProject);
    }

    [TestMethod]
    public async Task ANormalStart_AwaitsNothing_AndAReloadOfTheSameFileChangesNothing()
    {
        WriteReadable();
        await _workspace.LoadAsync(Root, [Root]);
        _state.State.Returns(ServerState.Running);

        Assert.IsFalse(_workspace.IsAwaitingProject);
        Assert.AreEqual(WorkspaceReloadResult.Unchanged, await _sut.ReloadAsync(CancellationToken.None));
        await _symbols.DidNotReceive().SyncWorkspaceAsync(Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>(), Arg.Any<bool>(), Arg.Any<bool>());
    }
}
