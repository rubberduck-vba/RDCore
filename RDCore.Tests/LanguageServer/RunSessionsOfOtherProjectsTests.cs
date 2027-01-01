using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using RDCore.CLI.Host.Handlers;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Parsing;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;
using RDCore.Tests.Platform;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.LanguageServer.InProcessPlatform;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A run session of a project of the workspace that is not the one the host runs (<see cref="RunSessions"/>): what a test of that project runs in. It has the
/// project's own code as it is now, its constants, and the code of the projects it references (RD-VBAL §2.2.3.2).
/// </summary>
[TestClass]
public sealed class RunSessionsOfOtherProjectsTests
{
    private static readonly string Workspace = InProcessPlatform.Workspace;

    // the workspace as a language server has it once it is loaded, the first project the one the host runs.
    private static Task<InProcessPlatform> LoadedAsync(MockFileSystem files, params string[] projects) => LoadedAsync(files, libraries: null, language: null, projects);

    private static async Task<InProcessPlatform> LoadedAsync(
        MockFileSystem files, ILibrarySource? libraries, SupportedLanguage? language, params string[] projects)
    {
        var platform = new InProcessPlatform(files, projects[0], runsOneProgram: false, libraries, language);
        await platform.ComposeHostAsync();
        platform.State.OnInitialize();
        await platform.Services.GetRequiredService<IWorkspaceService>().LoadAsync(
            Path.Combine(Workspace, projects[0]), [.. projects.Select(project => Path.Combine(Workspace, project))], null, CancellationToken.None, null);
        await WorkspaceBringUp.LoadAsync(platform.Services.GetRequiredService<IParsingClientService>(),
            platform.Services.GetRequiredService<ISymbolSyncService>(), platform.Services.GetRequiredService<IWorkspaceProjects>(),
            Substitute.For<IWorkspaceRefresh>(), Substitute.For<IWorkProgressReporter>(), expected: null, Substitute.For<IDocumentDiagnosticsService>(),
            projectFiles: null, CancellationToken.None);
        return platform;
    }

    private static Uri ProjectUri(string project) => Wire.FileUri(Path.Combine(Workspace, project, ProjectFile.FileName));

    private static Task<string> OpenAsync(InProcessPlatform platform, string project)
        => platform.Runs.OpenAsync(ProjectUri(project), CancellationToken.None);

    private static Task<HostRunSessionExecuteResult> RunAsync(InProcessPlatform platform, string session, string module = "Checks", string procedure = "Check")
        => platform.Runs.ExecuteAsync(
            new HostRunSessionExecuteParams { SessionId = session, ModuleName = module, EntryPoint = procedure, Arguments = [] }, CancellationToken.None);

