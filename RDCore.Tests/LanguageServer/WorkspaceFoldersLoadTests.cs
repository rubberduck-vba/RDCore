using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Server;
using RDCore.LanguageServer.Server.Handlers.Workspace;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.LanguageServer.Symbols;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;
using RDCore.SDK.Platform.Components;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A client that opens several folders (<strong>LSP 3.17</strong> <c>workspaceFolders</c>): each folder that is a project's is loaded as one, a folder that only
/// holds the sources a project lists is not, and a file no folder holds is refused.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class WorkspaceFoldersLoadTests
{
    private static readonly string Base = Path.Combine(Path.GetTempPath(), "rdcore-folders-load");
    private static readonly string App = Path.Combine(Base, "App");
    private static readonly string Shared = Path.Combine(Base, "Shared");
    private static readonly string Lib = Path.Combine(Base, "Lib");

    private static readonly string Util = Path.Combine(Shared, "Util.bas");

    private static MockFileData ProjectOf(string root, string name, params string[] modules) => ProjectImportedFrom(root, name, null, modules);

    internal static MockFileData ProjectImportedFrom(string root, string name, string? source, params string[] modules)
        => new(JsonSerializer.Serialize(new ProjectFile(root, new RDCoreProject
        {
            Name = name,
            SourceProject = source,
            Modules = [.. modules.Select(module => new RDCoreModule { RelativeUri = module })],
        })));

    // App lists its own Main.bas and ..\Shared\Util.bas, as a .vbp that lists ..\Shared\Util.bas does; Lib lists the same Util.bas and a Lib.bas of its own.
    private static MockFileSystem Files() => new(new Dictionary<string, MockFileData>
    {
        [Path.Combine(App, ProjectFile.FileName)] = ProjectOf(App, "App", "Main.bas", Path.Combine("..", "Shared", "Util.bas")),
        [Path.Combine(App, "Main.bas")] = new("Attribute VB_Name = \"Main\"\r\n"),
        [Util] = new("Attribute VB_Name = \"Util\"\r\n"),
        [Path.Combine(Lib, ProjectFile.FileName)] = ProjectOf(Lib, "Lib", "Lib.bas", Path.Combine("..", "Shared", "Util.bas")),
        [Path.Combine(Lib, "Lib.bas")] = new("Attribute VB_Name = \"Lib\"\r\n"),
    });

    internal sealed class Loaded(MockFileSystem files)
    {
        public readonly ProjectFileService ProjectFiles = new(NullLogger<ProjectFileService>.Instance, files.Path, files.File, TestProjectFileLoader.Of(files), () => SupportedLanguages.RDVBA);
        public readonly DocumentStateProvider States = new(NullLogger<DocumentStateProvider>.Instance);
        public WorkspaceDocumentService Documents = null!;
        public WorkspaceProjects Projects = null!;
        public WorkspaceService Workspace = null!;

        public async Task<Loaded> LoadAsync(string root, params string[] folders)
        {
            var state = Substitute.For<IServerStateProvider>();
            state.State.Returns(ServerState.Initializing);
            Documents = new WorkspaceDocumentService(States, NullLogger<WorkspaceDocumentService>.Instance, files.Path, files.File);
            Projects = new WorkspaceProjects(ProjectFiles, files);
            Workspace = new WorkspaceService(
                state, NullLogger<WorkspaceService>.Instance, files.Path, files.File, ProjectFiles, Documents, States,
                () => SupportedLanguages.RDVBA, Projects, TestProjectFileLoader.Of(files));
            await Workspace.LoadAsync(root, folders);
            return this;
        }

        public WorkspaceReloadService? Reload { get; private set; }

        // the file operations of a client, with the reload service the server has for the primary project; the environment host is never ready when it is said so.
        public WorkspaceFileOperationService FileOperations(MockFileSystem fileSystem, IProjectFileWriter writer, bool hostNeverReady = false)
        {
            var running = Substitute.For<IServerStateProvider>();
            running.State.Returns(ServerState.Running);
            var parsing = Substitute.For<IParsingClientService>();
            parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(new ModuleParser().Parse((Uri)call[0], "Public Sub Foo()\r\nEnd Sub")));
            var host = Substitute.For<IRDCoreClientApp>();
            host.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(call => hostNeverReady ? Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()) : Task.CompletedTask);
            host.PlatformInfo.Returns(new PlatformInitializeResult { Provided = [nameof(ProjectReload)] });
            host.SendRequestAsync<HostProjectReloadParams, HostProjectReloadResult>(Arg.Any<HostProjectReloadParams>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new HostProjectReloadResult { Composed = true }));
            var orchestration = Substitute.For<IPlatformOrchestrationService>();
            orchestration.RuntimeEnvironment.Returns(host);

            var reload = new WorkspaceReloadService(
                running, ProjectFiles, Documents, Workspace, States, parsing, Substitute.For<ISymbolSyncService>(), orchestration, fileSystem.Path,
                Substitute.For<IWorkspaceRefresh>(), NullLogger<WorkspaceReloadService>.Instance,
                Microsoft.Extensions.Options.Options.Create(new RDCore.SDK.Server.Configuration.SdkAppOptions()));
            Reload = reload;
            return new WorkspaceFileOperationService(
                reload, ProjectFiles, fileSystem.Path, fileSystem.File, fileSystem.Directory, () => SupportedLanguages.RDVBA, Projects, writer, Documents, States,
                NullLogger<WorkspaceFileOperationService>.Instance);
        }

        public string[] Names(string project) => [.. Documents.GetProjectDocuments(project).Select(document => document.Name).Order()];
    }

    [TestMethod]
    public async Task AFolderThatOnlyHoldsSourcesAProjectLists_IsNoProject_AndTheFileIsTheProjects()
    {
        var loaded = await new Loaded(Files()).LoadAsync(App, App, Shared);

        Assert.HasCount(1, loaded.Projects.Projects);
        CollectionAssert.AreEqual(new[] { "Main", "Util" }, loaded.Names(App), "..\\Shared\\Util.bas is a module of the project that lists it");
    }

    [TestMethod]
    public async Task AFolderNoProjectListsFilesIn_IsAProjectOfItsOwn()
    {
        var loaded = await new Loaded(Files()).LoadAsync(App, App, Shared, Lib);

        CollectionAssert.AreEqual(new[] { App, Lib }, loaded.Projects.Projects.Select(project => project.Root).ToArray());
        Assert.AreEqual("Lib", loaded.Projects.Projects[1].Project.ProjectInfo.Name);
    }

    [TestMethod]
    public async Task AFileTwoProjectsList_IsOneDocument_AndAModuleOfEach()
    {
        var loaded = await new Loaded(Files()).LoadAsync(App, App, Shared, Lib);

        CollectionAssert.AreEqual(new[] { "Lib", "Util" }, loaded.Names(Lib));
        CollectionAssert.AreEqual(new[] { "Main", "Util" }, loaded.Names(App));
        Assert.IsTrue(loaded.Documents.TryGetDocument(new Uri(Util), out var util));
        Assert.AreEqual(App, util.WorkspaceRoot, "the project that loaded it first is the one its diagnostics come from");
        CollectionAssert.AreEqual(new[] { App, Lib }, util.Projects.ToArray());
        Assert.HasCount(3, loaded.Documents.GetAllDocuments(), "Main, Lib and Util: one document for the file both list");
    }

    // a reload of the primary project's file lets go of a file it no longer lists as the workspace's folders do: a file another project lists stays its module.
    [TestMethod]
    public async Task AFileTwoProjectsList_ThatThePrimaryProjectDrops_StaysAModuleOfTheOther()
    {
        var files = Files();
        var loaded = await new Loaded(files).LoadAsync(App, App, Shared, Lib);
        loaded.FileOperations(files, Substitute.For<IProjectFileWriter>());
        files.AddFile(Path.Combine(App, ProjectFile.FileName), ProjectOf(App, "App", "Main.bas"));

        await loaded.Reload!.ReloadAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "Main" }, loaded.Names(App));
        CollectionAssert.AreEqual(new[] { "Lib", "Util" }, loaded.Names(Lib), "Lib lists Util still");
        Assert.IsTrue(loaded.Documents.TryGetDocument(new Uri(Util), out var util));
        CollectionAssert.AreEqual(new[] { Lib }, util.Projects.ToArray());
    }

    [TestMethod]
    public async Task AFileNoFolderOfTheWorkspaceHolds_IsRefused_AndSaidSo()
    {
        var loaded = await new Loaded(Files()).LoadAsync(App, App);

        CollectionAssert.AreEqual(new[] { "Main" }, loaded.Names(App));
        Assert.AreEqual(new RefusedFile(App, Path.Combine("..", "Shared", "Util.bas")), loaded.Projects.Refused.Single());
    }

    // a .vbp lists any path, as vb6.exe opens it: the project it made lists a file no folder of the workspace holds, and loads it.
    [TestMethod]
    public async Task AFileNoFolderOfTheWorkspaceHolds_IsLoaded_WhenTheProjectIsAnImportOfAVbp()
    {
        var absolute = Path.Combine(Base, "Elsewhere", "Other.bas");
        var files = Files();
        files.AddFile(Path.Combine(App, ProjectFile.FileName),
            ProjectImportedFrom(App, "App", "App.vbp", "Main.bas", Path.Combine("..", "Shared", "Util.bas"), absolute));
        files.AddFile(absolute, new MockFileData("Attribute VB_Name = \"Other\"\r\n"));

        var loaded = await new Loaded(files).LoadAsync(App, App);

        CollectionAssert.AreEqual(new[] { "Main", "Other", "Util" }, loaded.Names(App));
        Assert.IsEmpty(loaded.Projects.Refused);
    }

    [TestMethod]
    public async Task AWorkspaceOfOneFolder_LoadsAsItDid()
    {
        var files = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [Path.Combine(App, ProjectFile.FileName)] = ProjectOf(App, "App", "Main.bas"),
            [Path.Combine(App, "Main.bas")] = new("Attribute VB_Name = \"Main\"\r\n"),
        });

        var loaded = await new Loaded(files).LoadAsync(App, App);

        CollectionAssert.AreEqual(new[] { "Main" }, loaded.Names(App));
        Assert.IsEmpty(loaded.Projects.Refused);
        Assert.AreEqual(App, loaded.Documents.GetAllDocuments().Single().WorkspaceRoot);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task ARename_WhileTheEnvironmentHostIsNeverReady_IsMadeAtOnce_AndWhatTheClientSendsAfterItIsApplied()
    {
        var files = Files();
        var loaded = await new Loaded(files).LoadAsync(App, App);
        var operations = loaded.FileOperations(files, Substitute.For<IProjectFileWriter>(), hostNeverReady: true);
        var from = Path.Combine(App, "Main.bas");
        var to = Path.Combine(App, "Program.bas");
        files.File.Move(from, to);

        // what the language server answers a notification it reads in order with the others: the rename returns without the host.
        var renamed = await operations.RenamedAsync([(new Uri(from), new Uri(to))], CancellationToken.None);

        Assert.IsNotNull(renamed);
        Assert.IsFalse(renamed.Completed.IsCompleted, "the host and the symbols are still to follow");
        CollectionAssert.AreEqual(new[] { "Program" }, loaded.Names(App), "the documents are what the project lists now");

        // the client opens the new path and types in it: the next messages are read.
        loaded.Documents.Open(new Uri(to), "Option Explicit\r\n", 1);
        Assert.AreEqual(DocumentChangeOutcome.Applied, loaded.Documents.Change(new Uri(to), 2, [new TextDocumentContentChangeEvent { Text = "Option Explicit\r\n'typed" }]));

        // the server stops: what waited for the host ends.
        loaded.Reload!.Stop();
        await Assert.ThrowsAsync<OperationCanceledException>(() => renamed.Completed);
    }

    // the client renames a file on disk and says so (workspace/didRenameFiles).
    private static async Task<(Loaded Loaded, IProjectFileWriter Writer)> RenamedAsync(string from, string to)
    {
        var files = Files();
        var loaded = await new Loaded(files).LoadAsync(App, App, Shared, Lib);
        var writer = Substitute.For<IProjectFileWriter>();
        files.File.Move(from, to);

        await loaded.FileOperations(files, writer).RenamedAsync([(new Uri(from), new Uri(to))], CancellationToken.None);

        return (loaded, writer);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "the file")]
    [DataRow(true, DisplayName = "the folder that holds it")]
    public async Task ADeletedSharedFile_IsNoLongerListed_ByAnyProject(bool folder)
    {
        var files = Files();
        var loaded = await new Loaded(files).LoadAsync(App, App, Shared, Lib);
        files.File.Delete(Util);

        await loaded.FileOperations(files, Substitute.For<IProjectFileWriter>()).DeletedAsync([new Uri(folder ? Shared : Util)], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "Main.bas" }, ListedBy(loaded.ProjectFiles.Project), "the primary project");
        CollectionAssert.AreEqual(new[] { "Lib.bas" }, ListedBy(loaded.Projects.Projects.Single(project => project.Root == Lib).Project), "and the other");
        Assert.IsFalse(loaded.Documents.TryGetDocument(new Uri(Util), out _));
    }

    private static string[] ListedBy(ProjectFile project) => [.. project.ProjectInfo.Modules.Select(module => module.RelativeUri.Replace('\\', '/')).Order()];

    [TestMethod]
    public async Task ARenamedModule_OfAnotherProject_IsListedUnderItsNewPath_ByThatProject()
    {
        var (loaded, writer) = await RenamedAsync(Path.Combine(Lib, "Lib.bas"), Path.Combine(Lib, "Library.bas"));

        var lib = loaded.Projects.Projects.Single(project => project.Root == Lib).Project;
        CollectionAssert.AreEqual(new[] { "../Shared/Util.bas", "Library.bas" }, ListedBy(lib));
        await writer.Received(1).SaveAsync(Arg.Is<ProjectFile>(project => project.Uri == Lib && ListedBy(project).Contains("Library.bas")), Arg.Any<CancellationToken>());
        Assert.IsTrue(loaded.Documents.TryGetDocument(new Uri(Path.Combine(Lib, "Library.bas")), out var document), "the document is the one of the new path");
        Assert.AreEqual(Lib, document.WorkspaceRoot, "of the project that lists it, not the primary one");
        CollectionAssert.AreEqual(new[] { Lib }, document.Projects.ToArray());
        Assert.IsFalse(loaded.Documents.TryGetDocument(new Uri(Path.Combine(Lib, "Lib.bas")), out _));
        CollectionAssert.AreEqual(new[] { "Main", "Util" }, loaded.Names(App), "the primary project is as it was");
    }

    [TestMethod]
    public async Task ARenamedSharedFile_IsListedUnderItsNewPath_ByEveryProjectThatListsIt()
    {
        var (loaded, writer) = await RenamedAsync(Util, Path.Combine(Shared, "Tools.bas"));

        CollectionAssert.AreEqual(new[] { "../Shared/Tools.bas", "Main.bas" }, ListedBy(loaded.ProjectFiles.Project), "the primary project");
        CollectionAssert.AreEqual(new[] { "../Shared/Tools.bas", "Lib.bas" }, ListedBy(loaded.Projects.Projects.Single(project => project.Root == Lib).Project), "and the other");
        await writer.Received(1).SaveAsync(Arg.Is<ProjectFile>(project => project.Uri == Lib), Arg.Any<CancellationToken>());
        Assert.IsTrue(loaded.Documents.TryGetDocument(new Uri(Path.Combine(Shared, "Tools.bas")), out var document));
        CollectionAssert.AreEqual(new[] { App, Lib }, document.Projects.ToArray(), "one document, a module of each");
        Assert.IsFalse(loaded.Documents.TryGetDocument(new Uri(Util), out _));
        Assert.IsEmpty(loaded.ProjectFiles.Project.ProjectInfo.Folders, "a file of another folder is in no folder of the project");
    }

    [TestMethod]
    public async Task ARenamedFolder_IsListedUnderItsNewPath_AsTheFolderOfTheOtherProjectAndItsModules()
    {
        var files = Files();
        files.AddFile(Path.Combine(Lib, ProjectFile.FileName), new MockFileData(JsonSerializer.Serialize(new ProjectFile(Lib, new RDCoreProject
        {
            Name = "Lib",
            Modules = [new RDCoreModule { RelativeUri = "Forms/Page.bas" }],
            Folders = ["Forms"],
        }))));
        files.AddFile(Path.Combine(Lib, "Forms", "Page.bas"), new MockFileData("Attribute VB_Name = \"Page\"\r\n"));
        var loaded = await new Loaded(files).LoadAsync(App, App, Shared, Lib);
        var writer = Substitute.For<IProjectFileWriter>();
        files.Directory.Move(Path.Combine(Lib, "Forms"), Path.Combine(Lib, "Views"));

        await loaded.FileOperations(files, writer).RenamedAsync([(new Uri(Path.Combine(Lib, "Forms")), new Uri(Path.Combine(Lib, "Views")))], CancellationToken.None);

        var lib = loaded.Projects.Projects.Single(project => project.Root == Lib).Project.ProjectInfo;
        CollectionAssert.AreEqual(new[] { "Views/Page.bas" }, lib.Modules.Select(module => module.RelativeUri).ToArray());
        CollectionAssert.AreEqual(new[] { "Views" }, lib.Folders, "the folder is no longer listed under its old name");
        Assert.IsTrue(loaded.Documents.TryGetDocument(new Uri(Path.Combine(Lib, "Views", "Page.bas")), out _));
    }

    [TestMethod]
    public async Task AModuleRenamedToWhatIsNoSourceFile_IsNoLongerAModuleOfTheOtherProject()
    {
        var (loaded, _) = await RenamedAsync(Path.Combine(Lib, "Lib.bas"), Path.Combine(Lib, "Lib.txt"));

        CollectionAssert.AreEqual(new[] { "../Shared/Util.bas" }, ListedBy(loaded.Projects.Projects.Single(project => project.Root == Lib).Project));
        Assert.IsFalse(loaded.Documents.TryGetDocument(new Uri(Path.Combine(Lib, "Lib.bas")), out _));
        Assert.IsFalse(loaded.Documents.TryGetDocument(new Uri(Path.Combine(Lib, "Lib.txt")), out _));
    }

    [TestMethod]
    public async Task ADocumentTheClientHasOpen_IsMovedWithItsUnsavedTextItsVersionAndThatItIsOpen()
    {
        var files = Files();
        var loaded = await new Loaded(files).LoadAsync(App, App, Shared, Lib);
        var from = Path.Combine(Lib, "Lib.bas");
        var to = Path.Combine(Lib, "Library.bas");
        loaded.Documents.Open(new Uri(from), "Attribute VB_Name = \"Lib\"\r\n", 7);
        loaded.Documents.Change(new Uri(from), 8, [new TextDocumentContentChangeEvent { Text = "Attribute VB_Name = \"Lib\"\r\n' unsaved\r\n" }]);
        files.File.Move(from, to);

        await loaded.FileOperations(files, Substitute.For<IProjectFileWriter>()).RenamedAsync([(new Uri(from), new Uri(to))], CancellationToken.None);

        Assert.IsTrue(loaded.Documents.TryGetDocument(new Uri(to), out var moved));
        StringAssert.Contains(moved.Text, "unsaved", "not read again from disk");
        Assert.AreEqual(8, moved.Version, "the client's version: opened at 7, and changed once");
        Assert.IsTrue(moved.IsDirty, "and the moved document says so");
        CollectionAssert.AreEqual(new[] { Lib }, moved.Projects.ToArray());
        Assert.IsInstanceOfType<OpenedDocumentState>(loaded.States.GetCurrentState(new TextDocumentIdentifier(new Uri(to))));
        Assert.IsFalse(loaded.Documents.TryGetDocument(new Uri(from), out _), "and the old path is no document");
    }

    [TestMethod]
    public async Task ADocumentTheClientOpenedAtTheNewPathBeforeItSaidTheFileWasRenamed_KeepsItsTextItsVersionAndThatItIsOpen()
    {
        // a client closes the old path and opens the new one, and then says the rename.
        var files = Files();
        var loaded = await new Loaded(files).LoadAsync(App, App, Shared, Lib);
        var from = Path.Combine(Lib, "Lib.bas");
        var to = Path.Combine(Lib, "Library.bas");
        files.File.Move(from, to);
        loaded.States.Track(new TextDocumentIdentifier(new Uri(to)));
        loaded.Documents.Open(new Uri(to), "Attribute VB_Name = \"Lib\"\r\n", 3);
        loaded.Documents.Change(new Uri(to), 4, [new TextDocumentContentChangeEvent { Text = "Attribute VB_Name = \"Lib\"\r\n' typed since\r\n" }]);

        await loaded.FileOperations(files, Substitute.For<IProjectFileWriter>()).RenamedAsync([(new Uri(from), new Uri(to))], CancellationToken.None);

        Assert.IsTrue(loaded.Documents.TryGetDocument(new Uri(to), out var document));
        StringAssert.Contains(document.Text, "typed since");
        Assert.AreEqual(4, document.Version);
        Assert.IsInstanceOfType<OpenedDocumentState>(loaded.States.GetCurrentState(new TextDocumentIdentifier(new Uri(to))));
        CollectionAssert.Contains(document.Projects.ToArray(), Lib);
        Assert.IsTrue(document.IsDirty, "what the client typed is not on disk");
        Assert.IsFalse(loaded.Documents.TryGetDocument(new Uri(from), out _), "and the old path is no document");
    }

    [TestMethod]
    public async Task ASharedFileOpenWithUnsavedText_KeepsItsTextWhenItIsRenamed_ThoughTheNewPathWasReadFromDiskFirst()
    {
        // the primary project's reload cannot remove the open document at the old path and reads the new one from disk; the other project's rename then reaches the new path.
        var files = Files();
        var loaded = await new Loaded(files).LoadAsync(App, App, Shared, Lib);
        var to = Path.Combine(Shared, "Tools.bas");
        loaded.Documents.Open(new Uri(Util), "Attribute VB_Name = \"Util\"\r\n", 5);
        loaded.Documents.Change(new Uri(Util), 6, [new TextDocumentContentChangeEvent { Text = "Attribute VB_Name = \"Util\"\r\n' unsaved\r\n" }]);
        files.File.Move(Util, to);

        await loaded.FileOperations(files, Substitute.For<IProjectFileWriter>()).RenamedAsync([(new Uri(Util), new Uri(to))], CancellationToken.None);

        Assert.IsTrue(loaded.Documents.TryGetDocument(new Uri(to), out var document));
        StringAssert.Contains(document.Text, "unsaved", "not the text that was on disk");
        Assert.AreEqual(6, document.Version);
        Assert.IsTrue(document.IsDirty);
        Assert.IsInstanceOfType<OpenedDocumentState>(loaded.States.GetCurrentState(new TextDocumentIdentifier(new Uri(to))));
        CollectionAssert.AreEqual(new[] { App, Lib }, document.Projects.ToArray());
        Assert.IsFalse(loaded.Documents.TryGetDocument(new Uri(Util), out _));
    }

    [TestMethod]
    public async Task AnOpenModuleRenamedToWhatIsNoSourceFile_IsNoModuleOfTheOtherProject()
    {
        var files = Files();
        var loaded = await new Loaded(files).LoadAsync(App, App, Shared, Lib);
        var from = Path.Combine(Lib, "Lib.bas");
        var to = Path.Combine(Lib, "Lib.txt");
        loaded.Documents.Open(new Uri(from), "Attribute VB_Name = \"Lib\"\r\n", 2);
        files.File.Move(from, to);

        await loaded.FileOperations(files, Substitute.For<IProjectFileWriter>()).RenamedAsync([(new Uri(from), new Uri(to))], CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "Util" }, loaded.Names(Lib), "the project does not list it, so it is none of its modules, open or not");
    }

    [TestMethod]
    public async Task AFolderGivenOnlyAsTheRoot_IsTheFirstFolder_AndAProject()
    {
        var files = Files();

        var loaded = await new Loaded(files).LoadAsync(App, Shared);

        CollectionAssert.AreEqual(new[] { WorkspaceFolderRole.Project, WorkspaceFolderRole.Source }, loaded.Projects.Roles().Select(entry => entry.Role).ToArray());
        CollectionAssert.AreEqual(new[] { App }, loaded.Projects.Projects.Select(project => project.Root).ToArray());
    }

    [TestMethod]
    public async Task TwoRenamesThatArriveTogether_AreMadeInOrder_EachFromTheProjectTheOneBeforeMade()
    {
        var files = Files();
        var loaded = await new Loaded(files).LoadAsync(App, App, Shared, Lib);
        var writer = Substitute.For<IProjectFileWriter>();
        var sut = loaded.FileOperations(files, writer);
        var first = Path.Combine(Lib, "Library.bas");
        var second = Path.Combine(Lib, "Lib2.bas");
        files.File.Move(Path.Combine(Lib, "Lib.bas"), second);

        var one = sut.RenamedAsync([(new Uri(Path.Combine(Lib, "Lib.bas")), new Uri(first))], CancellationToken.None);
        var two = sut.RenamedAsync([(new Uri(first), new Uri(second))], CancellationToken.None);
        await Task.WhenAll(one, two);

        CollectionAssert.AreEqual(new[] { "../Shared/Util.bas", "Lib2.bas" }, ListedBy(loaded.Projects.Projects.Single(project => project.Root == Lib).Project));
    }

    [TestMethod]
    public async Task AFolderWithAProjectOfItsOwn_StaysAProject_AndTheFileAProjectListsInItIsAModuleOfBoth()
    {
        var files = Files();
        files.AddFile(Path.Combine(Shared, ProjectFile.FileName), ProjectOf(Shared, "Shared", "Util.bas"));

        var loaded = await new Loaded(files).LoadAsync(App, App, Shared);

        CollectionAssert.AreEqual(new[] { WorkspaceFolderRole.Project, WorkspaceFolderRole.Project }, loaded.Projects.Roles().Select(entry => entry.Role).ToArray());
        CollectionAssert.AreEqual(new[] { App, Shared }, loaded.Projects.Projects.Select(project => project.Root).ToArray());
        CollectionAssert.AreEqual(new[] { "Main", "Util" }, loaded.Names(App));
        CollectionAssert.AreEqual(new[] { "Util" }, loaded.Names(Shared));
        Assert.IsTrue(loaded.Documents.TryGetDocument(new Uri(Util), out var util));
        CollectionAssert.AreEqual(new[] { App, Shared }, util.Projects.ToArray(), "one document, bound into each project that lists it");
        Assert.AreEqual(App, util.WorkspaceRoot, "with its diagnostics from the first project that loaded it");
    }

    [TestMethod]
    public async Task TwoImportedProjectsThatShareAModule_AreBothProjects_AndTheModuleIsInBoth()
    {
        var files = Files();
        files.AddFile(Path.Combine(App, ProjectFile.FileName), ProjectImportedFrom(App, "App", "App.vbp", "Main.bas", Path.Combine("..", "Shared", "Util.bas")));
        files.AddFile(Path.Combine(Lib, ProjectFile.FileName), ProjectImportedFrom(Lib, "Lib", "Lib.vbp", "Lib.bas", Path.Combine("..", "Shared", "Util.bas")));

        var loaded = await new Loaded(files).LoadAsync(App, App, Lib, Shared);

        Assert.IsTrue(loaded.Projects.Projects.All(project => project.Project.ProjectInfo.IsImported));
        CollectionAssert.AreEqual(
            new[] { WorkspaceFolderRole.Project, WorkspaceFolderRole.Project, WorkspaceFolderRole.Source }, loaded.Projects.Roles().Select(entry => entry.Role).ToArray());
        CollectionAssert.AreEqual(new[] { "Main", "Util" }, loaded.Names(App));
        CollectionAssert.AreEqual(new[] { "Lib", "Util" }, loaded.Names(Lib));
    }

    [TestMethod]
    public async Task AVbpBesideANativeProject_WithoutTheField_IsNotAnImport()
    {
        var files = Files();
        files.AddFile(Path.Combine(Lib, "Lib.vbp"), new MockFileData("Type=Exe\r\n"));
        files.AddFile(Path.Combine(App, ProjectFile.FileName), ProjectImportedFrom(App, "App", "App.vbp", "Main.bas"));

        var loaded = await new Loaded(files).LoadAsync(App, App, Lib);

        Assert.IsTrue(loaded.Projects.Projects[0].Project.ProjectInfo.IsImported, "the import recorded its .vbp");
        Assert.IsFalse(loaded.Projects.Projects[1].Project.ProjectInfo.IsImported, "a .vbp beside a .rdproj that does not record it is not an import");
    }

    [TestMethod]
    public async Task TheFirstFolder_IsAlwaysAProject()
    {
        var loaded = await new Loaded(Files()).LoadAsync(App, App, Shared, Lib);

        var roles = loaded.Projects.Roles().Select(entry => entry.Role).ToArray();

        CollectionAssert.AreEqual(new[] { WorkspaceFolderRole.Project, WorkspaceFolderRole.Source, WorkspaceFolderRole.Project }, roles);
    }

    // RD-VBAL §2.2.2: a client opened on the app of a .rdworkspace that lists its library first gives the app as the root, and the folders in the
    // file's order: both are projects, and the app is the primary one.
    [TestMethod]
    public async Task AWorkspaceFilesLibraryListedFirst_IsAProject_AndTheAppTheClientOpenedIsThePrimary()
    {
        var files = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [Path.Combine(Base, WorkspaceFile.FileName)] = new("""{ "Folders": [ "Lib", "App" ] }"""),
            [Path.Combine(App, ProjectFile.FileName)] = ProjectOf(App, "App", "Main.bas"),
            [Path.Combine(App, "Main.bas")] = new("Attribute VB_Name = \"Main\"\r\n"),
            [Path.Combine(Lib, ProjectFile.FileName)] = ProjectOf(Lib, "Lib", "Lib.bas"),
            [Path.Combine(Lib, "Lib.bas")] = new("Attribute VB_Name = \"Lib\"\r\n"),
        });
        var workspace = WorkspaceFolderList.Read(files, App)!;
        Assert.AreEqual(App, workspace.Primary?.Path, "the client gives the folder it opened as the root");

        var loaded = await new Loaded(files).LoadAsync(workspace.Primary!.Path, [.. workspace.Folders.Select(folder => folder.Path)]);

        CollectionAssert.AreEquivalent(new[] { App, Lib }, loaded.Projects.Projects.Select(project => project.Root).ToArray());
        Assert.AreEqual(App, loaded.Projects.Projects[0].Root, "the primary project is the app");
        CollectionAssert.AreEqual(new[] { "Lib" }, loaded.Names(Lib));
        CollectionAssert.AreEqual(new[] { "Main" }, loaded.Names(App));
    }

    // RD-VBAL §2.2.2: an entry of a .rdworkspace's folders that is not loaded is named by a diagnostic, published against the .rdworkspace.
    [TestMethod]
    [Ignore("RDC31002 WorkspaceFolderRefused is reserved and not implemented: "
        + "the language server does not read the .rdworkspace, and the client logs a refused entry as a warning")]
    public async Task AnEntryTheWorkspaceFileRefuses_IsADiagnosticOfTheWorkspaceFile()
    {
        var files = Files();
        files.AddFile(Path.Combine(Base, WorkspaceFile.FileName), new MockFileData("""{ "Folders": [ "App", "../Shared" ] }"""));

        await new Loaded(files).LoadAsync(App, App);

        Assert.IsTrue(Enum.TryParse<RDCore.Diagnostics.RDCoreDiagnosticId>("WorkspaceFolderRefused", out var id), "RDC31002 is a diagnostic of the platform");
        Assert.AreEqual(31002, (int)id);
    }
}
