using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Designer;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Server.Handlers.Workspace;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Commands;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The files a client created, renamed or deleted in a workspace whose <c>.rdproj</c> was broken in the editor and saved: the server keeps the project it read
/// before, and the file is the user's text, which no file operation replaces.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §2.2.3 ProjectFile")]
public sealed class WorkspaceFileOperationUnreadableProjectFileTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-fileops-unreadable-ws");
    private static readonly string Other = Path.Combine(Path.GetTempPath(), "rdcore-fileops-unreadable-other");
    private static readonly string ProjectFilePath = Path.Combine(Root, ProjectFile.FileName);

    private const string Broken = "{ \"ProjectInfo\": { \"Name\": \"A\"\r\n";

    private readonly MockFileSystem _files = new();
    private readonly IServerStateProvider _state = Substitute.For<IServerStateProvider>();
    private readonly ProjectFileService _projectFiles;
    private readonly WorkspaceService _workspace;
    private readonly WorkspaceReloadService _reload;
    private readonly WorkspaceProjects _projects;
    private readonly WorkspaceDocumentService _documents;
    private readonly IProjectFileWriter _writer = Substitute.For<IProjectFileWriter>();
    private readonly WorkspaceFileOperationService _sut;

    public WorkspaceFileOperationUnreadableProjectFileTests()
    {
        _state.State.Returns(ServerState.Initializing);
        var parsing = Substitute.For<IParsingClientService>();
        parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new ModuleParser().Parse((Uri)call[0], "Public Sub Foo()\r\nEnd Sub")));
        var host = Substitute.For<IRDCoreClientApp>();
        host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(ProjectReload)] });
        host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new HostProjectReloadResult { Composed = true }));
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.RuntimeEnvironment.Returns(host);

        var documentStates = new DocumentStateProvider(NullLogger<DocumentStateProvider>.Instance);
        _projectFiles = new ProjectFileService(NullLogger<ProjectFileService>.Instance, _files.Path, _files.File, TestProjectFileLoader.Of(_files),
            () => SupportedLanguages.RDVBA);
        var documents = _documents = new WorkspaceDocumentService(documentStates, NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);
        _projects = new WorkspaceProjects(_projectFiles, _files);
        _workspace = new WorkspaceService(_state, NullLogger<WorkspaceService>.Instance, _files.Path, _files.File, _projectFiles, documents,
            documentStates, () => SupportedLanguages.RDVBA, _projects, TestProjectFileLoader.Of(_files));
        _reload = new WorkspaceReloadService(_state, _projectFiles, documents, _workspace, documentStates, parsing, Substitute.For<RDCore.LanguageServer.Symbols.ISymbolSyncService>(),
            orchestration, _files.Path, Substitute.For<IWorkspaceRefresh>(), NullLogger<WorkspaceReloadService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()));
        _sut = new WorkspaceFileOperationService(_reload, _projectFiles, _files.Path, _files.File, _files.Directory, () => SupportedLanguages.RDVBA, _projects, _writer,
            documents, documentStates, NullLogger<WorkspaceFileOperationService>.Instance);

        _files.AddFile(Path.Combine(Root, "A.bas"), new MockFileData(Source("A")));
        Write(JsonSerializer.Serialize(new ProjectFile(Root, new RDCoreProject { Name = "Kept", Modules = [new RDCoreModule { RelativeUri = "A.bas" }] })));
    }

    private Task<DesignerFilesResult> DesignerAsync(Uri[] created, Uri[] deleted, ILanguageServerFacade? server = null)
        => new DesignerFiles(_sut, NullLogger<DesignerFiles>.Instance) { Server = server ?? Substitute.For<ILanguageServerFacade>() }
            .FilesAsync(new DesignerFilesParams { Created = created, Deleted = deleted }, CancellationToken.None);

    private Uri[] NewForm(string name)
    {
        _files.AddFile(Path.Combine(Root, $"{name}.xaml"), new MockFileData("<Form />"));
        _files.AddFile(Path.Combine(Root, $"{name}.rdform"), new MockFileData(Source(name)));
        // as a client writes the address of a file: with the colon of its drive escaped.
        return [.. new[] { "xaml", "rdform" }.Select(end => new Uri(new Uri(Path.Combine(Root, $"{name}.{end}")).AbsoluteUri.Replace("file:///C:", "file:///c%3A")))];
    }

    private string[] ListedOnDisk()
    {
        var info = JsonSerializer.Deserialize<ProjectFile>(OnDisk)!.ProjectInfo;
        return [.. info.Modules.Select(module => module.RelativeUri), .. info.OtherFiles.Select(file => file.RelativeUri)];
    }

    // rdcore/designer/files lists what workspace/didCreateFiles and workspace/didDeleteFiles do.
    [TestMethod]
    public async Task TheFilesADesignerSays_AreListedAsTheClientsNotificationsListThem()
    {
        await _workspace.LoadAsync(Root, [Root]);
        _state.State.Returns(ServerState.Running);
        var before = ListedOnDisk();
        var form = NewForm("Form1");
        await _sut.CreatedAsync(form.Select(WorkspaceFileOperationFilters.LocalUri), CancellationToken.None);
        var listed = ListedOnDisk();
        await _sut.DeletedAsync(form.Select(WorkspaceFileOperationFilters.LocalUri), CancellationToken.None);
        CollectionAssert.AreEqual(before, ListedOnDisk());

        Assert.IsNull((await DesignerAsync(form, [])).Problem);
        CollectionAssert.AreEqual(listed, ListedOnDisk());
        CollectionAssert.Contains(listed, "Form1.rdform");
        Assert.IsNull((await DesignerAsync(form, [])).Problem);
        CollectionAssert.AreEqual(listed, ListedOnDisk(), "said twice");

        Assert.IsNull((await DesignerAsync([], form)).Problem);
        CollectionAssert.AreEqual(before, ListedOnDisk());
        Assert.IsNull((await DesignerAsync(form, form)).Problem);
        CollectionAssert.AreEqual(listed, ListedOnDisk(), "deleted, and made again");
    }

    [TestMethod]
    public async Task WhatADesignersFilesCouldNotDo_IsInTheAnswer_AndInNoWindow()
    {
        await _workspace.LoadAsync(Root, [Root]);
        _state.State.Returns(ServerState.Running);
        var server = Substitute.For<ILanguageServerFacade>();
        _files.AddFile(Path.Combine(Root, "Sub", "A.bas"), new MockFileData(Source("A")));

        var taken = await DesignerAsync([new Uri(Path.Combine(Root, "Sub", "A.bas"))], [], server);
        Write(Broken);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => _reload.ReloadAsync(CancellationToken.None));
        var form = NewForm("Form1");
        var unreadable = await DesignerAsync(form, form, server);

        Assert.AreEqual(string.Format(WorkspaceMessages.FileNotAddedModuleNameTaken, "Sub/A.bas", "A"), taken.Problem!.Replace('\\', '/'));
        StringAssert.Contains(unreadable.Problem, _projectFiles.Unreadable!.Reason);
        Assert.AreEqual(unreadable.Problem!.IndexOf(_projectFiles.Unreadable!.Reason, StringComparison.Ordinal),
            unreadable.Problem.LastIndexOf(_projectFiles.Unreadable!.Reason, StringComparison.Ordinal), "said once");
        Assert.IsEmpty(server.ReceivedCalls());
    }

    // a new form of a designer, in the folder of a project the program references: it is that project's, wherever its folder is.
    [TestMethod]
    [DataRow(false, DisplayName = "a folder beside the first project's")]
    [DataRow(true, DisplayName = "a folder in the first project's")]
    public async Task AFormCreatedInTheFolderOfAnotherProject_IsAModuleOfThatProject(bool isNested)
    {
        var other = isNested ? Path.Combine(Root, "Lib") : Other;
        await _workspace.LoadAsync(Root, [Root]);
        _state.State.Returns(ServerState.Running);
        _projects.Add(new WorkspaceProject(other, new ProjectFile(other, new RDCoreProject { Name = "Other" })));
        Uri[] created = [new(Path.Combine(other, "Form1.xaml")), new(Path.Combine(other, "Form1.rdform"))];
        _files.AddFile(created[0].LocalPath, new MockFileData("<Form />"));
        _files.AddFile(created[1].LocalPath, new MockFileData(Source("Form1")));

        var result = await _sut.CreatedAsync(created, CancellationToken.None);
        var again = _projects.Projects[1].Project;
        await _sut.CreatedAsync(created, CancellationToken.None);

        Assert.IsEmpty(result!.NotAdded);
        CollectionAssert.AreEqual(new[] { "A.bas" }, KeptModules);
        CollectionAssert.AreEqual(new[] { "Form1.rdform" }, again.ProjectInfo.Modules.Select(module => module.RelativeUri).ToArray());
        await _writer.Received(1).SaveAsync(Arg.Is<ProjectFile>(project => project.ProjectInfo.Name == "Other"), Arg.Any<CancellationToken>());
        Assert.IsTrue(_documents.TryGetDocument(created[1], out var form));
        Assert.IsTrue(form.Projects.SequenceEqual([other]));
        Assert.IsFalse(form.Companion.IsEmpty);
    }

    private static string Source(string name) => $"Attribute VB_Name = \"{name}\"\r\nOption Explicit\r\n";

    private void Write(string text) => _files.AddFile(ProjectFilePath, new MockFileData(text));

    private string OnDisk => _files.File.ReadAllText(ProjectFilePath);

    private string[] KeptModules => [.. _projectFiles.Project.ProjectInfo.Modules.Select(module => module.RelativeUri)];

    private static Uri UriOf(string relativePath) => new(Path.Combine(Root, relativePath));

    // what the client did to the file system, which is done on disk before the client tells the server.
    private Task OperateAsync(string operation)
    {
        switch (operation)
        {
            case "create":
                _files.AddFile(Path.Combine(Root, "B.bas"), new MockFileData(Source("B")));
                return _sut.CreatedAsync([UriOf("B.bas")], CancellationToken.None);
            case "rename":
                _files.File.Move(Path.Combine(Root, "A.bas"), Path.Combine(Root, "C.bas"));
                return _sut.RenamedAsync([(UriOf("A.bas"), UriOf("C.bas"))], CancellationToken.None);
            case "delete":
                _files.File.Delete(Path.Combine(Root, "A.bas"));
                return _sut.DeletedAsync([UriOf("A.bas")], CancellationToken.None);
            default:
                throw new ArgumentOutOfRangeException(nameof(operation), operation, null);
        }
    }

    // the modules the project lists once the operation is made of it, as the project file says.
    private static string[] ModulesAfter(string operation) => operation switch
    {
        "create" => ["A.bas", "B.bas"],
        "rename" => ["C.bas"],
        "delete" => [],
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
    };

    private static string[] ModulesOnDisk(string text)
        => [.. JsonSerializer.Deserialize<ProjectFile>(text)!.ProjectInfo.Modules.Select(module => module.RelativeUri)];

    // the workspace as it runs with a readable project file, which the user then breaks and saves: the server reads it again, and keeps the project it had.
    private async Task StartRunningThenBreakTheFileAsync()
    {
        await _workspace.LoadAsync(Root, [Root]);
        _state.State.Returns(ServerState.Running);
        Write(Broken);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => _reload.ReloadAsync(CancellationToken.None));
        Assert.IsNotNull(_projectFiles.Unreadable);
    }

    [TestMethod]
    [DataRow("create")]
    [DataRow("rename")]
    [DataRow("delete")]
    public async Task AFileOperation_OfAProjectFileThatCannotBeRead_WritesNothing_AndSaysSo(string operation)
    {
        await StartRunningThenBreakTheFileAsync();

        var culture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try
        {
            var refused = await Assert.ThrowsAsync<ServerCommandRefusedException>(() => OperateAsync(operation));

            StringAssert.StartsWith(refused.Message, "The project file cannot be read. ");
            StringAssert.Contains(refused.Message, _projectFiles.Unreadable!.Reason);
            Assert.AreEqual(Broken, OnDisk, "the user's text is on disk as they left it");
            Assert.IsNotNull(_projectFiles.Unreadable, "the file is still unreadable: nothing was read again");
            CollectionAssert.AreEqual(new[] { "A.bas" }, KeptModules, "the kept project is not changed either");
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
        }
    }

    [TestMethod]
    [DataRow("create")]
    [DataRow("rename")]
    [DataRow("delete")]
    public async Task AFileOperation_OfAProjectFileTheUserRepaired_IsWritten(string operation)
    {
        await StartRunningThenBreakTheFileAsync();
        await Assert.ThrowsAsync<ServerCommandRefusedException>(() => OperateAsync(operation));

        // the operation the user did while the file could not be read is done again, as the client tells it once the file is whole.
        Write(JsonSerializer.Serialize(new ProjectFile(Root, new RDCoreProject { Name = "Repaired", Modules = [new RDCoreModule { RelativeUri = "A.bas" }] })));
        _files.File.Delete(Path.Combine(Root, "B.bas"));
        _files.File.Delete(Path.Combine(Root, "C.bas"));
        _files.AddFile(Path.Combine(Root, "A.bas"), new MockFileData(Source("A")));
        await _reload.ReloadAsync(CancellationToken.None);
        Assert.IsNull(_projectFiles.Unreadable);

        await OperateAsync(operation);

        StringAssert.Contains(OnDisk, "\"Repaired\"", "the change is made of the project the user wrote");
        CollectionAssert.AreEqual(ModulesAfter(operation), ModulesOnDisk(OnDisk));
    }

    [TestMethod]
    [DataRow("create")]
    [DataRow("rename")]
    [DataRow("delete")]
    public async Task AFileOperation_OfAReadableProjectFile_IsWritten(string operation)
    {
        await _workspace.LoadAsync(Root, [Root]);
        _state.State.Returns(ServerState.Running);

        await OperateAsync(operation);

        StringAssert.Contains(OnDisk, "\"Kept\"");
        CollectionAssert.AreEqual(ModulesAfter(operation), ModulesOnDisk(OnDisk));
    }

    [TestMethod]
    public async Task ARename_OfAProjectFileThatCannotBeRead_StillListsTheFileUnderItsNewPath_InTheOtherProjects()
    {
        await StartRunningThenBreakTheFileAsync();
        var otherFile = new ProjectFile(Other, new RDCoreProject { Name = "Other", Modules = [new RDCoreModule { RelativeUri = "Shared.bas" }] });
        _projects.Add(new WorkspaceProject(Other, otherFile));
        _files.AddFile(Path.Combine(Other, "Renamed.bas"), new MockFileData(Source("Renamed")));

        await Assert.ThrowsAsync<ServerCommandRefusedException>(
            () => _sut.RenamedAsync([(new Uri(Path.Combine(Other, "Shared.bas")), new Uri(Path.Combine(Other, "Renamed.bas")))], CancellationToken.None));

        await _writer.Received(1).SaveAsync(
            Arg.Is<ProjectFile>(saved => saved.ProjectInfo.Modules.Select(module => module.RelativeUri).SequenceEqual(new[] { "Renamed.bas" })), Arg.Any<CancellationToken>());
        Assert.AreEqual(Broken, OnDisk, "the primary project file is the user's text, as they left it");
    }

    [TestMethod]
    public async Task ADelete_OfAProjectFileThatCannotBeRead_StillForgetsTheFile_InTheOtherProjects()
    {
        await StartRunningThenBreakTheFileAsync();
        var otherFile = new ProjectFile(Other, new RDCoreProject { Name = "Other", Modules = [new RDCoreModule { RelativeUri = "Shared.bas" }] });
        _projects.Add(new WorkspaceProject(Other, otherFile));

        await Assert.ThrowsAsync<ServerCommandRefusedException>(
            () => _sut.DeletedAsync([new Uri(Path.Combine(Other, "Shared.bas"))], CancellationToken.None));

        await _writer.Received(1).SaveAsync(Arg.Is<ProjectFile>(saved => saved.ProjectInfo.Modules.Length == 0), Arg.Any<CancellationToken>());
        Assert.AreEqual(Broken, OnDisk, "the primary project file is the user's text, as they left it");
    }
}
