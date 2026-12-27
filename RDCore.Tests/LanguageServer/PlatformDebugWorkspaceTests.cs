using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services.States;
using RDCore.SDK.Workspace;
using RDCore.SDK.Platform.Components;
using RDCore.Tests.Cli;
using System.IO.Abstractions.TestingHelpers;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// What a debug adapter's workspace says of what is saved, as the program that waits is asked to go on: a file that can't be read, a module the host could not
/// load, and a module named otherwise by its source are each why the program can't, on the files of a folder as they are on disk.
/// </summary>
[TestClass]
public sealed class PlatformDebugWorkspaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rdcore-debug-workspace", Guid.NewGuid().ToString("N"));
    private readonly string _file;
    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly IParsingClientService _parsing = Substitute.For<IParsingClientService>();
    private readonly ISymbolSyncService _symbols = Substitute.For<ISymbolSyncService>();
    private readonly IWorkspaceReloadService _reload = Substitute.For<IWorkspaceReloadService>();
    private readonly IReferencedLibraryService _libraries = Substitute.For<IReferencedLibraryService>();
    private readonly IReferencedProjectService _referenced = Substitute.For<IReferencedProjectService>();
    private readonly IPlatformOrchestrationService _orchestration = Substitute.For<IPlatformOrchestrationService>();
    private readonly WorkspaceSettled _settled = new();
    private readonly IRDCoreClientApp _host = Substitute.For<IRDCoreClientApp>();

    // the name the module's source gives it, as it is parsed now.
    private string _declaredName = "Prog";

    // whether the text of the module, as it is now, has a parse: the parser gives none when it can't answer.
    private bool _parsed = true;

    // the documents of the workspace: what the project lists, on disk or not, and what another project lists.
    private readonly List<WorkspaceDocument> _listed = [];

    public PlatformDebugWorkspaceTests()
    {
        Directory.CreateDirectory(_root);
        _file = Path.Combine(_root, "Prog.bas");
        File.WriteAllText(_file, "Attribute VB_Name = \"Prog\"\r\nPublic Sub Main()\r\nEnd Sub\r\n");

        _listed.Add(new WorkspaceDocument("Prog.bas", _root, File.ReadAllText(_file)));
        _documents.GetAllDocuments().Returns(_ => [.. _listed]);
        _documents.WorkspaceRoot.Returns(_root);
        _parsing.TryGetCached(Arg.Any<Uri>(), out Arg.Any<ModuleParseResult>()).Returns(call =>
        {
            call[1] = Parse((Uri)call[0]);
            return true;
        });
        // a parse is of the version of the document it was made of: the text a load gave the document is parsed as the load makes it.
        _parsing.TryGetCached(Arg.Any<Uri>(), Arg.Any<int>(), out Arg.Any<ModuleParseResult>()).Returns(call =>
        {
            call[2] = Parse((Uri)call[0]);
            return _parsed && _listed.Any(document => document.Id.Uri.ToUri() == (Uri)call[0] && document.Version == (int)call[1]);
        });
        _symbols.Unsynced.Returns(new Dictionary<string, string>());
        _reload.ReloadFilesAsync(Arg.Any<IReadOnlyList<Uri>>(), Arg.Any<CancellationToken>()).Returns(WorkspaceReloadResult.Unchanged);
        _reload.WhenIdleAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        _referenced.ProjectsReferencedAtAnyDepth(Arg.Any<string>()).Returns([]);
        _libraries.Libraries.Returns(RDCore.SDK.Runtime.Libraries.ReferencedLibraries.None);

        // the components are up, and are not lost.
        foreach (var component in new[] { _host, Substitute.For<IRDCoreClientApp>() })
        {
            component.WaitForTerminalAsync().Returns(new TaskCompletionSource().Task);
        }

        _orchestration.RuntimeEnvironment.Returns(_host);
        _host.SendRequestAsync<HostExecuteParams, ExecuteResult>(Arg.Any<HostExecuteParams>(), Arg.Any<CancellationToken>())
            .Returns(new ExecuteResult { Outcome = ExecutionOutcome.Suspended });
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // what a test left open is the system's to clean.
        }
    }

    // the source of a document a test gives one, as it is parsed in a workspace that allows blocks in a module file; any other is the module the test
    // names, with a Sub Main.
    private readonly Dictionary<Uri, string> _sources = [];

    private ModuleParseResult Parse(Uri uri) => FileLevelStatementsOn.Parser()
        .Parse(uri, _sources.TryGetValue(uri, out var source) ? source : $"Attribute VB_Name = \"{_declaredName}\"\r\nPublic Sub Main()\r\nEnd Sub\r\n");

    // a document of the workspace, listed with the source it is parsed as.
    private void List(string name, string folder, string body, string header = "")
    {
        var source = $"{header}Attribute VB_Name = \"{name}\"\r\n{body}";
        var document = new WorkspaceDocument(name + (header.Length > 0 ? ".cls" : ".bas"), folder, source);
        _listed.Add(document);
        _sources[document.Id.Uri.ToUri()] = source;
    }

    // which header of a #If block is live is the host's to say, with the project's constants: the workspace asks it about the program's modules, of every kind,
    // and about no other project's.
    [TestMethod]
    [DataRow(null, DisplayName = "where a run starts")]
    [DataRow("Start", DisplayName = "an entry point the launch names")]
    public async Task TheEntryPoint_IsWhatTheHostSays_OfTheModulesOfTheProgram(string? named)
    {
        const string ClassHeader = "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\n";
        const string SubStart = "Public Sub Start()\r\nEnd Sub\r\n";
        var other = Path.Combine(Path.GetTempPath(), "rdcore-debug-workspace", Guid.NewGuid().ToString("N"));
        List("Zeta", _root, SubStart);
        List("Klass", _root, SubStart, ClassHeader);
        List("Library", other, SubStart);
        HostEntryPointsParams? asked = null;
        var answer = new HostEntryPointsResult { Module = "Zeta", EntryPoint = "Start" };
        _host.SendRequestAsync<HostEntryPointsParams, HostEntryPointsResult>(Arg.Do<HostEntryPointsParams>(request => asked = request), Arg.Any<CancellationToken>())
            .Returns(answer);

        var found = await (await OpenedAsync()).EntryPointAsync(named, CancellationToken.None);

        Assert.AreEqual(answer, found);
        Assert.IsNotNull(asked, "the host was not asked");
        Assert.AreEqual(named, asked.EntryPoint);
        CollectionAssert.AreEquivalent(new[] { "Klass", "Prog", "Zeta" }, asked.Modules);
    }

    [TestMethod]
    public async Task TheEntryPoint_IsNotFound_BeforeTheWorkspaceIsOpen()
    {
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = _root } });
        var workspace = Workspace(Substitute.For<IWorkspaceService>(), new System.IO.Abstractions.FileSystem(), options);

        Assert.AreEqual(ProgramEntryPointRefusal.NotFound, (await workspace.EntryPointAsync(null, CancellationToken.None)).Refusal);
        _ = _host.DidNotReceive().SendRequestAsync<HostEntryPointsParams, HostEntryPointsResult>(Arg.Any<HostEntryPointsParams>(), Arg.Any<CancellationToken>());
    }

    // a debug adapter's client names no language: the project file's is taken, as a language server takes it, and the host is started with it - a project
    // imported from a .vbp runs as Visual Basic 6.0, with the VB library, and any other as the server's own.
    [TestMethod]
    [DataRow("NavalBattle.vbp", "vb6", DisplayName = "a project imported from a .vbp, with no language set, is VB6 as the host is started")]
    [DataRow(null, "vba", DisplayName = "a project that was not imported stays RD-VBA")]
    public async Task TheLanguageTheHostIsStartedWith_IsTheProjectFiles(string? sourceProject, string expected)
    {
        var (fs, options) = Imported(sourceProject);
        string? started = null;
        _host.When(host => host.RunAsync(Arg.Any<IServiceProvider>(), Arg.Any<string[]>())).Do(_ => started = options.Value.Workspace.Language);
        var workspace = Workspace(WorkspaceLanguageTests.Service(fs, () => options.Value.Workspace.SupportedLanguage), fs, options);

        await workspace.OpenAsync(CancellationToken.None);

        Assert.AreEqual(expected, started, "the language the host was started with");
    }

    // what the components wait for before they are initialized (WorkspaceSettled) is settled once the workspace is loaded, before they are started: the
    // language the project file says is the workspace's by then, and the components are initialized in it.
    [TestMethod]
    public async Task WhatTheComponentsWaitFor_IsSettled_InTheProjectFilesLanguage_BeforeTheyAreStarted()
    {
        var (fs, options) = Imported("NavalBattle.vbp");
        var waited = _settled.WaitAsync(CancellationToken.None);
        string? settledIn = null;
        _host.When(host => host.RunAsync(Arg.Any<IServiceProvider>(), Arg.Any<string[]>()))
            .Do(_ => settledIn = waited.IsCompletedSuccessfully ? options.Value.Workspace.Language : null);
        var workspace = Workspace(WorkspaceLanguageTests.Service(fs, () => options.Value.Workspace.SupportedLanguage), fs, options);

        await workspace.OpenAsync(CancellationToken.None);

        Assert.AreEqual("vb6", settledIn);
    }

    // a workspace that cannot be opened settles nothing, and nothing waits for it: a component started on it is not initialized with what was never settled.
    [TestMethod]
    public async Task AWorkspaceThatCannotBeOpened_SettlesNothing()
    {
        var (fs, options) = Imported(null);
        var service = Substitute.For<IWorkspaceService>();
        service.LoadAsync(default!, default!, default, default, default).ReturnsForAnyArgs(Task.FromException(new IOException("the disk is gone")));
        var workspace = Workspace(service, fs, options);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => workspace.OpenAsync(CancellationToken.None));

        Assert.IsTrue(_settled.WaitAsync(CancellationToken.None).IsCanceled);
    }

    // a project of one module, imported from a .vbp or not, and the options of a debug adapter opened on its folder.
    private static (System.IO.Abstractions.TestingHelpers.MockFileSystem Files, IOptions<SdkAppOptions> Options) Imported(string? sourceProject)
    {
        var root = Path.Combine(Path.GetTempPath(), "rdcore-debug-language");
        var fs = new System.IO.Abstractions.TestingHelpers.MockFileSystem(new Dictionary<string, System.IO.Abstractions.TestingHelpers.MockFileData>
        {
            [Path.Combine(root, ProjectFile.FileName)] = new(System.Text.Json.JsonSerializer.Serialize(new ProjectFile(root, new RDCoreProject
            {
                Name = "NavalBattle",
                SourceProject = sourceProject,
                Modules = [new RDCoreModule { RelativeUri = "Module1.bas" }],
            }))),
            [Path.Combine(root, "Module1.bas")] = new("Attribute VB_Name = \"Module1\"\r\n"),
        });
        return (fs, Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = root } }));
    }

    // the debug adapter's workspace over the test's components, and its programs over the same.
    private PlatformDebugWorkspace Workspace(IWorkspaceService workspace, System.IO.Abstractions.IFileSystem fileSystem, IOptions<SdkAppOptions> options)
    {
        var services = Substitute.For<IServiceProvider>();
        return new PlatformDebugWorkspace(services, Substitute.For<IServerStateProvider>(), _orchestration, workspace, _parsing, _symbols,
            new WorkspacePrograms(services, _orchestration, _documents, _parsing, _symbols, _reload, fileSystem, options, _libraries, _referenced),
            options, _settled, fileSystem, TestProjectFileLoader.Of(fileSystem), NullLogger<PlatformDebugWorkspace>.Instance);
    }

    // ---- a program of several projects ----

    private static readonly string AppFolder = Path.Combine(ReferencedProjectRunTests.Root, "App");

    // what a debug adapter opened on the App folder of a workspace loads: the projects and their documents, by the services a language server loads them with.
    private async Task<(WorkspaceProjects Projects, WorkspaceDocumentService Documents)> LoadedByALaunchAsync(MockFileSystem files)
    {
        var state = Substitute.For<IServerStateProvider>();
        state.State.Returns(ServerState.Initializing);
        var loader = TestProjectFileLoader.Of(files);
        var states = new DocumentStateProvider(NullLogger<DocumentStateProvider>.Instance);
        var documents = new WorkspaceDocumentService(states, NullLogger<WorkspaceDocumentService>.Instance, files.Path, files.File);
        var projectFiles = new ProjectFileService(NullLogger<ProjectFileService>.Instance, files.Path, files.File, loader, () => SupportedLanguages.RDVBA);
        var projects = new WorkspaceProjects(projectFiles, files);
        var service = new WorkspaceService(state, NullLogger<WorkspaceService>.Instance, files.Path, files.File, projectFiles, documents, states,
            () => SupportedLanguages.RDVBA, projects, loader);

        await Workspace(service, files, Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = AppFolder } }))
            .OpenAsync(CancellationToken.None);
        return (projects, documents);
    }

    private static string[] NamesOf(WorkspaceProjects projects) => [.. projects.Projects.Select(project => project.Project.ProjectInfo.Name)];

    // RD-VBAL §2.2.3.2: a launch runs what rdc run does: the project, and those it references at any depth, each once. A project the workspace lists and the
    // program does not reference is not loaded, and one that cannot be read is no reason to refuse the launch.
    [TestMethod]
    [DataRow(false, DisplayName = "a chain of references")]
    [DataRow(true, DisplayName = "references that close a circle")]
    public async Task ALaunch_LoadsTheProjectsTheProgramReferences_AtAnyDepth_AndNoOther(bool circle)
    {
        var files = new MockFileSystem();
        ReferencedProjectRunTests.WriteWorkspace(files, ReferencedProjectRunTests.Root, ["Other", "App", "Lib", "Base"],
            ("App", "App", ["Lib"], [("Main.bas", string.Empty)]),
            ("Lib", "Lib", ["Base"], [("Greetings.bas", string.Empty)]),
            ("Base", "Base", circle ? ["App"] : [], [("Counting.bas", string.Empty)]),
            ("Other", "Other", [], []));
        files.File.WriteAllText(Path.Combine(ReferencedProjectRunTests.Root, "Other", ProjectFile.FileName), "no project");

        var (projects, _) = await LoadedByALaunchAsync(files);

        CollectionAssert.AreEqual(new[] { "App", "Lib", "Base" }, NamesOf(projects));
    }

    [TestMethod]
    public async Task ALaunch_OfAProjectWithAReferenceNoProjectHas_IsRefused_NamingTheReference()
    {
        var files = new MockFileSystem();
        ReferencedProjectRunTests.WriteWorkspace(files, ReferencedProjectRunTests.Root, ["App"], ("App", "App", ["Lib"], [("Main.bas", string.Empty)]));

        var refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => LoadedByALaunchAsync(files));

        StringAssert.Contains(refused.Message, "Lib");
    }

    // a file a project of the program lists in another folder of the workspace is the project's, and the folder is no project: here one the program's own project
    // lists, and one a project it references lists.
    [TestMethod]
    public async Task ALaunch_LoadsTheFilesTheProgramsProjectsList_InOtherFoldersOfTheWorkspace()
    {
        var files = new MockFileSystem();
        foreach (var folder in new[] { "Shared", "Common" })
        {
            files.Directory.CreateDirectory(Path.Combine(ReferencedProjectRunTests.Root, folder));
        }

        ReferencedProjectRunTests.WriteWorkspace(files, ReferencedProjectRunTests.Root, ["Shared", "Common", "App", "Lib"],
            ("App", "App", ["Lib"], [("Main.bas", string.Empty), ("../Shared/Util.bas", string.Empty)]),
            ("Lib", "Lib", [], [("Greetings.bas", string.Empty), ("../Common/Words.bas", string.Empty)]));

        var (projects, documents) = await LoadedByALaunchAsync(files);

        CollectionAssert.AreEqual(new[] { "App", "Lib" }, NamesOf(projects));
        Assert.IsEmpty(projects.Refused);
        CollectionAssert.AreEquivalent(new[] { "Main", "Util", "Greetings", "Words" }, documents.GetAllDocuments().Select(document => document.Name).ToArray());
    }

    // a module of the program and one of a project it references may have one name: the program starts in its own.
    [TestMethod]
    [DataRow(false, DisplayName = "a file's module")]
    [DataRow(true, DisplayName = "a block's module")]
    public async Task AModuleNamedAsOneOfAReferencedProject_IsTheOneTheProgramStartsIn(bool block)
    {
        var library = Path.Combine(_root, "..", "Lib");
        if (block)
        {
            WriteBlocks("Module1");
            List("Module1", library, "Public Sub Unwanted()\r\nEnd Sub\r\n");
            _listed.Reverse();
        }
        else
        {
            List("Module1", _root, "Public Sub Start()\r\nEnd Sub\r\n");
            List("Module1", library, "Public Sub Unwanted()\r\nEnd Sub\r\n");
        }

        HostExecuteParams? sent = null;
        _host.SendRequestAsync<HostExecuteParams, ExecuteResult>(Arg.Do<HostExecuteParams>(request => sent = request), Arg.Any<CancellationToken>())
            .Returns(new ExecuteResult { Outcome = ExecutionOutcome.Suspended });
        var workspace = await OpenedAsync();

        _ = await workspace.StartAsync("Module1", "Start", CancellationToken.None);

        Assert.IsNotNull(sent, "the host was not asked to run it");
        var procedures = PlatformJson.Deserialize<HostExecutePayload>(sent.Json).ParseResult.SyntaxTree!.Children
            .OfType<SDK.Model.AST.Declarations.MemberDeclarationNode>().Select(member => member.Name);
        CollectionAssert.AreEqual(new[] { "Start" }, procedures.ToArray());
    }

    // the code of a referenced project has breakpoints, and is not where the program starts, whether a launch names its file or its module.
    [TestMethod]
    public async Task AFileOfAReferencedProject_IsKnown_AndIsNotWhereTheProgramStarts()
    {
        List("Greetings", Path.Combine(_root, "..", "Lib"), "Public Sub Start()\r\nEnd Sub\r\n");
        var workspace = await OpenedAsync();

        Assert.IsTrue(workspace.TryGetPath("Greetings", out var path));
        Assert.IsTrue(workspace.TryGetFile(path, out _), "no breakpoint can be set in it");
        Assert.AreEqual(DebuggerMessages.FileNotInWorkspace, await workspace.OpenProgramFileAsync(path, CancellationToken.None));
        Assert.AreEqual(ExecutionOutcome.NotFound, (await workspace.StartAsync("Greetings", "Start", CancellationToken.None)).Outcome);
    }

    private const string LibForm = "Attribute VB_Name = \"Form1\"\r\nPublic Sub Go()\r\nEnd Sub\r\n";

    // a program that waits, launched on App, which references Lib and not Other: each has a file of its own, Lib a form and its designer file, and a file of the
    // Shared folder.
    private async Task<(PlatformDebugWorkspace Workspace, MockFileSystem Files)> WaitingWithAReferencedProjectAsync()
    {
        var root = ReferencedProjectRunTests.Root;
        var files = new MockFileSystem();
        _listed.Clear();
        foreach (var (project, path, companion) in new[]
        {
            ("App", "Main.bas", null), ("Lib", "Greetings.bas", null), ("Lib", "Form1.rdform", "Form1.xaml"),
            ("Lib", Path.Combine("..", "Shared", "Words.bas"), null), ("Other", "Unused.bas", null),
        })
        {
            var folder = Path.Combine(root, project);
            var document = new WorkspaceDocument(path, folder, LibForm) { Companion = companion is null ? default : "<Form/>"u8.ToArray() };
            files.AddFile(document.Id.Uri.GetFileSystemPath(), new MockFileData(LibForm));
            if (companion is not null)
            {
                files.AddFile(Path.Combine(folder, companion), new MockFileData("<Form/>"));
            }

            _listed.Add(document);
        }

        _documents.WorkspaceRoot.Returns(AppFolder);
        var lib = Path.Combine(root, "Lib");
        _referenced.ProjectsReferencedAtAnyDepth(AppFolder).Returns(
            [new ReferencedProject(new WorkspaceProject(lib, new ProjectFile(lib, new RDCoreProject { Name = "Lib" })), "Lib", 1)]);
        var workspace = Workspace(Substitute.For<IWorkspaceService>(), files,
            Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = AppFolder } }));
        await workspace.OpenAsync(CancellationToken.None);
        _ = await workspace.StartAsync("Prog", "Main", CancellationToken.None);
        return (workspace, files);
    }

    private static string FileOf(params string[] path) => Path.GetFullPath(Path.Combine([ReferencedProjectRunTests.Root, .. path]));

    // the files of a project the program references are loaded as it is launched, and not again: going on with their old code is refused, until the file is as
    // it was. Nothing is loaded meanwhile.
    [TestMethod]
    [DataRow("Lib", "Greetings.bas", DisplayName = "a file of its folder")]
    [DataRow("Lib", "Form1.xaml", DisplayName = "a form's designer file")]
    [DataRow("Shared", "Words.bas", DisplayName = "a file it lists in another folder")]
    public async Task AnEditOfAProjectTheProgramReferences_IsWhyItCantGoOn_UntilItIsAsItWas(string folder, string name)
    {
        var (workspace, files) = await WaitingWithAReferencedProjectAsync();
        var file = FileOf(folder, name);
        var loaded = files.File.ReadAllText(file);
        files.File.WriteAllText(file, loaded + " ");

        var refused = await workspace.ReloadChangedAsync(CancellationToken.None);
        var refusedAgain = await workspace.ReloadChangedAsync(CancellationToken.None);
        await _reload.DidNotReceiveWithAnyArgs().ReloadFilesAsync(default!, default);
        files.File.WriteAllText(file, loaded);

        Assert.AreEqual(string.Format(DebuggerMessages.ResumeRefusedForReferencedProject, "Lib"), refused);
        Assert.AreEqual(refused, refusedAgain);
        Assert.IsNull(await workspace.ReloadChangedAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task AFileOfAReferencedProject_DeletedWhileTheProgramWaits_IsWhyItCantGoOn()
    {
        var (workspace, files) = await WaitingWithAReferencedProjectAsync();
        files.File.Delete(FileOf("Lib", "Greetings.bas"));

        StringAssert.Contains(await workspace.ReloadChangedAsync(CancellationToken.None), "Greetings.bas");
    }

    // what is no edit of a project the program references is gone on with, and the program's own files are loaded as ever.
    [TestMethod]
    [DataRow(null, null, DisplayName = "nothing is edited")]
    [DataRow("App", "Main.bas", DisplayName = "a file of the program")]
    [DataRow("Other", "Unused.bas", DisplayName = "a file of a project it does not reference")]
    public async Task AnEditOfNoReferencedProject_IsNoReasonItCantGoOn(string? folder, string? name)
    {
        var (workspace, files) = await WaitingWithAReferencedProjectAsync();
        if (folder is not null && name is not null)
        {
            files.File.WriteAllText(FileOf(folder, name), "' edited");
        }

        Assert.IsNull(await workspace.ReloadChangedAsync(CancellationToken.None));
        await _reload.Received(1).ReloadFilesAsync(
            Arg.Is<IReadOnlyList<Uri>>(read => Path.GetFileName(read.Single().LocalPath) == "Main.bas"), Arg.Any<CancellationToken>());
    }

    // the workspace of the folder the test made, or of the one it names.
    private async Task<PlatformDebugWorkspace> OpenedAsync(string? root = null)
    {
        root ??= _root;
        _documents.WorkspaceRoot.Returns(root);
        var options = Options.Create(new SdkAppOptions { Workspace = new SdkWorkspaceOptions { WorkspaceUri = root } });
        var workspace = Workspace(Substitute.For<IWorkspaceService>(), new System.IO.Abstractions.FileSystem(), options);
        await workspace.OpenAsync(CancellationToken.None);
        return workspace;
    }

    [TestMethod]
    public async Task WhatIsSaved_AsItWas_IsGoneOnWith()
        => Assert.IsNull(await (await OpenedAsync()).ReloadChangedAsync(CancellationToken.None));

    // what is saved is read before the program is checked against it, and what another request is loading still is waited for.
    [TestMethod]
    public async Task WhatIsSaved_IsReadAndWaitedFor_BeforeTheProgramIsChecked()
    {
        var workspace = await OpenedAsync();

        _ = await workspace.ReloadChangedAsync(CancellationToken.None);

        Received.InOrder(() =>
        {
            _ = _reload.ReloadFilesAsync(Arg.Is<IReadOnlyList<Uri>>(files => files.Single().LocalPath == _file), Arg.Any<CancellationToken>());
            _ = _reload.WhenIdleAsync(Arg.Any<CancellationToken>());
        });
    }

    [TestMethod]
    public async Task AFileDeletedWhileTheProgramWaits_IsWhyItCantGoOn()
    {
        var workspace = await OpenedAsync();
        File.Delete(_file);

        var refused = await workspace.ReloadChangedAsync(CancellationToken.None);

        StringAssert.Contains(refused, "Prog.bas");
        await _reload.DidNotReceiveWithAnyArgs().ReloadFilesAsync(default!, default);
    }

    // a file another program holds open, and shares with no one, can't be read; only Windows locks a file so.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task AFileHeldOpenWhileTheProgramWaits_IsWhyItCantGoOn()
    {
        var workspace = await OpenedAsync();
        using var held = new FileStream(_file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var refused = await workspace.ReloadChangedAsync(CancellationToken.None);

        StringAssert.Contains(refused, "Prog.bas");
    }

    // the host has the module as it was: the program can't go on with its code, and the next request loads it again, whatever else is saved.
    [TestMethod]
    public async Task AModuleTheHostCouldNotLoad_IsWhyTheProgramCantGoOn_AndIsLoadedAgainByTheNextRequest()
    {
        var workspace = await OpenedAsync();
        _symbols.Unsynced.Returns(new Dictionary<string, string> { ["Prog"] = "the host refused it" });
        _symbols.ClearReceivedCalls();

        var refused = await workspace.ReloadChangedAsync(CancellationToken.None);

        StringAssert.Contains(refused, "Prog");
        StringAssert.Contains(refused, "the host refused it");
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);

        // loaded, this time.
        _symbols.Unsynced.Returns(new Dictionary<string, string>());
        Assert.IsNull(await workspace.ReloadChangedAsync(CancellationToken.None));
    }

    // a module named otherwise by its source is a module the program does not have, until it is run again.
    [TestMethod]
    public async Task AModuleRenamedByItsSource_IsWhyTheProgramCantGoOn_UntilItIsRunAgain()
    {
        var workspace = await OpenedAsync();
        _declaredName = "Renamed";
        _reload.ReloadFilesAsync(Arg.Any<IReadOnlyList<Uri>>(), Arg.Any<CancellationToken>()).Returns(new WorkspaceReloadResult(0, 0, false, false, Reread: 1));

        var refused = await workspace.ReloadChangedAsync(CancellationToken.None);
        _reload.ReloadFilesAsync(Arg.Any<IReadOnlyList<Uri>>(), Arg.Any<CancellationToken>()).Returns(WorkspaceReloadResult.Unchanged);
        var refusedAgain = await workspace.ReloadChangedAsync(CancellationToken.None);
        _ = await workspace.StartAsync("Renamed", "Main", CancellationToken.None);
        var runAgain = await workspace.ReloadChangedAsync(CancellationToken.None);

        StringAssert.Contains(refused, "Prog");
        StringAssert.Contains(refused, "Renamed");
        Assert.AreEqual(refused, refusedAgain, "nothing saved since: the program still does not have it");
        Assert.IsNull(runAgain, "run again, the program has the module as it is named now");
    }

    // an edit saved and loaded is a new version of the document, which is what is parsed: the program goes on with it.
    [TestMethod]
    public async Task AnEditSavedAndLoaded_IsGoneOnWith()
    {
        var workspace = await OpenedAsync();
        _reload.ReloadFilesAsync(Arg.Any<IReadOnlyList<Uri>>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            _listed[0] = _listed[0].WithText(_listed[0].Text + "' saved\r\n");
            return new WorkspaceReloadResult(0, 0, false, false, Reread: 1);
        });

        Assert.IsNull(await workspace.ReloadChangedAsync(CancellationToken.None));
    }

    // ---- what was so as the program started is no edit ----

    // a module the project lists that was not there as the program started is one the program ran without: nothing changed, and it goes on - and the file is
    // not read. A module of another project is no code of the program.
    [TestMethod]
    [DataRow(true, DisplayName = "listed by the project, missing")]
    [DataRow(false, DisplayName = "of another project, missing")]
    public async Task AFileMissingAsTheProgramStarted_IsNoReasonItCantGoOn(bool listedByTheProject)
    {
        var other = Path.Combine(_root, "other");
        _listed.Add(listedByTheProject ? new WorkspaceDocument("Old.bas", _root) : new WorkspaceDocument("Old.bas", other));
        var workspace = await OpenedAsync();
        _ = await workspace.StartAsync("Prog", "Main", CancellationToken.None);

        var refused = await workspace.ReloadChangedAsync(CancellationToken.None);

        Assert.IsNull(refused);
        await _reload.Received(1).ReloadFilesAsync(Arg.Is<IReadOnlyList<Uri>>(files => files.Single().LocalPath == _file), Arg.Any<CancellationToken>());
    }

    // a module the host could not load as the program started is one the program ran without: it goes on, and nothing is loaded again for it.
    [TestMethod]
    public async Task AModuleTheHostCouldNotLoadAsTheProgramStarted_IsNoReasonItCantGoOn()
    {
        _symbols.Unsynced.Returns(new Dictionary<string, string> { ["Prog"] = "the host refused it" });
        var workspace = await OpenedAsync();
        _ = await workspace.StartAsync("Prog", "Main", CancellationToken.None);

        var refused = await workspace.ReloadChangedAsync(CancellationToken.None);

        Assert.IsNull(refused);
        await _symbols.DidNotReceive().SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
    }

    // the request that loaded a module's new name was refused for something else: the next one, with nothing saved since, is still refused for the name.
    [TestMethod]
    public async Task AModuleRenamed_ByARequestRefusedForSomethingElse_IsStillWhyTheProgramCantGoOn()
    {
        var workspace = await OpenedAsync();
        _declaredName = "Renamed";
        _reload.ReloadFilesAsync(Arg.Any<IReadOnlyList<Uri>>(), Arg.Any<CancellationToken>()).Returns(new WorkspaceReloadResult(0, 0, false, false, Reread: 1));
        _symbols.Unsynced.Returns(new Dictionary<string, string> { ["Renamed"] = "the host refused it" });

        var refused = await workspace.ReloadChangedAsync(CancellationToken.None);
        _reload.ReloadFilesAsync(Arg.Any<IReadOnlyList<Uri>>(), Arg.Any<CancellationToken>()).Returns(WorkspaceReloadResult.Unchanged);
        _symbols.Unsynced.Returns(new Dictionary<string, string>());
        var refusedAgain = await workspace.ReloadChangedAsync(CancellationToken.None);

        StringAssert.Contains(refused, "the host refused it");
        StringAssert.Contains(refusedAgain, "Prog");
        StringAssert.Contains(refusedAgain, "Renamed");
    }

    // a module named back as it was is the module the program has.
    [TestMethod]
    public async Task AModuleNamedBack_IsNoReasonItCantGoOn()
    {
        var workspace = await OpenedAsync();
        _declaredName = "Renamed";
        _reload.ReloadFilesAsync(Arg.Any<IReadOnlyList<Uri>>(), Arg.Any<CancellationToken>()).Returns(new WorkspaceReloadResult(0, 0, false, false, Reread: 1));
        var refused = await workspace.ReloadChangedAsync(CancellationToken.None);

        _declaredName = "Prog";
        var namedBack = await workspace.ReloadChangedAsync(CancellationToken.None);

        Assert.IsNotNull(refused);
        Assert.IsNull(namedBack);
    }

    // the parser gave no parse of the text as it is now: the program does not have it, which it is told until it is parsed - asked again by the next request.
    [TestMethod]
    public async Task AModuleTheParserGaveNoParseOf_IsWhyTheProgramCantGoOn_UntilItIsParsed()
    {
        var workspace = await OpenedAsync();
        _parsed = false;

        var refused = await workspace.ReloadChangedAsync(CancellationToken.None);
        var refusedAgain = await workspace.ReloadChangedAsync(CancellationToken.None);
        _parsed = true;
        var parsed = await workspace.ReloadChangedAsync(CancellationToken.None);

        StringAssert.Contains(refused, "Prog.bas");
        Assert.AreEqual(refused, refusedAgain, "nothing saved since: still not parsed");
        Assert.IsNull(parsed);
        await _parsing.Received(2).ParseDocumentAsync(Arg.Is<Uri>(uri => uri.LocalPath == _file), Arg.Any<CancellationToken>());
    }

    // a load that failed left the host with what nothing says: the next request loads the workspace again before the program goes on.
    [TestMethod]
    public async Task ALoadThatFailed_IsDoneAgain_ByTheNextRequest()
    {
        var workspace = await OpenedAsync();
        _reload.ReloadFilesAsync(Arg.Any<IReadOnlyList<Uri>>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<WorkspaceReloadResult?>(new IOException("the parser is gone")));
        _ = await Assert.ThrowsAsync<IOException>(() => workspace.ReloadChangedAsync(CancellationToken.None));
        _reload.ReloadFilesAsync(Arg.Any<IReadOnlyList<Uri>>(), Arg.Any<CancellationToken>()).Returns(WorkspaceReloadResult.Unchanged);
        _symbols.ClearReceivedCalls();

        var goneOn = await workspace.ReloadChangedAsync(CancellationToken.None);
        var again = await workspace.ReloadChangedAsync(CancellationToken.None);

        Assert.IsNull(goneOn);
        Assert.IsNull(again);
        await _symbols.Received(1).SyncWorkspaceAsync(Arg.Any<CancellationToken>(), null, true);
    }

    // ---- a file of blocks ----

    // Prog.bas as a file of blocks: its own module on lines 0 to 2, and the Helpers block from its header on line 3 to its end on line 6.
    private void WriteBlocks(string block = "Helpers")
        => _sources[_listed[0].Id.Uri.ToUri()] =
            $"Attribute VB_Name = \"Prog\"\r\nPublic Sub Main()\r\nEnd Sub\r\nModule {block}\r\nPublic Sub Start()\r\nEnd Sub\r\nEnd Module\r\n";

    [TestMethod]
    public async Task AFileOfBlocks_IsTheSourceOfEachOfItsModules_ALineBeingInTheModuleWhoseLinesHoldIt()
    {
        WriteBlocks();
        var workspace = await OpenedAsync();

        Assert.IsTrue(workspace.TryGetFile(_file, out var file));
        CollectionAssert.AreEqual(new[] { "Prog", "Helpers" }, file.ModuleUris.Select(module => file.NameOf(module)).ToArray());
        Assert.AreEqual("Prog", file.NameOf(file.ModuleAt(new SourcePosition(1, 0))), "a line of the file's own module");
        Assert.AreEqual("Helpers", file.NameOf(file.ModuleAt(new SourcePosition(4, 0))), "a line of the block");
        Assert.IsTrue(workspace.TryGetPath("Helpers", out var path), "the block's module has a file");
        Assert.IsTrue(workspace.TryGetPath("Prog", out var own));
        Assert.AreEqual(own, path, "the file that holds the block");
        Assert.IsTrue(string.Equals(_file, path, StringComparison.OrdinalIgnoreCase), path);
    }

    [TestMethod]
    public async Task TheEntryPoint_IsAskedOf_TheBlocksOfTheProgramsFiles()
    {
        WriteBlocks();
        HostEntryPointsParams? asked = null;
        _host.SendRequestAsync<HostEntryPointsParams, HostEntryPointsResult>(
                Arg.Do<HostEntryPointsParams>(request => asked = request), Arg.Any<CancellationToken>())
            .Returns(new HostEntryPointsResult { Module = "Helpers", EntryPoint = "Start" });

        _ = await (await OpenedAsync()).EntryPointAsync("Start", CancellationToken.None);

        Assert.IsNotNull(asked, "the host was not asked");
        CollectionAssert.AreEquivalent(new[] { "Prog", "Helpers" }, asked.Modules);
    }

    // a block's module was defined on its own part of its file's parse, under its own address: it is run on the same.
    [TestMethod]
    public async Task ABlocksModule_IsRunOnItsOwnPartOfItsFilesParse()
    {
        WriteBlocks();
        HostExecuteParams? sent = null;
        _host.SendRequestAsync<HostExecuteParams, ExecuteResult>(Arg.Do<HostExecuteParams>(request => sent = request), Arg.Any<CancellationToken>())
            .Returns(new ExecuteResult { Outcome = ExecutionOutcome.Suspended });
        var workspace = await OpenedAsync();

        _ = await workspace.StartAsync("Helpers", "Start", CancellationToken.None);

        Assert.IsNotNull(sent, "the host was not asked to run it");
        var payload = PlatformJson.Deserialize<HostExecutePayload>(sent.Json);
        Assert.AreEqual(SymbolUri.Module(_root, "Helpers"), payload.DocumentUri);
        var procedures = payload.ParseResult.SyntaxTree!.Children.OfType<SDK.Model.AST.Declarations.MemberDeclarationNode>().Select(member => member.Name);
        CollectionAssert.AreEqual(new[] { "Start" }, procedures.ToArray(), "the block's procedures, and none of its file's own module");
    }

    // a block's header names its module as an attribute names a file's: a block named otherwise is a module the program does not have.
    [TestMethod]
    public async Task ABlockRenamedByItsHeader_IsWhyTheProgramCantGoOn()
    {
        WriteBlocks();
        var workspace = await OpenedAsync();
        WriteBlocks("Tools");
        _reload.ReloadFilesAsync(Arg.Any<IReadOnlyList<Uri>>(), Arg.Any<CancellationToken>())
            .Returns(new WorkspaceReloadResult(0, 0, false, false, Reread: 1));

        var refused = await workspace.ReloadChangedAsync(CancellationToken.None);

        Assert.IsNotNull(refused, "the program was gone on with");
        StringAssert.Contains(refused, "Helpers");
        StringAssert.Contains(refused, "Tools");
    }

    // a statement of the debug console runs in a module of the session's own, whose name is no identifier: no module of the project has it, so the
    // statement replaces none, a module named DebugConsole included.
    [TestMethod]
    public async Task AStatementOfTheDebugConsole_RunsInAModuleNoModuleOfTheProjectCanBeNamed()
    {
        List("DebugConsole", _root, "Public Sub Main()\r\nEnd Sub\r\n");
        _parsing.ParseFragmentLiveAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => FileLevelStatementsOn.Parser().Parse((Uri)call[0], (string)call[1]));
        string? synced = null;
        _symbols.SyncModuleAsync(Arg.Do<string>(name => synced = name), Arg.Any<ModuleParseResult>(), Arg.Any<CancellationToken>(), true)
            .Returns(call => SymbolUri.Module(_root, (string)call[0]));
        HostExecuteParams? sent = null;
        _host.SendRequestAsync<HostExecuteParams, ExecuteResult>(Arg.Do<HostExecuteParams>(request => sent = request), Arg.Any<CancellationToken>())
            .Returns(new ExecuteResult { Outcome = ExecutionOutcome.Completed });
        var workspace = await OpenedAsync();

        _ = await workspace.RunStatementAsync("Debug.Print 1", CancellationToken.None);

        Assert.IsNotNull(synced, "the statement's module was not defined in the session");
        Assert.IsFalse(RDCore.SDK.Model.VBIdentifier.IsIdentifier(synced), $"'{synced}' can be the name of a module of the project");
        Assert.AreEqual(synced, sent?.ModuleName, "the statement runs in the module it was defined in");
    }

    // the scratch workspace of an adapter started on no folder, as a client with no folder open starts it: a folder of that name, which the test never makes.
    private static string ScratchRoot() => Path.Combine(Path.GetTempPath(), "RDCore", "scratch", Guid.NewGuid().ToString("N"));

    private const string LoneSource = "Attribute VB_Name = \"Lone\"\r\nPublic Sub Start()\r\nEnd Sub\r\n";

    // a file a launch names that no project of the workspace lists, beside the workspace's own files, parsed as the parser parses the text read from it.
    private string WriteLone(string name = "Lone.bas", string source = LoneSource)
    {
        var lone = Path.Combine(_root, name);
        File.WriteAllText(lone, source);
        _parsing.ParseFragmentAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => FileLevelStatementsOn.Parser().Parse((Uri)call[0], (string)call[1]));
        return lone;
    }

    // F5 on a file with no folder open: the file is the one module of the program, defined in the host as a module of the session's, as a document of no
    // project is a project of its own; a breakpoint in it is set in its module.
    [TestMethod]
    public async Task ALoneFile_InTheScratchWorkspace_IsTheProgramsOneModule_DefinedAsAModuleOfTheSession()
    {
        _listed.Clear();
        var lone = WriteLone();
        HostEntryPointsParams? asked = null;
        _host.SendRequestAsync<HostEntryPointsParams, HostEntryPointsResult>(
                Arg.Do<HostEntryPointsParams>(request => asked = request), Arg.Any<CancellationToken>())
            .Returns(new HostEntryPointsResult { Module = "Lone", EntryPoint = "Start" });
        var workspace = await OpenedAsync(ScratchRoot());

        Assert.IsNull(await workspace.OpenProgramFileAsync(lone, CancellationToken.None));
        _ = await workspace.EntryPointAsync(null, CancellationToken.None);

        _ = _symbols.Received(1).SyncModuleAsync("Lone", Arg.Any<ModuleParseResult>(), Arg.Any<CancellationToken>(), true);
        Assert.IsNotNull(asked, "the host was not asked");
        CollectionAssert.AreEqual(new[] { "Lone" }, asked.Modules);
        Assert.IsTrue(workspace.TryGetFile(lone, out var file), "the file has no module to set a breakpoint in");
        Assert.AreEqual("Lone", file.NameOf(file.File));
    }

    // no document holds the parse of a lone file: it is run on the parse of the text read from it.
    [TestMethod]
    public async Task ALoneFile_IsRunOnTheParseOfItsText()
    {
        _listed.Clear();
        var lone = WriteLone();
        HostExecuteParams? sent = null;
        _host.SendRequestAsync<HostExecuteParams, ExecuteResult>(Arg.Do<HostExecuteParams>(request => sent = request), Arg.Any<CancellationToken>())
            .Returns(new ExecuteResult { Outcome = ExecutionOutcome.Suspended });
        var scratch = ScratchRoot();
        var workspace = await OpenedAsync(scratch);
        Assert.IsNull(await workspace.OpenProgramFileAsync(lone, CancellationToken.None));

        _ = await workspace.StartAsync("Lone", "Start", CancellationToken.None);

        Assert.IsNotNull(sent, "the host was not asked to run it");
        var payload = PlatformJson.Deserialize<HostExecutePayload>(sent.Json);
        Assert.AreEqual(SymbolUri.Module(scratch, "Lone"), payload.DocumentUri);
        var procedures = payload.ParseResult.SyntaxTree!.Children.OfType<SDK.Model.AST.Declarations.MemberDeclarationNode>().Select(member => member.Name);
        CollectionAssert.AreEqual(new[] { "Start" }, procedures.ToArray(), "the procedures of the file's text");
    }

    [TestMethod]
    public async Task ALoneFileThatCannotBeRead_IsRefused_WithWhy()
    {
        _listed.Clear();
        _ = WriteLone();
        var workspace = await OpenedAsync(ScratchRoot());

        var refused = await workspace.OpenProgramFileAsync(Path.Combine(_root, "Gone.bas"), CancellationToken.None);

        Assert.IsNotNull(refused, "a file that is not there was taken");
        StringAssert.Contains(refused, "Gone.bas");
        _ = _symbols.DidNotReceive().SyncModuleAsync(Arg.Any<string>(), Arg.Any<ModuleParseResult>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    // a module of the session is matched in the tier of the project and its libraries (MS-VBAL §5.6.10), as the REPL's is: one named VBA would make VBA.Len
    // invalid, and is refused before the host is told of it.
    [TestMethod]
    public async Task ALoneFile_NamedAfterTheStandardLibrary_IsRefused_WithWhy()
    {
        _listed.Clear();
        var lone = WriteLone("VBA.bas", "Attribute VB_Name = \"VBA\"\r\nPublic Sub Start()\r\nEnd Sub\r\n");
        var workspace = await OpenedAsync(ScratchRoot());

        var refused = await workspace.OpenProgramFileAsync(lone, CancellationToken.None);

        Assert.AreEqual(string.Format(DebuggerMessages.SessionModuleNameIsTaken, "VBA"), refused);
        _ = _symbols.DidNotReceive().SyncModuleAsync(Arg.Any<string>(), Arg.Any<ModuleParseResult>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    // a workspace of a folder runs its own files: a file it does not have would be a program it does not have, and is refused.
    [TestMethod]
    public async Task AFileTheWorkspaceOfAFolderDoesNotHave_IsRefused()
    {
        var lone = WriteLone();
        var workspace = await OpenedAsync();

        Assert.AreEqual(DebuggerMessages.FileNotInWorkspace, await workspace.OpenProgramFileAsync(lone, CancellationToken.None));
        _ = _symbols.DidNotReceive().SyncModuleAsync(Arg.Any<string>(), Arg.Any<ModuleParseResult>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    // a file of the workspace is where the program starts: the entry point is asked of its modules, and of no other file's.
    [TestMethod]
    public async Task AFileOfTheWorkspace_IsWhereTheProgramStarts()
    {
        List("Zeta", _root, "Public Sub Start()\r\nEnd Sub\r\n");
        HostEntryPointsParams? asked = null;
        _host.SendRequestAsync<HostEntryPointsParams, HostEntryPointsResult>(
                Arg.Do<HostEntryPointsParams>(request => asked = request), Arg.Any<CancellationToken>())
            .Returns(new HostEntryPointsResult { Module = "Prog", EntryPoint = "Main" });
        var workspace = await OpenedAsync();

        Assert.IsNull(await workspace.OpenProgramFileAsync(_file, CancellationToken.None));
        _ = await workspace.EntryPointAsync(null, CancellationToken.None);

        Assert.IsNotNull(asked, "the host was not asked");
        CollectionAssert.AreEqual(new[] { "Prog" }, asked.Modules);
        _ = _symbols.DidNotReceive().SyncModuleAsync(Arg.Any<string>(), Arg.Any<ModuleParseResult>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }
}
