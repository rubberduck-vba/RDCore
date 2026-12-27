using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.CLI.Host.Handlers;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.Runtime.Support.Host;
using RDCore.SDK;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;
using RDCore.Tests.Platform;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A module whose name changes in its text, and its file renamed before or after it: the environment host's session has the module by the name its text gives it
/// now, and none by the one before, whatever order the client says so in, and whether the file is saved or not.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class RenamedModuleHostReloadTests
{
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-renamed-module-ws");

    private static readonly Uri Panel = UriOf("Panel.cls");
    private static readonly Uri Board = UriOf("Board.cls");

    private readonly MockFileSystem _files = new();
    private readonly WorkspaceDocumentService _documents;
    private readonly ProjectFileService _projectFiles;
    private readonly WorkspaceReloadService _reload;
    private readonly DocumentLifecycleService _lifecycle;
    private readonly WorkspaceFileOperationService _operations;
    private readonly EnvironmentSessionProvider _session;
    private readonly DocumentStateProvider _documentStates = new(NullLogger<DocumentStateProvider>.Instance);

    public RenamedModuleHostReloadTests()
    {
        // the environment host: the real session and the real handler of the reload, over the same files.
        var options = Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions());
        _session = new EnvironmentSessionProvider(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), _files,
            NullLogger<EnvironmentSessionProvider>.Instance);
        var reloading = new HostProjectReloadHandler(_session, TestProjectFileLoader.Of(_files), options, NullLogger<HostProjectReloadHandler>.Instance);
        var host = Substitute.For<IRDCoreClientApp>();
        host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(ProjectReload)] });
        host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>())
            .Returns(call => reloading.Handle((HostProjectReloadParams)call[0], CancellationToken.None));
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(host);

        var state = Substitute.For<IServerStateProvider>();
        state.State.Returns(ServerState.Running);
        _documents = new WorkspaceDocumentService(_documentStates, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);
        var parsing = Substitute.For<IParsingClientService>();
        parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(call => Task.FromResult(
            new ModuleParser().Parse((Uri)call[0], _documents.TryGetDocument((Uri)call[0], out var document) ? document.Text : string.Empty)));
        var symbols = Substitute.For<ISymbolSyncService>();
        symbols.SyncWorkspaceAsync(Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>(), Arg.Any<bool>()).Returns(true);

        _projectFiles = new ProjectFileService(NullLogger<ProjectFileService>.Instance, _files.Path, _files.File, TestProjectFileLoader.Of(_files),
            () => SupportedLanguages.RDVBA);
        var projects = new RDCore.LanguageServer.Workspace.Services.WorkspaceProjects(_projectFiles, _files);
        projects.Initialize(Root, [Root], [Root]);
        var workspace = new WorkspaceService(state, NullLogger<WorkspaceService>.Instance, _files.Path, _files.File, _projectFiles, _documents,
            _documentStates, () => SupportedLanguages.RDVBA, projects, TestProjectFileLoader.Of(_files));
        var refresh = Substitute.For<IWorkspaceRefresh>();
        _reload = new WorkspaceReloadService(state, _projectFiles, _documents, workspace, _documentStates, parsing, symbols, orchestration, _files.Path,
            refresh, NullLogger<WorkspaceReloadService>.Instance, options);
        _operations = new WorkspaceFileOperationService(_reload, _projectFiles, _files.Path, _files.File, _files.Directory, () => SupportedLanguages.RDVBA,
            projects, Substitute.For<IProjectFileWriter>(), _documents, _documentStates, NullLogger<WorkspaceFileOperationService>.Instance);
        _lifecycle = new DocumentLifecycleService(_documents, parsing, symbols, Substitute.For<IDocumentDiagnosticsService>(),
            Substitute.For<IDiagnosticsPublisher>(), refresh, NullLogger<DocumentLifecycleService>.Instance, TimeSpan.Zero, reload: _reload);
    }

    private static Uri UriOf(string file) => new(Path.Combine(Root, file));

    private static string Standard(string name) => $"Attribute VB_Name = \"{name}\"\r\nPublic Sub Bar()\r\nEnd Sub\r\n";

    private static string Class(string name)
        => $"VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\nAttribute VB_Name = \"{name}\"\r\nAttribute VB_PredeclaredId = True\r\n"
            + "Public Sub Bar()\r\nEnd Sub\r\n";

    // the server and the host as they are once the workspace is loaded, from the files as they are on disk.
    private async Task LoadAsync(string file, string text)
    {
        _files.AddFile(Path.Combine(Root, file), new MockFileData(text));
        _files.AddFile(Path.Combine(Root, ProjectFile.FileName), new MockFileData(JsonSerializer.Serialize(new ProjectFile(Root, new RDCoreProject
        {
            Name = "Project1",
            Modules = [new RDCoreModule { RelativeUri = file }],
        }))));
        await _projectFiles.LoadAsync(Root);
        _session.Compose(_projectFiles.Project.ProjectInfo, new Uri(_projectFiles.Project.Uri));
        _documents.Initialize(Root);
        var id = new TextDocumentIdentifier(UriOf(file));
        _documentStates.Initialize([id]);
        await _documents.TryLoadAsync(id);
        _reload.WorkspaceLoaded();
    }

    // everything that comes of what the client said of the document is done.
    private async Task SettledAsync(Uri document)
    {
        await _lifecycle.WhenRefreshedAsync(document).WaitAsync(Patience);
        await _reload.WhenIdleAsync(CancellationToken.None).WaitAsync(Patience);
    }

    private string TextOf(Uri document)
    {
        Assert.IsTrue(_documents.TryGetDocument(document, out var found), $"{document}");
        return found.Text;
    }

    private async Task OpenAsync(Uri document, string text)
    {
        _lifecycle.Opened(document, text, 1);
        await SettledAsync(document);
    }

    private async Task EditAsync(Uri document, int version, string text, bool saved)
    {
        _lifecycle.Changed(document, version, [new TextDocumentContentChangeEvent { Text = text }]);
        await SettledAsync(document);
        if (saved)
        {
            _files.File.WriteAllText(document.LocalPath, text);
            _lifecycle.Saved(document, null);
            await SettledAsync(document);
        }
    }

    // a client that renames a file it has open: the file is moved, its document opened at the new path with the text it had and closed at the old one, and only
    // then is the server told of the rename.
    private void MoveOpen(Uri from, Uri to)
    {
        var text = TextOf(from);
        _files.File.Move(from.LocalPath, to.LocalPath);
        _lifecycle.Opened(to, text, 1);
    }

    private async Task RenameFileAsync(Uri from, Uri to)
    {
        MoveOpen(from, to);
        await _lifecycle.ClosedAsync(from);
        await SaidRenamedAsync(from, to);
    }

    private async Task SaidRenamedAsync(Uri from, Uri to)
    {
        var renamed = await _operations.RenamedAsync([(from, to)], CancellationToken.None);
        Assert.IsNotNull(renamed);
        await renamed.Completed.WaitAsync(Patience);
        await SettledAsync(to);
    }

    private void AssertTheSessionHas(string name, string butNot)
    {
        Assert.IsTrue(_session.Session.Symbols.TryGetModule(name, out _), $"the session has {name}");
        Assert.IsFalse(_session.Session.Symbols.TryGetModule(butNot, out _), $"the session has no {butNot}");
    }

    [TestMethod]
    [DataRow("Panel.bas", false, DisplayName = "a standard module")]
    [DataRow("Panel.cls", true, DisplayName = "a predeclared class")]
    public async Task AModuleRenamedInItsBuffer_IsAModuleOfTheHostsSession_AndTheOneItWasIsNot(string file, bool isClass)
    {
        Func<string, string> text = isClass ? Class : Standard;
        await LoadAsync(file, text("Panel"));
        await OpenAsync(UriOf(file), text("Panel"));

        await EditAsync(UriOf(file), 2, text("Board"), saved: false);

        AssertTheSessionHas("Board", butNot: "Panel");
        Assert.IsTrue(_session.Session.Symbols.TryGetModule("Board", out var module));
        Assert.AreEqual(isClass, module is VBClassModuleSymbol);
    }

    // closed without being saved, the module is the one on disk again.
    [TestMethod]
    public async Task AModuleRenamedInItsBuffer_ThatIsClosedUnsaved_IsTheOneOnDiskAgain()
    {
        await LoadAsync("Panel.cls", Class("Panel"));
        await OpenAsync(Panel, Class("Panel"));
        await EditAsync(Panel, 2, Class("Board"), saved: false);

        await _lifecycle.ClosedAsync(Panel);
        await SettledAsync(Panel);

        AssertTheSessionHas("Panel", butNot: "Board");
    }

    // the module and its file renamed, the file first: when the server is told of it, the text has the old name on disk and in the buffer.
    private async Task RenameFileThenTextAsync(bool saved)
    {
        await LoadAsync("Panel.cls", Class("Panel"));
        await OpenAsync(Panel, Class("Panel"));
        await RenameFileAsync(Panel, Board);
        await EditAsync(Board, 2, Class("Board"), saved);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "saved")]
    [DataRow(false, DisplayName = "not saved")]
    public async Task TheFileRenamed_ThenItsText_IsTheModuleOfTheNewName(bool saved)
    {
        await RenameFileThenTextAsync(saved);

        AssertTheSessionHas("Board", butNot: "Panel");
    }

    // the text is edited before the server is told that the file was renamed.
    [TestMethod]
    public async Task TheFileRenamed_AndItsTextEdited_BeforeTheServerIsTold_IsTheModuleOfTheNewName()
    {
        await LoadAsync("Panel.cls", Class("Panel"));
        await OpenAsync(Panel, Class("Panel"));

        MoveOpen(Panel, Board);
        await _lifecycle.ClosedAsync(Panel);
        await EditAsync(Board, 2, Class("Board"), saved: false);
        await SaidRenamedAsync(Panel, Board);

        AssertTheSessionHas("Board", butNot: "Panel");
    }

    // the server is told that the file was renamed before its document is opened at the new path: it reads the old name from disk first.
    [TestMethod]
    [DataRow(true, DisplayName = "saved")]
    [DataRow(false, DisplayName = "not saved")]
    public async Task TheFileRenamed_AndTheServerTold_BeforeItsDocumentIsOpened_IsTheModuleOfTheNewName(bool saved)
    {
        await LoadAsync("Panel.cls", Class("Panel"));
        await OpenAsync(Panel, Class("Panel"));

        _files.File.Move(Panel.LocalPath, Board.LocalPath);
        await SaidRenamedAsync(Panel, Board);
        await OpenAsync(Board, Class("Panel"));
        await _lifecycle.ClosedAsync(Panel);
        await EditAsync(Board, 2, Class("Board"), saved);

        AssertTheSessionHas("Board", butNot: "Panel");
    }

    [TestMethod]
    [DataRow(true, DisplayName = "saved")]
    [DataRow(false, DisplayName = "not saved")]
    public async Task ARenameUndone_TheFileThenItsText_IsTheModuleItWas(bool saved)
    {
        await RenameFileThenTextAsync(saved);

        await RenameFileAsync(Board, Panel);
        await EditAsync(Panel, 2, Class("Panel"), saved);

        AssertTheSessionHas("Panel", butNot: "Board");
    }

    [TestMethod]
    [DataRow(true, DisplayName = "saved")]
    [DataRow(false, DisplayName = "not saved")]
    public async Task ARenameUndone_TheTextThenItsFile_IsTheModuleItWas(bool saved)
    {
        await RenameFileThenTextAsync(saved);

        await EditAsync(Board, 3, Class("Panel"), saved);
        await RenameFileAsync(Board, Panel);

        AssertTheSessionHas("Panel", butNot: "Board");
    }

    // the host reads a file from disk when the request does not name it as the project does: the tests above hand it the request without the wire.
    [TestMethod]
    public void TheModulesOfAnOpenFile_ReachTheHost_UnderThePathTheProjectListsItBy()
    {
        var sent = new HostProjectReloadParams
        {
            WorkspaceRoot = Wire.FileUri(Root),
            KnownModules = new Dictionary<string, IReadOnlyList<DeclaredModule>>
            {
                ["Board.cls"] = [new DeclaredModule("Board", ModuleType.ClassModule, IsBlock: false)],
            },
        };

        var read = Wire.RoundTrip(sent);

        CollectionAssert.AreEqual(new[] { "Board.cls" }, read.KnownModules!.Keys.ToArray());
    }
}
