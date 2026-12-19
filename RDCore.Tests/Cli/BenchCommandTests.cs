using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Commands;
using RDCore.Runtime.Composer;
using RDCore.CLI.ConsoleIO;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Runtime;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Workspace;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>rdc bench</c>: the interpreter timed on a workspace, in-process - what is loaded, which procedures are its cases, and what is reported of them. Nothing here
/// measures anything: the numbers are the command's to print, and a test only sees that they are there.
/// </summary>
[TestClass]
public sealed class BenchCommandTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-bench-ws");

    private static string Module(string name, params string[] body) => $"Attribute VB_Name = \"{name}\"\r\nOption Explicit\r\n{string.Join("\r\n", body)}\r\n";

    private static readonly string Cases = Module("Cases",
        "Public Sub BenchCount()",
        "    Dim I As Long",
        "    For I = 1 To 10",
        "    Next",
        "End Sub",
        "Public Sub BenchCallsAnObject()",
        "    Dim T As Tally",
        "    Set T = New Tally",
        "    T.Add",
        "End Sub",
        "Public Sub BenchFails()",
        "    Err.Raise 5",
        "End Sub",
        "Private Sub BenchPrivateIsNoCase()",
        "End Sub",
        "Public Sub BenchWithAnArgumentIsNoCase(ByVal X As Long)",
        "End Sub",
        "Public Function BenchFunctionIsNoCase() As Long",
        "End Function",
        "Public Sub NotNamedForACase()",
        "End Sub",
        "Public Sub CallsLateBoundInALoop()",
        "    Dim I As Long, T As Long, O As Object",
        "    Set O = New Tally",
        "    For I = 1 To 3",
        "        O.Bump",
        "        If T < 0 Then Stop",
        "        T = T + I",
        "    Next",
        "End Sub",
        "Public Sub CountsInACell()",
        "    Dim I As Long",
        "    For I = 1 To 2",
        "        Touched I",
        "    Next",
        "End Sub",
        "Private Sub Touched(ByRef N As Long)",
        "End Sub");

    private static readonly string Tally = ClassModule("Tally",
        "Option Explicit",
        "Private mCount As Long",
        "Public Sub Add()",
        "    mCount = mCount + 1",
        "End Sub",
        "Public Sub Bump(Optional ByVal By As Long = 1)",
        "    mCount = mCount + By",
        "End Sub",
        "Public Sub BenchInAClassIsNoCase()",
        "End Sub");

    private static MockFileSystem Files(params (string Path, string Source)[] files)
    {
        var fileSystem = new MockFileSystem();
        fileSystem.Directory.CreateDirectory(Root);
        foreach (var (path, source) in files)
        {
            fileSystem.Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Root, path))!);
            fileSystem.File.WriteAllText(Path.Combine(Root, path), source);
        }

        return fileSystem;
    }

    private static Task<ProgramWorkspace> Load(MockFileSystem fileSystem, string? path = null)
        => ProgramWorkspace.LoadAsync(fileSystem, TestProjectFileLoader.Of(fileSystem), path ?? Root);

    private static BenchRunner Runner(MockFileSystem fileSystem, RDCore.SDK.Runtime.Libraries.ILibrarySource? libraries = null)
        => new(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
            libraries ?? new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty));

    // ---- the workspace ----

    [TestMethod]
    public async Task AFolder_IsEveryModuleUnderIt_NamedAndKindedAsTheModuleSays()
    {
        var workspace = await Load(Files(("Cases.bas", Cases), ("Model/Tally.cls", Tally), ("notes.txt", "not a module")));

        CollectionAssert.AreEqual(new[] { "Cases", "Tally" }, workspace.Modules.Select(module => module.Name).ToArray());
        CollectionAssert.AreEqual(new[] { ModuleType.StdModule, ModuleType.ClassModule }, workspace.Modules.Select(module => module.Type).ToArray());
        CollectionAssert.AreEqual(new[] { "Cases.bas", "Model/Tally.cls" }, workspace.Project.Modules.Select(module => module.RelativeUri).ToArray());
        Assert.IsEmpty(workspace.Project.References, "the standard library is every project's own, and no reference of it");
    }

    // a VBA module's blocks are modules of the workspace only where it allows statements outside procedures: elsewhere they are lines of its own module.
    [TestMethod]
    [DataRow(false, DisplayName = "the setting off")]
    [DataRow(true, DisplayName = "the setting on")]
    public async Task AVBAModulesBlocks_AreModulesItDeclares_OnlyWithTheSettingOn(bool setting)
    {
        var fileSystem = Files(("Backup.bas", "Attribute VB_Name = \"Backup\"\r\nClass Account\r\nEnd Class\r\nModule Helpers\r\nEnd Module\r\n"));

        var workspace = await ProgramWorkspace.LoadAsync(fileSystem, TestProjectFileLoader.Of(fileSystem), Root, CancellationToken.None,
            workspace: new() { FileLevelStatements = setting });

        CollectionAssert.AreEqual(setting ? new[] { "Backup", "Account", "Helpers" } : new[] { "Backup" },
            workspace.Modules.Single().Declared.Select(module => module.Name).ToArray());
    }

    [TestMethod]
    [DataRow("vba", new[] { "Cases.bas", "ThisWorkbook.doccls", "Model/Tally.cls" }, DisplayName = "RD-VBA: a document module is one, a UserControl is not")]
    [DataRow("vb6", new[] { "Cases.bas", "Gauge.ctl", "Model/Tally.cls" }, DisplayName = "VB6: a UserControl is one, a document module is not")]
    public async Task AFolderWithNoProject_IsTheProjectTheLanguageServerMakesOfIt_OfTheFilesOfItsLanguage(string language, string[] modules)
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Model/Tally.cls", Tally), ("ThisWorkbook.doccls", ClassModule("ThisWorkbook")),
            ("Gauge.ctl", ClassModule("Gauge")), ("notes.txt", "not a module"));
        var supported = SupportedLanguages.Get(language);

        var workspace = await ProgramWorkspace.LoadAsync(fileSystem, TestProjectFileLoader.Of(fileSystem), Root, CancellationToken.None, supported);
        var synthesized = (await TestProjectFileLoader.Of(fileSystem).LoadOrSynthesizeAsync(Root, supported)).ProjectInfo;

        CollectionAssert.AreEquivalent(modules, workspace.Project.Modules.Select(module => module.RelativeUri).ToArray());
        CollectionAssert.AreEqual(synthesized.Modules.Select(module => module.RelativeUri).ToArray(),
            workspace.Project.Modules.Select(module => module.RelativeUri).ToArray(), "in the language server's order");
    }

    // a folder's .doccls is what legacy Rubberduck exported of a document's code: the text of its code pane, which no project gives a host (Super), so it is
    // the standard module its text makes it, as the language server reads it (DocumentModuleTests); nothing of it is hosted.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AFoldersDocumentModule_WithNothingInIt_LoadsAsAStandardModule_AndTheCasesRun()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally), ("ThisWorkbook.doccls", "Option Explicit\r\n"));

        var workspace = await Load(fileSystem);
        var report = await Runner(fileSystem).RunAsync(workspace, new BenchOptions(Runs: 1, Filter: "count"));

        Assert.AreEqual(ModuleType.StdModule, workspace.Modules.Single(module => module.Name == "ThisWorkbook").Type);
        Assert.IsEmpty(report.Problems, string.Join("; ", report.Problems));
        Assert.IsNull(report.Cases.Single().Error, report.Cases.Single().Error);
    }

    [TestMethod]
    public async Task AFoldersDocumentModule_WhoseCodeNamesItsDocument_IsAProblem_AsInTheLanguageServer_AndTheCasesAreRefused()
    {
        var sheet = "Option Explicit\r\nPublic Sub Reset()\r\n    Me.Range(\"A1\").Value = 1\r\nEnd Sub\r\n";
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally), ("GameSheet.doccls", sheet));

        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: "count"));

        Assert.IsTrue(report.Problems.Any(problem => problem.StartsWith("GameSheet:", StringComparison.Ordinal) && problem.Contains("Invalid use of Me keyword")),
            string.Join("; ", report.Problems));
        Assert.IsEmpty(report.Cases.Single().Runs);
    }

    [TestMethod]
    public async Task AFile_IsAWorkspaceOfThatOneModule()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var workspace = await Load(fileSystem, Path.Combine(Root, "Cases.bas"));

        Assert.AreEqual(Root, workspace.Root);
        CollectionAssert.AreEqual(new[] { "Cases" }, workspace.Modules.Select(module => module.Name).ToArray());
    }

    [TestMethod]
    public async Task TheDocumentOfEachModule_AndTheRoot_AreFileUris_ReadBackAsTheyAreWritten()
    {
        var workspace = await Load(Files(("Cases.bas", Cases), ("Model/Tally.cls", Tally)));

        // a parse and a built program's image travel as JSON, which writes a Uri as its text and reads it back as relative or absolute: the text of a path
        // that begins with / is read back relative, on Linux.
        foreach (var uri in workspace.Modules.Select(workspace.DocumentOf).Append(workspace.RootUri))
        {
            Assert.AreEqual(Uri.UriSchemeFile, uri.Scheme, uri.OriginalString);
            var read = new Uri(uri.OriginalString, UriKind.RelativeOrAbsolute);
            Assert.IsTrue(read.IsAbsoluteUri, uri.OriginalString);
            Assert.AreEqual(uri, read);
        }

        Assert.AreEqual(Path.Combine(Root, "Model", "Tally.cls"), workspace.DocumentOf(workspace.Modules[1]).LocalPath);
    }

    [TestMethod]
    public async Task AFolderWithAProject_IsTheProjectItDescribes()
    {
        var project = new ProjectFile(Root, new RDCoreProject { Name = "Ducks", Modules = [new RDCoreModule { RelativeUri = "Tally.cls" }] });
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally), (ProjectFile.FileName, JsonSerializer.Serialize(project)));

        var workspace = await Load(fileSystem);

        Assert.AreEqual("Ducks", workspace.Project.Name);
        CollectionAssert.AreEqual(new[] { "Tally" }, workspace.Modules.Select(module => module.Name).ToArray(), "the modules the project lists, and no others");
    }

    // a project file names its folder, as rdc compose reads it: it is no module of the workspace.
    [TestMethod]
    public async Task AProjectFile_IsTheProjectOfItsFolder()
    {
        var project = new ProjectFile(Root, new RDCoreProject { Name = "Ducks", Modules = [new RDCoreModule { RelativeUri = "Tally.cls" }] });
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally), (ProjectFile.FileName, JsonSerializer.Serialize(project)));

        var workspace = await Load(fileSystem, Path.Combine(Root, ProjectFile.FileName));

        Assert.AreEqual(Root, workspace.Root);
        Assert.AreEqual("Ducks", workspace.Project.Name);
        Assert.IsNull(workspace.Given, "a project file is its folder's project, and no module of it");
        CollectionAssert.AreEqual(new[] { "Tally" }, workspace.Modules.Select(module => module.Name).ToArray(), "the modules the project lists, and no others");
    }

    [TestMethod]
    [DataRow("Probe.vbp", DisplayName = "as it is written")]
    [DataRow("Probe.VBP", DisplayName = "in capitals")]
    public async Task AVbp_IsTheProjectOfItsFolder(string vbp)
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally), (vbp, "Type=Exe\r\nModule=Cases; Cases.bas\r\nClass=Tally; Tally.cls\r\n"));

        var folder = await Load(fileSystem);
        var workspace = await Load(fileSystem, Path.Combine(Root, vbp));

        Assert.AreEqual(Root, workspace.Root);
        Assert.AreEqual(vbp, workspace.Project.SourceProject, "the project of the folder of the .vbp");
        Assert.IsNull(workspace.Given, "a .vbp is its folder's project, and no module of it");
        CollectionAssert.AreEqual(new[] { "Cases", "Tally" }, workspace.Modules.Select(module => module.Name).ToArray());
        CollectionAssert.AreEqual(folder.Project.Modules.Select(module => module.RelativeUri).ToArray(),
            workspace.Project.Modules.Select(module => module.RelativeUri).ToArray(), "the folder's modules");
    }

    [TestMethod]
    public async Task APathThatIsNothing_IsNotFound()
        => await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => Load(Files(), Path.Combine(Root, "nothing")));

    // ---- the runner ----

    [TestMethod]
    public async Task AWorkspaceThatReferencesALibrary_IsBenchedWithTheLibrarysTypes()
    {
        // the platform's libraries, as the environment host has them: a project that references one names its types.
        var library = new RDCore.SDK.Runtime.Libraries.LibraryDescription
        {
            Name = "Rig",
            Classes = [new RDCore.SDK.Runtime.Libraries.ClassDescription { Name = "Valve", Members = [new RDCore.SDK.Runtime.Libraries.MemberDescription { Name = "Gate" }] }],
        };
        var fileSystem = Files(("Uses.bas", StandardModule("Uses", "Private Valve As Rig.Valve", "Public Sub Gate()", "    Valve.Gate", "End Sub")));
        fileSystem.File.WriteAllText(Path.Combine(Root, ProjectFile.FileName), JsonSerializer.Serialize(new ProjectFile(Root, new RDCoreProject
        {
            Name = "Rig",
            Modules = [new RDCoreModule { RelativeUri = "Uses.bas" }],
            References = [new RDCoreReference { Name = "Rig" }],
        })));

        var report = await Runner(fileSystem, new RDCore.Tests.Runtime.Libraries.InMemoryLibrarySource(library)).RunAsync(await Load(fileSystem), new BenchOptions(ListOnly: true));

        Assert.IsEmpty(report.Problems, string.Join("\n", report.Problems));
    }

    [TestMethod]
    public async Task TheCases_AreThePublicParameterlessBenchSubsOfStandardModules_InTheOrderTheyAreDeclared()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(ListOnly: true));

        CollectionAssert.AreEqual(new[] { "Cases.BenchCount", "Cases.BenchCallsAnObject", "Cases.BenchFails" }, report.Cases.Select(benchCase => benchCase.Name).ToArray());
        Assert.IsTrue(report.Cases.All(benchCase => benchCase.Runs.Count == 0), "a listed case is not run");
        Assert.IsEmpty(report.Problems);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task EachCase_IsRunAsManyTimesAsAsked_AndTimed()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var running = new List<string>();
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 2, Filter: "count"), running.Add);

        var counted = report.Cases.Single();
        Assert.AreEqual("Cases.BenchCount", counted.Name);
        Assert.HasCount(2, counted.Runs);
        Assert.IsNull(counted.Error);
        Assert.IsTrue(counted.Min > TimeSpan.Zero && counted.Min <= counted.Median);
        CollectionAssert.AreEqual(new[] { "Cases.BenchCount" }, running, "told of each case as it starts");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task EachRun_HasWhatItAllocated_AndTheCollectionsMadeWhileItRan()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 2, Filter: "callsanobject"), _ => { });

        var benchCase = report.Cases.Single();
        Assert.IsNull(benchCase.Error);
        Assert.IsNotNull(benchCase.Costs);
        Assert.HasCount(2, benchCase.Costs, "a cost for each timed run");
        Assert.IsTrue(benchCase.FastestCost!.Value.Bytes > 0, "a run that makes an object allocates");
    }

    // a run's fixed cost: the smallest of the runs of an empty entry point, in the session the cases run in. Every run allocates something (its result),
    // so it is never zero; and the empty entry point's module gives the workspace no case.
    [TestMethod]
    public async Task TheFixedCost_IsMeasuredOnceTheCasesRun_AndItsModuleIsNoCase()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1));

        Assert.IsGreaterThan(0L, report.FixedCost ?? 0, "a run allocates its result, whatever its case does");
        Assert.IsFalse(report.Cases.Any(benchCase => benchCase.Name.StartsWith(BenchRunner.FixedCostModule + ".", StringComparison.Ordinal)),
            string.Join(", ", report.Cases.Select(benchCase => benchCase.Name)));
    }

    // a case's net is what it allocated less the fixed cost, and 0 when it allocated no more than that: never a negative figure from noise.
    [TestMethod]
    public async Task TheNet_IsTheCostLessTheFixedCost_AndZeroAtOrBelowIt()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: "count"));
        var fixedCost = report.FixedCost!.Value;

        Assert.AreEqual(0L, report.NetOf(new BenchRunCost(fixedCost, 0, 0, 0)), "at the fixed cost");
        Assert.AreEqual(0L, report.NetOf(new BenchRunCost(fixedCost - 1, 0, 0, 0)), "below it");
        Assert.AreEqual(4096L, report.NetOf(new BenchRunCost(fixedCost + 4096, 0, 0, 0)), "above it");
        Assert.IsNull((report with { FixedCost = null }).NetOf(new BenchRunCost(fixedCost, 0, 0, 0)), "no fixed cost, no net");
    }

    // no case run, no fixed cost: the cases only listed, none selected, or each refused for a module that does not load.
    [TestMethod]
    [DataRow(null, true, DisplayName = "listed only")]
    [DataRow("nothing selects this", false, DisplayName = "no case selected")]
    public async Task TheFixedCost_IsNotMeasured_WhenNoCaseRuns(string? filter, bool listOnly)
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: filter, ListOnly: listOnly));
        Assert.IsNull(report.FixedCost);
    }

    [TestMethod]
    public async Task TheFixedCost_IsNotMeasured_WhenTheCasesAreRefused()
    {
        var fileSystem = Files(("Broken.bas", Module("Broken", "Public Sub BenchBroken(", "End Sub")), ("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: "count"));

        Assert.IsNotNull(report.Cases.Single().Error);
        Assert.IsNull(report.FixedCost);
    }

    // a workspace whose own module has the name of the empty entry point's keeps it: its cases are its own, and no fixed cost is measured.
    [TestMethod]
    public async Task AModuleOfTheWorkspaceNamedAsTheEmptyEntryPointsModule_IsTheWorkspaces()
    {
        var own = Module(BenchRunner.FixedCostModule, "Public Sub BenchMine()", "End Sub", $"Public Sub {BenchRunner.FixedCostProcedure}()", "End Sub");
        var fileSystem = Files(($"{BenchRunner.FixedCostModule}.bas", own));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1));

        var mine = report.Cases.Single();
        Assert.AreEqual($"{BenchRunner.FixedCostModule}.BenchMine", mine.Name);
        Assert.IsNull(mine.Error, mine.Error);
        Assert.IsNull(report.FixedCost);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ACaseThatCallsAnObjectOfAClass_Runs()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: "object"));
        Assert.IsNull(report.Cases.Single().Error, report.Cases.Single().Error);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ACaseThatRaisesAnError_SaysWhich_AndIsNotRunAgain()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 3, Filter: "fails"));

        var failed = report.Cases.Single();
        Assert.IsEmpty(failed.Runs);
        StringAssert.Contains(failed.Error, "5");
    }

    // a benchmark reaches no library: the error is 53, as a program's handlers see it, and its message says the library was not looked for.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ACaseThatCallsADeclare_FailsWithError53_AndSaysABenchReachesNoLibrary()
    {
        var declares = Module("Declares",
            "Private Declare PtrSafe Function GetTickCount Lib \"kernel32\" () As Long",
            "Public Sub BenchDeclare()",
            "    Dim T As Long",
            "    T = GetTickCount()",
            "End Sub");
        var fileSystem = Files(("Declares.bas", declares));

        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: "declare"));

        var error = report.Cases.Single().Error;
        StringAssert.StartsWith(error, "VBR00053 ");
        StringAssert.Contains(error, "no external library is reached");
        Assert.DoesNotContain("was not found", error);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ACaseThatCreatesAnObject_FailsWithError429_AndSaysABenchReachesNoServer()
    {
        var creates = Module("Creates",
            "Public Sub BenchCreate()",
            "    Dim O As Object",
            "    Set O = CreateObject(\"Scripting.Dictionary2\")",
            "End Sub");
        var fileSystem = Files(("Creates.bas", creates));

        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: "create"));

        var error = report.Cases.Single().Error;
        StringAssert.StartsWith(error, "VBR00429 ");
        StringAssert.Contains(error, "no automation server is reached");
    }

    // ---- the warm-up ----

    private static readonly string Counted = Module("Counted",
        "Private Calls As Long",
        "Public Sub BenchFailsOnItsThirdCall()",
        "    Calls = Calls + 1",
        "    If Calls = 3 Then Err.Raise 6",
        "End Sub");

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheWarmUp_RunsEachCaseUntimed_BeforeItsTimedRuns_AndTheirCostsAreNotTheCases()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var warmUp = new BenchWarmUp(2, TimeSpan.Zero, TimeSpan.FromDays(1));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 3, Filter: "callsanobject", WarmUp: warmUp));

        var benchCase = report.Cases.Single();
        Assert.IsNull(benchCase.Error, benchCase.Error);
        Assert.AreEqual(2, benchCase.WarmUpRuns);
        Assert.HasCount(3, benchCase.Runs, "the timed runs are as many as asked");
        Assert.HasCount(3, benchCase.Costs!, "a cost for each timed run, none for a warm-up run");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheWarmUp_IsRunsOfTheProgram_SoTheTimedRunsComeAfterThem()
    {
        var fileSystem = Files(("Counted.bas", Counted));
        var warmUp = new BenchWarmUp(2, TimeSpan.Zero, TimeSpan.FromDays(1));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 3, WarmUp: warmUp));

        // the third call is the first timed run: it raises, and no run is kept.
        var benchCase = report.Cases.Single();
        Assert.AreEqual(2, benchCase.WarmUpRuns);
        Assert.IsEmpty(benchCase.Runs);
        StringAssert.Contains(benchCase.Error, "6");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ACaseThatRaisesAnErrorInItsWarmUp_SaysWhich_AndIsNotTimed()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var warmUp = new BenchWarmUp(2, TimeSpan.Zero, TimeSpan.FromDays(1));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 3, Filter: "fails", WarmUp: warmUp));

        var failed = report.Cases.Single();
        Assert.AreEqual(1, failed.WarmUpRuns);
        Assert.IsEmpty(failed.Runs);
        StringAssert.Contains(failed.Error, "5");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheWarmUp_EndsAtItsLimit_AfterItsFirstRun_HoweverFewRunsItMade()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var warmUp = new BenchWarmUp(1000, TimeSpan.Zero, TimeSpan.Zero);
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: "count", WarmUp: warmUp));

        var benchCase = report.Cases.Single();
        Assert.AreEqual(1, benchCase.WarmUpRuns);
        Assert.HasCount(1, benchCase.Runs);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheWarmUp_EndsAtItsLimit_WhateverTheJitDoes()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        // never quiet enough: only the limit ends it.
        var warmUp = new BenchWarmUp(1, TimeSpan.FromDays(1), TimeSpan.FromMilliseconds(50));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: "count", WarmUp: warmUp));

        var benchCase = report.Cases.Single();
        Assert.IsNull(benchCase.Error, benchCase.Error);
        Assert.IsGreaterThanOrEqualTo(1, benchCase.WarmUpRuns);
        Assert.HasCount(1, benchCase.Runs);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task WithoutAWarmUp_TheFirstRunIsTimed()
    {
        var fileSystem = Files(("Counted.bas", Counted));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 3));

        var benchCase = report.Cases.Single();
        Assert.AreEqual(0, benchCase.WarmUpRuns);
        Assert.HasCount(2, benchCase.Runs, "the first two calls are timed; the third raises");
    }

    // the indentation of the shell's program is a bench of its own, which a filter selects by its name as it selects a case: a run of one case does not
    // wait for it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("count", false, 1, DisplayName = "a filter naming one case")]
    [DataRow(BenchRunner.IndentName, true, 0, DisplayName = "its name")]
    [DataRow("indent", true, 0, DisplayName = "part of its name")]
    [DataRow(null, true, 3, DisplayName = "no filter")]
    public async Task TheIndent_IsRun_WhenTheFilterSelectsIt(string? filter, bool indented, int cases)
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: filter));

        Assert.AreEqual(indented, report.Indent is not null);
        Assert.HasCount(cases, report.Cases);
    }

    // nothing of the project runs while a module of it does not load: a case of another module is refused with the problem, and not run.
    [TestMethod]
    public async Task AModuleThatDoesNotParse_IsAProblem_AndTheCasesOfTheOthersAreRefused()
    {
        var fileSystem = Files(("Broken.bas", Module("Broken", "Public Sub BenchBroken(", "End Sub")), ("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: "count"));

        StringAssert.StartsWith(report.Problems.Single(), "Broken:");
        var refused = report.Cases.Single();
        Assert.AreEqual("Cases.BenchCount", refused.Name);
        Assert.IsEmpty(refused.Runs);
        StringAssert.Contains(refused.Error, "Broken:");
    }

    // a syntax error in a branch of a #If that is excluded is in no code of the module, which loads: the cases run.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ASyntaxErrorInAnExcludedBranch_IsNoProblem_AndTheCasesRun()
    {
        var dead = Module("Dead", "Public Sub Helper()", "#If False Then", "Debug.Print 1 +", "#End If", "End Sub");
        var fileSystem = Files(("Dead.bas", dead), ("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(Runs: 1, Filter: "count"));

        Assert.IsEmpty(report.Problems, string.Join("; ", report.Problems));
        Assert.IsNull(report.Cases.Single().Error, report.Cases.Single().Error);
    }

    [TestMethod]
    public async Task TheSweep_IsWaitedFor_AndIsTimedFromTheFirstModuleLoaded()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var report = await Runner(fileSystem).RunAsync(await Load(fileSystem), new BenchOptions(ListOnly: true));

        Assert.IsTrue(report.Parse > TimeSpan.Zero && report.Symbols > TimeSpan.Zero && report.Load > TimeSpan.Zero);
        Assert.IsTrue(report.Sweep >= report.Load, "the sweep starts as modules load, and is over after they all are");
    }

    // ---- the command ----

    private static (BenchCommand Command, StringWriter Output, IConsoleMessageWriter Writer) Command(MockFileSystem fileSystem)
    {
        var output = new StringWriter();
        var writer = Substitute.For<IConsoleMessageWriter>();
        return (new BenchCommand(writer, fileSystem, TestProjectFileLoader.Of(fileSystem), Runner(fileSystem), output), output, writer);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheReport_IsThePhasesThenACaseALine()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var (command, output, _) = Command(fileSystem);

        var exit = await command.ExecuteAsync([Root, "--runs", "2", "--filter", "BenchCount"], CancellationToken.None);

        Assert.AreEqual(0, exit);
        var text = output.ToString();
        foreach (var phase in new[] { "parse", "symbols", "load", "sweep" })
        {
            StringAssert.Contains(text, phase);
        }

        var lines = text.Split(Environment.NewLine);
        var line = lines.Single(candidate => candidate.StartsWith("Cases.BenchCount", StringComparison.Ordinal));
        // the shape the bench job reads (.github/scripts/bench-figures.ps1): runs, fastest, median, then what the fastest run allocated, that less the
        // fixed cost, and its collections
        var shape = System.Text.RegularExpressions.Regex.Match(line,
            @"^Cases\.BenchCount\s+2\s+\d+\.\d{3} ms\s+\d+\.\d{3} ms\s+(?<gross>\d+) KB\s+(?<net>\d+) KB\s+\d+/\d+/\d+$");
        Assert.IsTrue(shape.Success, line);

        // the fixed cost is a line of its own, once: the net is the gross less it, never below zero, each rounded to a KB on its own.
        var fixedCost = System.Text.RegularExpressions.Regex.Match(lines.Single(candidate => candidate.StartsWith("fixed cost", StringComparison.Ordinal)),
            @"^fixed cost\s+(?<kb>\d+) KB\s");
        Assert.IsTrue(fixedCost.Success, text);
        var expected = Math.Max(0, long.Parse(shape.Groups["gross"].Value) - long.Parse(fixedCost.Groups["kb"].Value));
        Assert.IsLessThanOrEqualTo(1L, Math.Abs(long.Parse(shape.Groups["net"].Value) - expected), line);

        // the cases are warmed up by default, and the report says how
        var warmUp = text.Split(Environment.NewLine).Single(candidate => candidate.StartsWith("warm-up", StringComparison.Ordinal));
        StringAssert.EndsWith(warmUp, $" runs: {BenchWarmUp.UntilTheJitIsQuiet.Describe()}");
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task NoWarmUp_TimesEachCaseFromItsFirstRun_AndTheReportSaysSo()
    {
        var fileSystem = Files(("Counted.bas", Counted));
        var (command, output, _) = Command(fileSystem);

        // the case raises on its third call: with no warm-up, its first two runs are timed and the third fails.
        var exit = await command.ExecuteAsync([Root, "--runs", "3", "--no-warm-up"], CancellationToken.None);

        Assert.AreEqual(1, exit);
        var lines = output.ToString().Split(Environment.NewLine);
        StringAssert.Matches(lines.Single(candidate => candidate.StartsWith("warm-up", StringComparison.Ordinal)),
            new System.Text.RegularExpressions.Regex(@"^warm-up\s+none$"));
        StringAssert.Matches(lines.Single(candidate => candidate.StartsWith("Counted.BenchFailsOnItsThirdCall", StringComparison.Ordinal)),
            new System.Text.RegularExpressions.Regex(@"^Counted\.BenchFailsOnItsThirdCall\s+2\s+VBA00006 "));
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ACaseThatFails_IsReportedInItsLine_AndTheCommandSaysSoByItsExitCode()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var (command, output, _) = Command(fileSystem);

        Assert.AreEqual(1, await command.ExecuteAsync([Root, "--filter", "fails"], CancellationToken.None));
        StringAssert.Contains(output.ToString(), "Cases.BenchFails");
    }

    [TestMethod]
    public async Task APathThatIsNothing_IsAnError()
    {
        var (command, _, writer) = Command(Files());
        Assert.AreEqual(1, await command.ExecuteAsync([Path.Combine(Root, "nothing")], CancellationToken.None));
        writer.ReceivedWithAnyArgs().WriteMessage(default!);
    }

    // formatting is timed instead of the cases: a line for each module, with its lines and its edits, then the totals.
    [TestMethod]
    public async Task Formatting_IsAModuleALine_ThenTheTotals()
    {
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var (command, output, _) = Command(fileSystem);

        Assert.AreEqual(0, await command.ExecuteAsync([Root, "--format", "--runs", "1"], CancellationToken.None));

        var lines = output.ToString().Split(Environment.NewLine);
        Assert.AreEqual(1, lines.Count(line => line.StartsWith("Cases.bas", StringComparison.Ordinal)));
        Assert.AreEqual(1, lines.Count(line => line.StartsWith("Tally.cls", StringComparison.Ordinal)));
        foreach (var total in new[] { "total", "every alignment on", "cold, every alignment on" })
        {
            Assert.IsTrue(lines.Any(line => line.StartsWith(total + " ", StringComparison.Ordinal)), total);
        }

        Assert.IsFalse(lines.Any(line => line.Contains("Cases.BenchCount", StringComparison.Ordinal)), "no case is run");
    }

    [TestMethod]
    public async Task RunsThatAreNotPositive_AreRefused()
        => Assert.AreEqual(2, await Command(Files()).Command.ExecuteAsync([Root, "--runs", "0"], CancellationToken.None));

    // while the session runs, its current directory is the corpus folder, and the process's stays where it was: the test runs alone, so that a test that moves
    // the process's directory cannot make it fail.
    [TestMethod]
    [DoNotParallelize]
    public async Task TheBuiltInCorpus_LoadsWithoutAProblem_AndHasTheCasesThePlanNames()
    {
        // the corpus is extracted to the real file system, as rdc does it.
        var fileSystem = new System.IO.Abstractions.FileSystem();
        var output = new StringWriter();
        var command = new BenchCommand(Substitute.For<IConsoleMessageWriter>(), fileSystem, TestProjectFileLoader.Of(fileSystem),
            new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
                new RDCore.SDK.Runtime.Libraries.DirectoryLibrarySource(fileSystem, string.Empty)), output);
        var saved = Directory.GetCurrentDirectory();
        var corpus = Path.Combine(Path.GetTempPath(), "RDCore", "bench", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        try
        {
            Assert.AreEqual(0, await command.ExecuteAsync(["--list"], CancellationToken.None), output.ToString());

            // the run's session leaves the process's directory where it is, so Windows lets the command delete the corpus.
            Assert.AreEqual(saved, Directory.GetCurrentDirectory());
            Assert.IsFalse(Directory.Exists(corpus), corpus);
        }
        finally
        {
            Directory.SetCurrentDirectory(saved);
        }

        var text = output.ToString();
        foreach (var expected in new[]
        {
            "Numeric.BenchLongCounterDoubleSum", "Numeric.BenchDoubleSum", "Numeric.BenchLongArithmetic", "Numeric.BenchVariantSum",
            "Strings.BenchStringAssignment", "Strings.BenchStringConcatenation", "Arrays.BenchArrayFillAndSum",
            "Calls.BenchProcedureCalls", "Calls.BenchClassMemberCalls", "Calls.BenchStandardLibraryCalls",
            "Calls.BenchFactoryCalls", "Calls.BenchDefaultInstanceCalls", "Calls.BenchSiblingCalls",
            "Calls.BenchRecursion", "Strings.BenchStringBuilding", "Strings.BenchStringArguments", "Statements.BenchOnErrorResumeNext",
            "Numeric.BenchVariantTypedMix", "StdLib.BenchCStr", "StdLib.BenchLen", "StdLib.BenchFormat", "StdLib.BenchDateAdd",
            "Arrays.BenchRecordArray", "Arrays.BenchObjectArray", "Statements.BenchWithRecord", "Statements.BenchWithRecordInArray",
            "Calls.BenchRaiseEvent", "Calls.BenchBangAccess", "Calls.BenchFactoryWithFields", "Arrays.BenchArrayElementByRef",
        })
        {
            StringAssert.Contains(text, expected);
        }
    }

    // the bench job counts every case of the corpus in its group's total, so the reference data has the corpus's cases, each timed on both sides, and no
    // other (.github/scripts/bench-figures.ps1 fails the job otherwise).
    [TestMethod]
    public async Task TheReferenceData_HasAFigureOnBothSidesForEveryCaseOfTheBuiltInCorpus_AndNoOtherCase()
    {
        // the cases as rdc bench finds them (BenchRunner.CasesOf), among the members each module of the corpus declares: its parse alone, no session. The
        // members are read only when CasesOf asks for them, so a module that has no case by its kind is not parsed.
        var fileSystem = new MockFileSystem();
        var corpus = await Load(fileSystem, BenchCommand.ExtractCorpus(fileSystem));

        IEnumerable<RDCore.SDK.Model.Symbols.Abstract.Symbol> MembersOf(ProgramWorkspaceModule module)
        {
            var parse = new RDCore.Parsing.ModuleParser().Parse(corpus.DocumentOf(module), module.Source);
            var uri = RDCore.SDK.Model.Symbols.SymbolUri.Module(corpus.RootUri, module.Name);
            foreach (var member in new RDCore.Symbols.SyntaxTreeSymbolProvider(corpus.RootUri, uri, module.Type, parse,
                new RDCore.Symbols.IntrinsicSymbolResolver(), withImplicitDeclarations: false).ProvideSymbols())
            {
                yield return member;
            }
        }

        var listed = corpus.Modules
            .SelectMany(module => BenchRunner.CasesOf(module.Type, MembersOf(module)).Select(procedure => $"{module.Name}.{procedure.Name}"))
            .ToList();

        using var stream = typeof(BenchCommandTests).Assembly.GetManifestResourceStream("BenchReferenceData")!;
        using var reference = JsonDocument.Parse(stream);
        var figures = reference.RootElement.GetProperty("cases");

        static bool Timed(JsonElement figure, string side) => figure.TryGetProperty(side, out var time) && time.GetDouble() > 0;
        var missing = listed.Where(name => !(figures.TryGetProperty(name, out var figure) && Timed(figure, "msvba") && Timed(figure, "rdvba")));
        var other = figures.EnumerateObject().Select(figure => figure.Name).Except(listed);
        Assert.IsNotEmpty(listed);
        Assert.AreEqual(string.Empty, string.Join(", ", missing), "cases of the corpus with no figure on both sides");
        Assert.AreEqual(string.Empty, string.Join(", ", other), "cases of the reference data the corpus does not have");
    }

    // ---- rdc compilation ----

    [TestMethod]
    public async Task TheCompilationReport_SaysOfEachProcedureWhetherItIsCompiled_AndWhatKeepsItInTheInterpreter()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Cases.bas", Cases), ("Tally.cls", Tally));
        var output = new StringWriter();
        var command = new CompilationCommand(Substitute.For<IConsoleMessageWriter>(), fileSystem, TestProjectFileLoader.Of(fileSystem), Runner(fileSystem), output);

        Assert.AreEqual(0, await command.ExecuteAsync([Root], CancellationToken.None), output.ToString());

        var lines = output.ToString().Split(Environment.NewLine);
        StringAssert.StartsWith(lines.Single(line => line.Contains("Cases.BenchCount ", StringComparison.Ordinal)), "compiled");
        // a call statement compiled code does not make is a support call the interpreter runs, as the Raise is.
        StringAssert.StartsWith(lines.Single(line => line.Contains("Cases.BenchFails ", StringComparison.Ordinal)), "compiled");

        // a member of an object is called by compiled code, and so is the Set that gives the variable an object made with New: the interpreter runs nothing
        // of the procedure, and the report says nothing is run by it.
        var objectCall = lines.Single(line => line.Contains("Cases.BenchCallsAnObject ", StringComparison.Ordinal));
        StringAssert.StartsWith(objectCall, "compiled");
        Assert.IsFalse(objectCall.Contains("run by the interpreter", StringComparison.Ordinal), objectCall);

        // a member of a class is compiled as any procedure is, and the field of Me its one statement assigns is read and written where the object holds it.
        StringAssert.StartsWith(lines.Single(line => line.Contains("Tally.Add ", StringComparison.Ordinal)), "compiled");

        // a compiled procedure says what of it the interpreter runs, and where: the Stop, which the interpreter runs since it breaks the program
        // (RD-VBAL §3.5.6), counted from 1 in the file. The call of a member of an Object, bound late, that leaves out an argument is a support call (the
        // member found when it runs may declare another default): it is not stepped, and the report says so after what is.
        var stepping = lines.Single(line => line.Contains("Cases.CallsLateBoundInALoop ", StringComparison.Ordinal));
        StringAssert.StartsWith(stepping, "compiled");
        var handed = stepping.Split(" | ");
        Assert.HasCount(2, handed, stepping);
        StringAssert.Contains(handed[0], "run by the interpreter: ");
        var stopped = Array.IndexOf(Cases.Split("\r\n"), "        If T < 0 Then Stop") + 1;
        StringAssert.Contains(handed[0], $"(line {stopped})", stepping);
        var called = Array.IndexOf(Cases.Split("\r\n"), "        O.Bump") + 1;
        Assert.IsFalse(handed[0].Contains($"(line {called})", StringComparison.Ordinal), stepping);
        StringAssert.StartsWith(handed[1], "run by the interpreter as a support call: ");
        StringAssert.Contains(handed[1], $"(line {called})");
        StringAssert.Matches(output.ToString(), new System.Text.RegularExpressions.Regex(@"\d+ of \d+ procedures compiled\."));
    }

    // a call of a member of an Object, bound late, that names an argument or leaves one out is a statement the interpreter runs for compiled code (the
    // member found when it runs may name its parameters, or declare their defaults, otherwise): the report says so of each, and where, and steps nothing.
    // The Set of an object made with New is compiled code's, and the report says nothing of it.
    [TestMethod]
    public async Task TheCompilationReport_SaysWhichStatementsAreSupportCalls_AndWhere()
    {
        CompiledExecutionTests.RequirePayloads();
        string[] calling =
        [
            "Public Sub Calls()",
            "    Dim G As Gadget, O As Object, I As Long",
            "    For I = 1 To 3",
            "        Set G = New Gadget",
            "        Set O = G",
            "        O.Grow By:=I",
            "        O.Grow",
            "    Next",
            "End Sub",
        ];
        var fileSystem = Files(("Calling.bas", Module("Calling", calling)), ("Gadget.cls", ClassModule("Gadget",
            "Option Explicit",
            "Private mSize As Long",
            "Public Sub Grow(Optional ByVal By As Long = 1)",
            "    mSize = mSize + By",
            "End Sub")));
        var output = new StringWriter();
        var command = new CompilationCommand(Substitute.For<IConsoleMessageWriter>(), fileSystem, TestProjectFileLoader.Of(fileSystem), Runner(fileSystem), output);
        Assert.AreEqual(0, await command.ExecuteAsync([Root], CancellationToken.None), output.ToString());

        var calls = output.ToString().Split(Environment.NewLine).Single(line => line.Contains("Calling.Calls ", StringComparison.Ordinal));
        StringAssert.StartsWith(calls, "compiled");
        Assert.IsFalse(calls.Contains("run by the interpreter: ", StringComparison.Ordinal), calls);
        StringAssert.Contains(calls, "run by the interpreter as a support call: ");
        var source = Module("Calling", calling).Split("\r\n");
        foreach (var statement in new[] { "        O.Grow By:=I", "        O.Grow" })
        {
            StringAssert.Contains(calls, $"(line {Array.IndexOf(source, statement) + 1})", statement);
        }

        Assert.IsFalse(calls.Contains($"(line {Array.IndexOf(source, "        Set G = New Gadget") + 1})", StringComparison.Ordinal), calls);
    }

    // a reason names the code it is about as the module writes it: a Debug.Print, a ReDim and an assignment of an element of an array of the module, each
    // by the line it is on, and none by what the parser or the instructions call it. No reason is said twice of a procedure.
    [TestMethod]
    public async Task TheCompilationReport_QuotesTheCodeEachReasonIsAbout()
    {
        CompiledExecutionTests.RequirePayloads();
        string[] numbers =
        [
            "Private Values() As Long",
            "Public Sub PrintAll(ByVal Items As Collection)",
            "    Dim Item As Variant",
            "    For Each Item In Items",
            "        Debug.Print Item",
            "    Next",
            "End Sub",
            "Public Function Squares(ByVal N As Long) As Long()",
            "    Dim Index As Long",
            "    ReDim Values(1 To N)",
            "    For Index = 1 To N",
            "        Values(Index) = Index * Index",
            "    Next",
            "    Squares = Values",
            "End Function",
        ];
        var fileSystem = Files(("Numbers.bas", Module("Numbers", numbers)));
        var output = new StringWriter();
        var command = new CompilationCommand(Substitute.For<IConsoleMessageWriter>(), fileSystem, TestProjectFileLoader.Of(fileSystem), Runner(fileSystem),
            output);
        Assert.AreEqual(0, await command.ExecuteAsync([Root], CancellationToken.None), output.ToString());

        var report = output.ToString();
        foreach (var internalName in new[] { "ForEachOpener", "ForEachNext", "DebugPrint", "RedimDeclaration", "IndexExpressionNode", "Node" })
        {
            Assert.IsFalse(report.Contains(internalName, StringComparison.Ordinal), $"{internalName}: {report}");
        }

        var source = Module("Numbers", numbers).Split("\r\n");
        var quoted = System.Text.RegularExpressions.Regex.Matches(report, @": ([^:;|]+?) \(line (\d+)\)")
            .Select(match => (Code: match.Groups[1].Value, Line: int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)))
            .ToArray();
        Assert.IsNotEmpty(quoted, report);
        foreach (var (code, line) in quoted)
        {
            Assert.AreEqual(source[line - 1].Trim(), code, report);
        }

        foreach (var line in report.Split(Environment.NewLine))
        {
            var reasons = line.Split(" | ").SelectMany(handed => handed.Split("; ")).ToArray();
            Assert.HasCount(reasons.Length, reasons.Distinct(), line);
        }
    }

    // an Enum, a Type, a Const and a field are members of a module that are no procedure: the report says nothing of them - of an Enum a Property Get is
    // named as either, as an interface's PlayerType is. A Property Get and its Let are two.
    [TestMethod]
    public async Task TheCompilationReport_IsOfTheSubFunctionAndPropertyProcedures_Only()
    {
        CompiledExecutionTests.RequirePayloads();
        var fileSystem = Files(("Player.cls", ClassModule("Player",
            "Attribute VB_Exposed = True",
            "Option Explicit",
            "Public Enum PlayerType",
            "    HumanControlled",
            "    ComputerControlled",
            "End Enum",
            "Private Type State",
            "    Kind As PlayerType",
            "End Type",
            "Private Const Limit As Long = 3",
            "Private this As State",
            "Private mCount As Long",
            "Public Property Get PlayerType() As PlayerType",
            "End Property",
            "Public Property Get Count() As Long",
            "    Count = mCount",
            "End Property",
            "Public Property Let Count(ByVal Value As Long)",
            "    mCount = Value",
            "End Property",
            "Public Function Twice(ByVal N As Long) As Long",
            "    Twice = N * Limit",
            "End Function")));
        var output = new StringWriter();
        var command = new CompilationCommand(Substitute.For<IConsoleMessageWriter>(), fileSystem, TestProjectFileLoader.Of(fileSystem), Runner(fileSystem), output);
        Assert.AreEqual(0, await command.ExecuteAsync([Root], CancellationToken.None), output.ToString());

        var listed = output.ToString().Split(Environment.NewLine).Where(line => line.Contains("Player.", StringComparison.Ordinal)).ToArray();
        Assert.HasCount(4, listed, output.ToString());
        Assert.HasCount(1, listed.Where(line => line.Contains("Player.PlayerType ", StringComparison.Ordinal)), output.ToString());
        Assert.HasCount(2, listed.Where(line => line.Contains("Player.Count ", StringComparison.Ordinal)), output.ToString());
        Assert.HasCount(1, listed.Where(line => line.Contains("Player.Twice ", StringComparison.Ordinal)), output.ToString());
        StringAssert.Contains(output.ToString(), " of 4 procedures compiled.");
    }

    [TestMethod]
    public void EveryReasonAProcedureIsNotCompiled_IsWordedInEnglishAndInFrench()
    {
        foreach (var kind in Enum.GetValues<RDCore.Runtime.Compiled.IneligibilityKind>())
        {
            foreach (var culture in new[] { "en", "fr" })
            {
                var wording = RDCore.CLI.Resources.ResourceManager.GetString($"Compilation_Reason_{kind}", System.Globalization.CultureInfo.GetCultureInfo(culture));
                Assert.IsFalse(string.IsNullOrWhiteSpace(wording), $"{kind} ({culture})");
            }
        }
    }
}