    // what a procedure of a project prints, in a session opened for it.
    private static async Task<string> PrintedAsync(InProcessPlatform platform, string project, string module = "Checks", string procedure = "Check")
    {
        var session = await OpenAsync(platform, project);
        var result = await RunAsync(platform, session, module, procedure);
        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, $"{result.ErrorMessage} {string.Join("; ", result.Diagnostics)}");
        Assert.IsTrue(await platform.Runs.CloseAsync(session));
        return string.Join('|', result.Output.Select(line => line.Trim()));
    }

    private static string Check(string print) => $"Public Sub Check() | Debug.Print {print} | End Sub";

    // the project the host runs is Game; Tests, the second, has the procedure.
    private static MockFileSystem GameAndTests(string game, string tests, bool references = true)
        => ProjectsOf(("Game", [], null, "Rules", game), ("Tests", references ? ["Game"] : [], null, "Checks", tests));

    [TestMethod]
    public Task AProcedureOfTheSecondProject_CallsTheFirst_WhichItReferences() => CallsTheFirstAsync(VBExecutionEngine.Compiled);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task AnInterpretedProcedureOfTheSecondProject_CallsTheFirst_WhichItReferences() => CallsTheFirstAsync(VBExecutionEngine.Interpreter);

    private static async Task CallsTheFirstAsync(VBExecutionEngine engine)
    {
        using var pinned = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
        await using var platform = await LoadedAsync(
            GameAndTests("Public Function Shots() As Long | Shots = 5 | End Function", Check("Shots() + 1")), "Game", "Tests");

        Assert.AreEqual("6", await PrintedAsync(platform, "Tests"));
    }

    [TestMethod]
    public async Task AProcedureOfASecondProject_ThatReferencesNoOther_Runs_AndTheFirstsStillDoes()
    {
        await using var platform = await LoadedAsync(GameAndTests(Check("\"game\""), Check("\"tests\""), references: false), "Game", "Tests");

        Assert.AreEqual("tests", await PrintedAsync(platform, "Tests"));
        Assert.AreEqual("game", await PrintedAsync(platform, "Game", "Rules"));
    }

    // RD-VBAL 6.5: VB's Screen is in the unit of the project whose procedure runs, whichever project the host runs.
    [TestMethod]
    [DataRow("Game", "1", DisplayName = "RD-VBA, beside a VB6 project")]
    [DataRow("Tests", "15", DisplayName = "VB6, beside an RD-VBA project")]
    public async Task TheScreenOfTheSecondProject_IsInItsOwnUnit(string inVB6, string twipsPerPixel)
    {
        var files = GameAndTests(Check("1"), Check("VB.Screen.TwipsPerPixelX"), references: false);
        foreach (var project in new[] { "Game", "Tests" })
        {
            var path = Path.Combine(Workspace, project, ProjectFile.FileName);
            var source = project == inVB6 ? $"\"SourceProject\": \"{project}.vbp\", " : string.Empty;
            files.File.WriteAllText(path, files.File.ReadAllText(path)
                .Replace("\"ProjectInfo\": {", $"\"ProjectInfo\": {{ {source}", StringComparison.Ordinal)
                .Replace("\"References\": [", "\"References\": [ \"VB\"", StringComparison.Ordinal));
        }

        // the host is started in the language of the first project, as its file says it.
        var language = inVB6 == "Game" ? SupportedLanguages.VB6 : SupportedLanguages.RDVBA;
        await using var platform = await LoadedAsync(files, ShippedLibrariesTests.Platform, language, "Game", "Tests");

        Assert.AreEqual(twipsPerPixel, await PrintedAsync(platform, "Tests"));
    }

    // both projects have a module named Common, whose code and Option Compare are not the other's. Ship is a class that declares no type.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ModulesOfOneName_AreEachProjectsOwn_AndAClassOfTheOtherProjectIsCreated(VBExecutionEngine engine)
    {
        var files = new MockFileSystem();
        ReferencedProjectRunTests.WriteWorkspace(files, Workspace, ["Game", "Tests"],
            ("Game", "Game", [],
            [
                ("Common.bas", Module("Common", "Public Function GameSame() As Boolean | GameSame = (\"a\" = \"A\") | End Function")),
                ("Ship.cls", ModuleWorkspace.ClassModule("Ship", "Attribute VB_Creatable = True", "Attribute VB_Exposed = True", "Option Explicit",
                    "Private Hits As Long", "Public Function Hit() As Long", "    Hits = Hits + 1", "    Hit = Hits", "End Function")),
            ]),
            ("Tests", "Tests", ["Game"],
            [
                ("Common.bas", Module("Common", "Option Compare Text | Public Function TestsSame() As Boolean | TestsSame = (\"a\" = \"A\") | End Function")),
                ("Checks.bas", Module("Checks", "Public Sub Check() | Dim S As Ship | Set S = New Ship | S.Hit | "
                    + "Debug.Print S.Hit | Debug.Print TestsSame() | Debug.Print GameSame() | End Sub")),
            ]));
        using var pinned = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
        await using var platform = await LoadedAsync(files, "Game", "Tests");

        Assert.AreEqual("2|True|False", await PrintedAsync(platform, "Tests"));
    }

    // Tests references Lib, which references Game: the code of both is in the session, Lib's from the session the host analyzes it in.
    [TestMethod]
    public async Task TheProjectsAReferencedProjectReferences_AreInTheSession()
    {
        await using var platform = await LoadedAsync(ProjectsOf(
            ("Game", [], null, "Rules", "Public Function Shots() As Long | Shots = 5 | End Function"),
            ("Tests", ["Lib"], null, "Checks", Check("Twice()")),
            ("Lib", ["Game"], null, "Helpers", "Public Function Twice() As Long | Twice = 2 * Shots() | End Function")), "Game", "Tests", "Lib");

        Assert.AreEqual("10", await PrintedAsync(platform, "Tests"));
    }

    [TestMethod]
    [DataRow("Game", "Rules", "Public Function Shots() As Long | Shots = 9 | End Function", "9", DisplayName = "of the project it references")]
    [DataRow("Tests", "Checks", "Public Sub Check() | Debug.Print Shots() * 10 | End Sub", "50", DisplayName = "of the project itself")]
    public async Task AnEdit_IsInTheNextSession(string project, string module, string edited, string expected)
    {
        await using var platform = await LoadedAsync(
            GameAndTests("Public Function Shots() As Long | Shots = 5 | End Function", Check("Shots()")), "Game", "Tests");
        Assert.AreEqual("5", await PrintedAsync(platform, "Tests"));

        var documents = platform.Services.GetRequiredService<IWorkspaceDocumentService>();
        var path = Path.Combine(Workspace, project, $"{module}.bas");
        var uri = documents.GetAllDocuments().Select(document => document.Id.Uri.ToUri()).Single(each => WorkspacePaths.Same(each.LocalPath, path));
        documents.Open(uri, Module(module, edited), 2);
        await platform.Services.GetRequiredService<IParsingClientService>().ParseDocumentAsync(uri, CancellationToken.None);
        await platform.Services.GetRequiredService<ISymbolSyncService>().SyncDocumentAsync(uri, CancellationToken.None);

        Assert.AreEqual(expected, await PrintedAsync(platform, "Tests"));
    }

    // MS-VBAL §3.4: at the first open of the workspace, a block of a project the host does not run is decided by that project's own constants.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("0", "1", "11")]
    [DataRow("1", "0", "7")]
    public async Task TheConstantsOfEachProject_ChooseTheBranchesOfItsOwnCode(string game, string tests, string expected)
    {
        static string OnX(string scope, string name) => $"#If X Then | {scope} Const {name} = 11 | #Else | {scope} Const {name} = 7 | #End If";
        await using var platform = await LoadedAsync(ProjectsOf(
            ("Game", [], game, "Rules", OnX("Public", "G")),
            ("Tests", ["Game"], tests, "Checks", OnX("Private", "K")
                + " | Private S As String * K | Public Sub Check() | Debug.Print Len(S) | Debug.Print G | End Sub")),
            "Game", "Tests");

        Assert.AreEqual($"{expected}|{(expected == "7" ? "11" : "7")}", await PrintedAsync(platform, "Tests"));
    }

    [TestMethod]
    [DataRow("#If Mac Then | Option Compare Text | #End If | Public Sub Check() | Debug.Print \"a\" = \"A\" | End Sub", "False",
        DisplayName = "a dead Option Compare")]
    [DataRow("Private Enum E | A1 = 5 | #If Mac Then | B1 = 100 | #End If | D1 | End Enum | Public Sub Check() | Debug.Print D1 | End Sub", "6",
        DisplayName = "a member of an Enum, after a dead one")]
    public Task TheLiveBranchOfTheSecondProject_IsWhatRuns_AtTheFirstOpen(string source, string expected) => LiveBranchRunsAsync(source, expected);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task ADeadOptionBaseOfTheSecondProject_IsNotWhatRuns_AtTheFirstOpen() => LiveBranchRunsAsync(
        "#If Mac Then | Option Base 1 | #End If | Public Sub Check() | Dim A(3) As Long | Debug.Print LBound(A) | End Sub", "0");

    private static async Task LiveBranchRunsAsync(string source, string expected)
    {
        await using var platform = await LoadedAsync(GameAndTests("Public Const G = 1", source), "Game", "Tests");

        Assert.AreEqual(expected, await PrintedAsync(platform, "Tests"));
    }

    [TestMethod]
    public async Task AModuleTakenOutOfTheSecondProject_IsNotInTheNextSession()
    {
        await using var platform = await LoadedAsync(GameAndTests("Public Const G = 1", Check("1")), "Game", "Tests");
        Assert.AreEqual("1", await PrintedAsync(platform, "Tests"));

        var root = SymbolUri.Root(Path.Combine(Workspace, "Tests"));
        await new HostDiscardHandler(platform.Session, platform.Analyses, NullLogger<HostDiscardHandler>.Instance, platform.Runs).Handle(
            new HostDiscardParams { WorkspaceRoot = root, ModuleUri = SymbolUri.Module(root, "Checks"), ModuleName = "Checks" }, CancellationToken.None);

        var result = await RunAsync(platform, await OpenAsync(platform, "Tests"));
        Assert.AreEqual(ExecutionOutcome.NotFound, result.Outcome);
    }

    [TestMethod]
    public async Task AProjectAnalyzedAgain_ClosesItsSession_AndNotTheFirstProjects()
    {
        await using var platform = await LoadedAsync(GameAndTests(Check("\"game\""), Check("\"tests\"")), "Game", "Tests");
        var (game, tests) = (await OpenAsync(platform, "Game"), await OpenAsync(platform, "Tests"));

        var root = Path.Combine(Workspace, "Tests");
        platform.Analyses.Analyze((await platform.Projects.LoadAsync(root, CancellationToken.None)).ProjectInfo, SymbolUri.Root(root));

        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => RunAsync(platform, tests));
        Assert.AreEqual(RDCoreComponentErrors.UnknownSession, refused.Code);
        Assert.AreEqual(ExecutionOutcome.Completed, (await RunAsync(platform, game, "Rules")).Outcome);
    }

    // a program typed at a shell is defined beside the first project's modules, and is none of them: one that does not compile keeps no test from running.
    [TestMethod]
    public async Task AModuleTheClientSupplied_IsNotInTheSessionOfAProjectThatReferencesTheFirst()
    {
        await using var platform = await LoadedAsync(
            GameAndTests("Public Function Shots() As Long | Shots = 5 | End Function", Check("Shots()")), "Game", "Tests");
        var symbols = platform.Services.GetRequiredService<ISymbolSyncService>();
        var parse = new ModuleParser().Parse(new Uri("untitled:Typed"), Module("Typed", "Public Sub Typed1() | Undeclared = 1 | End Sub"));
        await symbols.SyncModuleAsync("Typed", parse, CancellationToken.None, sessionModule: true);
        await symbols.LoadModuleCodeAsync("Typed", parse, CancellationToken.None);

        Assert.AreEqual("5", await PrintedAsync(platform, "Tests"));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AProjectWhoseReferenceNamesNoProject_SaysSo_AndTheOthersRun()
    {
        await using var platform = await LoadedAsync(ProjectsOf(
            ("Game", [], null, "Rules", "Public Const G = 3"),
            ("Broken", ["Missing"], null, "Checks", Check("1")),
            ("Tests", ["Game"], null, "Checks", Check("G"))), "Game", "Broken", "Tests");

        var result = await RunAsync(platform, await OpenAsync(platform, "Broken"));

        Assert.AreEqual(ExecutionOutcome.SyntaxError, result.Outcome);
        StringAssert.Contains(string.Join("; ", result.Diagnostics), "Missing");
        Assert.AreEqual("3", await PrintedAsync(platform, "Tests"));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "a folder that is not in the workspace")]
    [DataRow(true, DisplayName = "the implicit project of a document no project lists")]
    public async Task AProjectThatIsNotInTheWorkspace_IsRefused(bool isImplicit)
    {
        await using var platform = await LoadedAsync(GameAndTests("Public Const G = 1", Check("1")), "Game", "Tests");
        if (isImplicit)
        {
            platform.Analyses.Analyze(new RDCoreProject { Name = "Elsewhere" }, SymbolUri.Root(Path.Combine(Workspace, "Elsewhere")), isImplicit: true);
        }

        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => OpenAsync(platform, "Elsewhere"));
        Assert.AreEqual(RDCoreComponentErrors.ProjectNotLoaded, refused.Code);
    }
}
