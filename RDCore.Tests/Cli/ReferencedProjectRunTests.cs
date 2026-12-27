using System.IO.Abstractions.TestingHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Commands;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli.Repl;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>RD-VBAL §2.2.3.2</strong>, <strong>MS-VBAL §4.1</strong>: <c>rdc run</c> loads the projects of the workspace that the project references, as the
/// language server defines them in its session, and runs their code. A reference that names no project of the workspace, or more than one, refuses the run,
/// naming the reference. A referencing project uses the default instance of an exposed class as Excel does (oracle xproj-default-instance).
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §2.2.3.2 RDCoreReference")]
public sealed class ReferencedProjectRunTests
{
    internal static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-refrun-ws");

    private static readonly string Greetings = ModuleWorkspace.StandardModule("Greetings", "Option Explicit",
        "Public Function Greeting(ByVal Name As String) As String", "    Greeting = \"ahoy \" & Name", "End Function");

    private static readonly string GridCoord = ModuleWorkspace.ClassModule("GridCoord",
        "Attribute VB_Creatable = True", "Attribute VB_Exposed = True", "Option Explicit",
        "Public X As Long", "Public Function Moved(ByVal By As Long) As Long", "    Moved = X + By", "End Function");

    private static readonly string Program = ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()",
        "    Debug.Print Greeting(\"crew\")", "    Dim c As GridCoord", "    Set c = New GridCoord", "    c.X = 4", "    Debug.Print c.Moved(3)", "End Sub");

    // what the program prints: the referenced project's function, then its class's.
    internal static readonly string[] Printed = ["ahoy crew", "7"];

    // a workspace under root of the folders the .rdworkspace lists (none: no .rdworkspace), each folder a project: its name, the projects it references,
    // and its modules.
    internal static void WriteWorkspace(MockFileSystem fileSystem, string root, IReadOnlyList<string>? listed,
        params (string Folder, string Name, string[] References, (string File, string Text)[] Modules)[] projects)
    {
        fileSystem.Directory.CreateDirectory(root);
        if (listed is not null)
        {
            fileSystem.File.WriteAllText(Path.Combine(root, WorkspaceFile.FileName),
                $$"""{ "Folders": [ {{string.Join(", ", listed.Select(folder => $"\"{folder}\""))}} ] }""");
        }

        foreach (var (folder, name, references, modules) in projects)
        {
            var path = Path.Combine(root, folder);
            fileSystem.Directory.CreateDirectory(path);
            foreach (var (file, text) in modules)
            {
                fileSystem.File.WriteAllText(Path.Combine(path, file), text);
            }

            var listedModules = string.Join(", ", modules.Select(module => $$"""{ "RelativeUri": "{{module.File}}" }"""));
            var listedReferences = string.Join(", ", references.Select(reference => $$"""{ "Name": "{{reference}}", "IsProject": true }"""));
            fileSystem.File.WriteAllText(Path.Combine(path, ProjectFile.FileName), $$"""
                { "Version": "1.3", "ProjectInfo": { "Name": "{{name}}", "Modules": [ {{listedModules}} ], "References": [ {{listedReferences}} ] } }
                """);
        }
    }

    // NavalConsole, whose Program calls into NavalLib, which it references; and the folders of more projects. The project that runs is under root's
    // NavalConsole.
    internal static void WriteNavalWorkspace(MockFileSystem fileSystem, string root,
        params (string Folder, string Name, string[] References, (string File, string Text)[] Modules)[] more)
        => WriteWorkspace(fileSystem, root, ["NavalConsole", "NavalLib", .. more.Select(each => each.Folder)],
        [
            ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", Program)]),
            ("NavalLib", "NavalLib", [], [("Greetings.bas", Greetings), ("GridCoord.cls", GridCoord)]),
            .. more,
        ]);

    private static MockFileSystem Naval(params (string Folder, string Name, string[] References, (string File, string Text)[] Modules)[] more)
    {
        var fileSystem = new MockFileSystem();
        WriteNavalWorkspace(fileSystem, Root, more);
        return fileSystem;
    }

    // rdc run of the project at a path, by default NavalConsole, by an engine, by default the suite's: its exit code, the lines it printed, and its error
    // output.
    internal static async Task<(int Exit, string[] Output, string Error)> RunAsync(
        MockFileSystem fileSystem, string? path = null, VBExecutionEngine? engine = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var profile = engine is { } pinned ? RuntimeEnvironmentProfile.Default with { ExecutionEngine = pinned }
            : RuntimeEnvironmentProfile.Default;
        var runner = new BenchRunner(profile, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
            new DirectoryLibrarySource(fileSystem, string.Empty));
        var command = new RunCommand(fileSystem, TestProjectFileLoader.Of(fileSystem), runner, Substitute.For<IErrorDetailsRecorder>(), output, error,
            new ScriptedKeys(interactive: false), Options.Create(new AppOptions()));
        var exit = await command.ExecuteAsync([path ?? Path.Combine(Root, "NavalConsole")], CancellationToken.None);
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToArray();
        return (exit, lines, error.ToString());
    }

    [TestMethod]
    public async Task ARunOfAProjectThatReferencesAProjectOfTheWorkspace_RunsTheReferencedProjectsCode()
    {
        var (exit, output, error) = await RunAsync(Naval());

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(Printed, output, string.Join("|", output));
    }

    private static readonly string Ship = ModuleWorkspace.ClassModule("Ship",
        "Attribute VB_Creatable = True", "Attribute VB_Exposed = True", "Option Explicit", "Public Name As String");

    private static readonly string Soundings = ModuleWorkspace.StandardModule("Soundings", "Option Explicit",
        "Public Ticks As Long", "Public Function Depth() As Long", "    Ticks = Ticks + 1", "    Depth = 10 * Ticks", "End Function");

    // MS-VBAL §4.1: a project's code uses the projects it references, whoever references it. NavalLib's Fleet makes a Ship of NavalCharts and calls its
    // Depth; NavalConsole, which references NavalLib only, prints what Fleet gives.
    private static MockFileSystem Chain(string program)
    {
        var fleet = ModuleWorkspace.StandardModule("Fleet", "Option Explicit", "Public Function Flagship() As String", "    Dim s As New Ship",
            "    s.Name = \"Bounty\"", "    Flagship = s.Name & \" \" & Depth()", "End Function");
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["NavalConsole", "NavalLib", "NavalCharts"],
            ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", program)]),
            ("NavalLib", "NavalLib", ["NavalCharts"], [("Fleet.bas", fleet)]),
            ("NavalCharts", "NavalCharts", [], [("Ship.cls", Ship), ("Soundings.bas", Soundings)]));
        return fileSystem;
    }

    private static string MainOf(params string[] lines)
        => ModuleWorkspace.StandardModule("Program", ["Option Explicit", "Public Sub Main()", .. lines, "End Sub"]);

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AReferencedProjectsCode_ThatUsesTheClassAndProcedureOfItsOwnReference_RunsInTheProjectsRun(VBExecutionEngine engine)
    {
        var (exit, output, error) = await RunAsync(Chain(MainOf("    Debug.Print Flagship()", "    Debug.Print Flagship()")), engine: engine);

        Assert.AreEqual(0, exit, $"{engine}: {error}");
        CollectionAssert.AreEqual(new[] { "Bounty 10", "Bounty 20" }, output, $"{engine}: {string.Join("|", output)}");
    }

    // MS-VBAL §4.1: a project's references are its own. NavalConsole does not reference NavalCharts, so neither its class nor its procedure is a name of
    // NavalConsole's code, though NavalLib's code uses them in the same session.
    [TestMethod]
    [DataRow("    Dim s As NavalCharts.Ship", "NavalCharts", DisplayName = "a class, qualified with the project")]
    [DataRow("    Dim s As New Ship", "Ship", DisplayName = "a class")]
    [DataRow("    Debug.Print Depth()", "Depth", DisplayName = "a procedure")]
    [DataRow("    Debug.Print NavalCharts.Soundings.Depth()", "NavalCharts", DisplayName = "a procedure, qualified with the project")]
    public async Task AProjectTheReferencedProjectReferences_IsNoNameOfTheProjectsCode_InTheRun(string line, string named)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var (exit, output, error) = await RunAsync(Chain(MainOf(line)), engine: engine);

            Assert.AreNotEqual(0, exit, $"{engine}: {string.Join("|", output)}");
            Assert.IsEmpty(output, $"{engine}: the program does not run");
            StringAssert.Contains(error, named, $"{engine}: the refusal names it");
            Assert.IsFalse(error.Contains("NavalLib.", StringComparison.Ordinal), $"{engine}: NavalLib's own code loads: {error}");
        }
    }

    // MS-VBAL §4.1: two projects that reference one project share it. NavalLib and NavalCrew each tick the one NavalCharts counter, which is defined once:
    // a second definition would count again from 0.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AProjectTwoReferencedProjectsReference_IsDefinedOnce_AndSharedByBoth(VBExecutionEngine engine)
    {
        var lib = ModuleWorkspace.StandardModule("Fleet", "Option Explicit", "Public Function PingLib() As Long", "    PingLib = Depth()", "End Function");
        var crew = ModuleWorkspace.StandardModule("Roster", "Option Explicit", "Public Function PingCrew() As Long", "    PingCrew = Depth()", "End Function");
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["NavalConsole", "NavalLib", "NavalCrew", "NavalCharts"],
            ("NavalConsole", "NavalConsole", ["NavalLib", "NavalCrew"],
                [("Program.bas", MainOf("    Debug.Print PingLib()", "    Debug.Print PingCrew()", "    Debug.Print PingLib()"))]),
            ("NavalLib", "NavalLib", ["NavalCharts"], [("Fleet.bas", lib)]),
            ("NavalCrew", "NavalCrew", ["NavalCharts"], [("Roster.bas", crew)]),
            ("NavalCharts", "NavalCharts", [], [("Soundings.bas", Soundings)]));

        var (exit, output, error) = await RunAsync(fileSystem, engine: engine);

        Assert.AreEqual(0, exit, $"{engine}: {error}");
        CollectionAssert.AreEqual(new[] { "10", "20", "30" }, output, $"{engine}: {string.Join("|", output)}");
    }

    // MS-VBAL §4.1: the environment host composes its session with the projects the project references and those they reference in turn, each once: an
    // F5 run from an editor runs what rdc run does. NavalLib's Fleet uses the class and the procedure of NavalCharts, which NavalConsole does not reference.
    [TestMethod]
    public async Task TheHostsSession_IsComposedWithTheProjectsAReferencedProjectReferences_EachOnce()
    {
        var fileSystem = Chain(MainOf("    Debug.Print Flagship()"));
        var root = Path.Combine(Root, "NavalConsole");
        var project = await TestProjectFileLoader.Of(fileSystem).LoadAsync(root, CancellationToken.None);

        var referenced = await RDCore.Symbols.ProjectReferenceTree.OfHostAsync(
            fileSystem, TestProjectFileLoader.Of(fileSystem), root, project.ProjectInfo, NullLogger.Instance);

        CollectionAssert.AreEqual(new[] { "NavalLib", "NavalCharts" }, referenced.Select(each => each.Name).ToArray());
    }

    // MS-VBAL §5.6.4: a variable declared As a class of the referenced project is typed with that class: a call of its member, TypeName, TypeOf and an
    // argument of a ByVal parameter of that class see the class, on each engine.
    [TestMethod]
    public async Task AVariableOfAClassOfAReferencedProject_IsTypedWithTheClass_OnEachEngine()
    {
        var program = ModuleWorkspace.StandardModule("Program", "Option Explicit",
            "Private Function Take(ByVal g As GridCoord) As Long", "    Take = g.Moved(1)", "End Function",
            "Public Sub Main()", "    Dim c As GridCoord", "    Set c = New GridCoord", "    c.X = 4", "    Debug.Print c.Moved(3)",
            "    Debug.Print TypeName(c)", "    Debug.Print TypeOf c Is GridCoord", "    Debug.Print Take(c)", "End Sub");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var fileSystem = new MockFileSystem();
            WriteWorkspace(fileSystem, Root, ["NavalConsole", "NavalLib"],
                ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", program)]),
                ("NavalLib", "NavalLib", [], [("Greetings.bas", Greetings), ("GridCoord.cls", GridCoord)]));

            var (exit, output, error) = await RunAsync(fileSystem, engine: engine);

            Assert.AreEqual(0, exit, $"{engine}: {error}");
            CollectionAssert.AreEqual(new[] { "7", "GridCoord", "True", "5" }, output, $"{engine}: {string.Join("|", output)}");
        }
    }

    // ProjA's exposed or private class Foo with a default instance, and its Factory; ProjB, which references ProjA, prints what UseIt.Probe gives.
    private static MockFileSystem DefaultInstanceWorkspace(bool exposed, string probe)
    {
        var foo = ModuleWorkspace.ClassModule("Foo", "Attribute VB_PredeclaredId = True", $"Attribute VB_Exposed = {(exposed ? "True" : "False")}",
            "Option Explicit", "Public Total As Long", "Public Sub Reset()", "    Total = 0", "End Sub");
        var fac = ModuleWorkspace.StandardModule("Fac", "Option Explicit", "Public Function Factory() As Foo", "    Set Factory = New Foo", "End Function");
        var useIt = ModuleWorkspace.StandardModule("UseIt", ["Option Explicit", "Public Function Probe() As String", .. probe.Split('|'), "End Function",
            "Public Sub Main()", "    Debug.Print Probe()", "End Sub"]);
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["ProjA", "ProjB"],
            ("ProjA", "ProjA", [], [("Foo.cls", foo), ("Fac.bas", fac)]), ("ProjB", "ProjB", ["ProjA"], [("UseIt.bas", useIt)]));
        return fileSystem;
    }

    // MS-VBAL §5.2.4.1.1, §5.6.10: a project that references another uses the default instance of its exposed class, qualified with the project's name or
    // not, as a qualifier and as a value, and its state is the one instance's; a variable of the class, and an object its project makes. Each row is what
    // Excel compiles and runs (oracle xproj-default-instance, rows D01-D04 and C01-C03), on each engine.
    [TestMethod]
    [DataRow("    Foo.Reset|    Probe = \"called\"", "called", DisplayName = "D01 a qualifier")]
    [DataRow("    ProjA.Foo.Reset|    Probe = \"called\"", "called", DisplayName = "D02 a qualifier, qualified with its project")]
    [DataRow("    Dim x As Object|    Set x = Foo|    Probe = TypeName(x)", "Foo", DisplayName = "D03 a value")]
    [DataRow("    Foo.Total = 3|    Probe = CStr(Foo.Total)", "3", DisplayName = "D04 its state")]
    [DataRow("    Dim f As Foo|    Probe = TypeName(f)", "Nothing", DisplayName = "C01 a variable of the class")]
    [DataRow("    Dim f As ProjA.Foo|    Probe = TypeName(f)", "Nothing", DisplayName = "C02 a variable of the class, qualified with its project")]
    [DataRow("    Probe = TypeName(ProjA.Factory)", "Foo", DisplayName = "C03 an object its project makes")]
    public async Task AReferencingProject_UsesTheDefaultInstanceOfAnExposedClass_AsExcelDoes(string probe, string printed)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var (exit, output, error) = await RunAsync(DefaultInstanceWorkspace(exposed: true, probe), Path.Combine(Root, "ProjB"), engine);

            Assert.AreEqual(0, exit, $"{engine}: {error}");
            CollectionAssert.AreEqual(new[] { printed }, output, $"{engine}: {string.Join("|", output)}");
        }
    }

    // MS-VBAL §5.2.4.1.1: a class that is not exposed is no name of a project that references its project, nor is its default instance.
    [TestMethod]
    [DataRow("    Foo.Reset|    Probe = \"called\"", DisplayName = "D01 a qualifier")]
    [DataRow("    Dim x As Object|    Set x = Foo|    Probe = TypeName(x)", DisplayName = "D03 a value")]
    public async Task AReferencingProject_DoesNotSeeTheDefaultInstanceOfAClassThatIsNotExposed(string probe)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var (exit, output, error) = await RunAsync(DefaultInstanceWorkspace(exposed: false, probe), Path.Combine(Root, "ProjB"), engine);

            Assert.AreNotEqual(0, exit, $"{engine}: {string.Join("|", output)}");
            Assert.IsEmpty(output, $"{engine}: ProjB does not run");
            StringAssert.Contains(error, "Foo", $"{engine}: the refusal names the class");
        }
    }

    // MS-VBAL §5.2.4.1.1, §5.6.11: a class a referenced project does not expose is a class of its own project's code: its default instance, a New of it, and
    // Me in it are that class, and not a class of the referencing project with the same name.
    [TestMethod]
    public async Task AClassAReferencedProjectDoesNotExpose_IsAClassOfItsOwnCode_AndNotTheSessionsNamesake()
    {
        var fleet = ModuleWorkspace.ClassModule("Fleet", "Attribute VB_PredeclaredId = True", "Attribute VB_Exposed = False", "Option Explicit",
            "Private mSize As Long",
            "Public Function Create(ByVal Size As Long) As Fleet", "    With New Fleet", "        .Init Size", "        Set Create = .Self", "    End With",
            "End Function",
            "Public Sub Init(ByVal Size As Long)", "    mSize = Size", "End Sub",
            "Public Property Get Self() As Fleet", "    Set Self = Me", "End Property",
            "Public Property Get Size() As Long", "    Size = mSize", "End Property");
        var ports = ModuleWorkspace.StandardModule("Ports", "Option Explicit", "Public Function FleetSize() As Long", "    FleetSize = Fleet.Create(5).Size",
            "End Function");
        var namesake = ModuleWorkspace.ClassModule("Fleet", "Option Explicit", "Public Property Get Kind() As String", "    Kind = \"own\"", "End Property");
        var program = ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()", "    Debug.Print FleetSize()", "End Sub");
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["NavalConsole", "NavalLib"],
            ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", program), ("Fleet.cls", namesake)]),
            ("NavalLib", "NavalLib", [], [("Fleet.cls", fleet), ("Ports.bas", ports)]));

        var (exit, output, error) = await RunAsync(fileSystem);

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(new[] { "5" }, output, string.Join("|", output));
    }

    // MS-VBAL §5.2.4.2, §5.6.4: the interface a class of a referenced project implements is the class of that project that its Implements directive names,
    // exposed or not, whatever class the referencing project has of the same name: the call through the interface reaches the class's own IFoo_Run.
    [TestMethod]
    [DataRow(false, DisplayName = "The session has no class of that name")]
    [DataRow(true, DisplayName = "The session has an interface of that name, implemented by a class of its own")]
    public async Task AClassOfAReferencedProject_IsCalledThroughTheInterfaceItsProjectDoesNotExpose(bool sessionHasItsOwn)
    {
        var interfaceOfLib = ModuleWorkspace.ClassModule("IFoo", "Attribute VB_Exposed = False", "Option Explicit", "Public Sub Run()", "End Sub");
        var widget = ModuleWorkspace.ClassModule("Widget", "Attribute VB_Exposed = True", "Attribute VB_Creatable = True", "Option Explicit",
            "Implements IFoo",
            "Private Sub IFoo_Run()", "    Debug.Print \"library widget\"", "End Sub",
            "Public Sub Go()", "    Dim f As IFoo", "    Set f = Me", "    f.Run", "End Sub");
        var interfaceOfSession = ModuleWorkspace.ClassModule("IFoo", "Option Explicit", "Public Sub Run()", "End Sub");
        var impl = ModuleWorkspace.ClassModule("Impl", "Option Explicit", "Implements IFoo",
            "Private Sub IFoo_Run()", "    Debug.Print \"session impl\"", "End Sub");
        string[] ownCall = ["    Dim f As IFoo", "    Set f = New Impl", "    f.Run"];
        var program = ModuleWorkspace.StandardModule("Program", ["Option Explicit", "Public Sub Main()", "    Dim w As New Widget", "    w.Go",
            .. sessionHasItsOwn ? ownCall : [], "End Sub"]);
        (string File, string Text)[] consoleModules = sessionHasItsOwn
            ? [("Program.bas", program), ("IFoo.cls", interfaceOfSession), ("Impl.cls", impl)]
            : [("Program.bas", program)];
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["NavalConsole", "NavalLib"],
            ("NavalConsole", "NavalConsole", ["NavalLib"], consoleModules),
            ("NavalLib", "NavalLib", [], [("IFoo.cls", interfaceOfLib), ("Widget.cls", widget)]));

        var (exit, output, error) = await RunAsync(fileSystem);

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(sessionHasItsOwn ? new[] { "library widget", "session impl" } : new[] { "library widget" }, output, string.Join("|", output));
    }

    [TestMethod]
    public async Task AReferenceThatNoProjectOfTheWorkspaceHas_RefusesTheRun_NamingTheReference()
    {
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["NavalConsole"], ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", Program)]));

        var (exit, output, error) = await RunAsync(fileSystem);

        Assert.AreEqual(ProgramRunner.Refused, exit);
        Assert.IsEmpty(output);
        StringAssert.Contains(error, "The project NavalConsole references the project NavalLib: no project of the workspace has that name.");
    }

    // a project file that cannot be read refuses the run of a program that references it, and says which file it is; it is nothing to a program that does not.
    [TestMethod]
    [DataRow("OldNavalLib", false, DisplayName = "a project the program does not reference")]
    [DataRow("NavalLib", true, DisplayName = "the project it references")]
    public async Task AProjectFileThatCannotBeRead_RefusesTheRun_OnlyOfAProgramThatReferencesIt(string folder, bool isRefused)
    {
        var fileSystem = Naval(("OldNavalLib", "OldNavalLib", [], []));
        var unreadable = Path.Combine(Root, folder, ProjectFile.FileName);
        fileSystem.File.WriteAllText(unreadable, "no project");

        var (exit, output, error) = await RunAsync(fileSystem);

        Assert.AreEqual(isRefused ? ProgramRunner.Refused : 0, exit, error);
        CollectionAssert.AreEqual(isRefused ? [] : Printed, output, string.Join("|", output));
        Assert.AreEqual(isRefused, error.Contains(unreadable, StringComparison.OrdinalIgnoreCase), error);
    }

    [TestMethod]
    public async Task AReferenceToANameTwoProjectsOfTheWorkspaceHave_RefusesTheRun_NamingTheReference()
    {
        var (exit, output, error) = await RunAsync(Naval(("OldNavalLib", "navallib", [], [("Greetings.bas", Greetings)])));

        Assert.AreEqual(ProgramRunner.Refused, exit);
        Assert.IsEmpty(output);
        StringAssert.Contains(error, "The project NavalConsole references the project NavalLib: more than one project of the workspace has that name");
    }

    // a test project of the program: it references the program, and has a Main of its own; with a module that does not load, nothing of a session it is
    // loaded into runs (AModuleOfAReferencedProjectThatDoesNotLoad_RefusesTheRun_NamedAsOfItsProject).
    private static (string Folder, string Name, string[] References, (string File, string Text)[] Modules) NavalTests()
    {
        var program = ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()", "    Debug.Print \"the tests ran\"", "End Sub");
        var broken = ModuleWorkspace.StandardModule("Broken", "Option Explicit", "Public Sub Go()", "    Undeclared = 1", "End Sub");
        return ("NavalConsole.Tests", "NavalConsole.Tests", ["NavalConsole"],
            [("Program.bas", program), ("Broken.bas", broken)]);
    }

    // RD-VBAL §2.2.3: the root of a workspace is no project. A run of it runs the primary project, the first folder its .rdworkspace lists, with the
    // projects that one references: a project of the workspace that it does not reference is analyzed, and is not loaded into its session.
    [TestMethod]
    public async Task ARunOfTheWorkspaceRoot_RunsTheFirstProjectItLists_WithOnlyTheProjectsThatOneReferences()
    {
        var (exit, output, error) = await RunAsync(Naval(NavalTests()), Root);

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(Printed, output, string.Join("|", output));
    }

    [TestMethod]
    public async Task ARunOfTheWorkspaceRoot_RunsTheProjectItListsFirst_InTheOrderOfItsWorkspaceFile()
    {
        var tools = ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()", "    Debug.Print Greeting(\"tools\")", "End Sub");
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["NavalTools", "NavalConsole", "NavalLib"],
            ("NavalTools", "NavalTools", ["NavalLib"], [("Program.bas", tools)]),
            ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", Program)]),
            ("NavalLib", "NavalLib", [], [("Greetings.bas", Greetings), ("GridCoord.cls", GridCoord)]));

        var (exit, output, error) = await RunAsync(fileSystem, Root);

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(new[] { "ahoy tools" }, output, string.Join("|", output));
    }

    // the root's own modules are no project either: a workspace that loads none of the folders it lists has none to run, and says why for each.
    [TestMethod]
    public async Task ARunOfAWorkspaceRootThatLoadsNoFolder_IsRefused_NamingEachEntryItDoesNotLoad()
    {
        var program = ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()", "    Debug.Print \"ran\"", "End Sub");
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["NotThere"], ("NavalConsole", "NavalConsole", [], [("Program.bas", program)]));

        var (exit, output, error) = await RunAsync(fileSystem, Root);

        Assert.AreEqual(ProgramRunner.Refused, exit);
        Assert.IsEmpty(output);
        StringAssert.Contains(error, "NotThere");
    }

    // with no .rdworkspace, the folder is a workspace of its one project: a reference to another project names none.
    [TestMethod]
    public async Task AProjectWithNoWorkspaceFile_ThatReferencesAProject_IsRefused()
    {
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, listed: null,
            ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", Program)]),
            ("NavalLib", "NavalLib", [], [("Greetings.bas", Greetings), ("GridCoord.cls", GridCoord)]));

        var (exit, _, error) = await RunAsync(fileSystem);

        Assert.AreEqual(ProgramRunner.Refused, exit);
        StringAssert.Contains(error, "no project of the workspace has that name");
    }

    // RD-VBAL §2.6.1: nothing of the project runs while a module of a project it references does not load; the module is named as of its project.
    [TestMethod]
    public async Task AModuleOfAReferencedProjectThatDoesNotLoad_RefusesTheRun_NamedAsOfItsProject()
    {
        var broken = ModuleWorkspace.StandardModule("Broken", "Option Explicit", "Public Sub Go()", "    Undeclared = 1", "End Sub");
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["NavalConsole", "NavalLib"],
            ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", Program)]),
            ("NavalLib", "NavalLib", [], [("Greetings.bas", Greetings), ("GridCoord.cls", GridCoord), ("Broken.bas", broken)]));

        var (exit, output, error) = await RunAsync(fileSystem);

        Assert.AreEqual(ProgramRunner.Refused, exit);
        Assert.IsEmpty(output);
        StringAssert.Contains(error, "NavalLib.Broken: ");
    }

    // MS-VBAL §4.2: a module's name is not the project name of a project its project references.
    [TestMethod]
    public async Task AModuleNamedAsAReferencedProject_DoesNotLoad_AndRefusesTheRun()
    {
        var named = ModuleWorkspace.StandardModule("NavalLib", "Option Explicit", "Public Sub Go()", "End Sub");
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["NavalConsole", "NavalLib"],
            ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", Program), ("NavalLib.bas", named)]),
            ("NavalLib", "NavalLib", [], [("Greetings.bas", Greetings), ("GridCoord.cls", GridCoord)]));

        var (exit, output, error) = await RunAsync(fileSystem);

        Assert.AreEqual(ProgramRunner.Refused, exit);
        Assert.IsEmpty(output);
        StringAssert.Contains(error, NameConflicts);
    }

    // the standard library is referenced by every project, a referenced one too.
    [TestMethod]
    public async Task AModuleOfAReferencedProject_NamedAsTheStandardLibrary_RefusesTheRun_NamedAsOfItsProject()
    {
        var named = ModuleWorkspace.StandardModule("VBA", "Option Explicit", "Public Sub Go()", "End Sub");
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["NavalConsole", "NavalLib"],
            ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", Program)]),
            ("NavalLib", "NavalLib", [], [("Greetings.bas", Greetings), ("GridCoord.cls", GridCoord), ("VBA.bas", named)]));

        var (exit, output, error) = await RunAsync(fileSystem);

        Assert.AreEqual(ProgramRunner.Refused, exit);
        Assert.IsEmpty(output);
        StringAssert.Contains(error, "NavalLib.VBA: ");
        StringAssert.Contains(error, NameConflicts);
    }

    // RD-VBAL §2.3.1.2: a project and a library of one name are one name referenced twice. The library comes first and the source has none: the name has no
    // precedence among the references (ReferencedLibraries.Priorities), so the project gives the project that references it no names, as the language
    // server gives none (ReferencedProjectService.ProjectsReferencedBy): its class is no name the run binds.
    [TestMethod]
    public async Task AReferencedProjectOfTheNameOfALibraryThatDoesNotLoad_GivesNoNames_AsTheLanguageServerGivesNone()
    {
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["NavalConsole", "NavalLib"],
            ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", Program)]),
            ("NavalLib", "NavalLib", [], [("Greetings.bas", Greetings), ("GridCoord.cls", GridCoord)]));
        fileSystem.File.WriteAllText(Path.Combine(Root, "NavalConsole", ProjectFile.FileName), """
            { "Version": "1.3", "ProjectInfo": { "Name": "NavalConsole", "Modules": [ { "RelativeUri": "Program.bas" } ],
              "References": [ { "Name": "NavalLib" }, { "Name": "NavalLib", "IsProject": true } ] } }
            """);

        var (exit, output, error) = await RunAsync(fileSystem);

        Assert.AreEqual(ProgramRunner.Refused, exit);
        Assert.IsEmpty(output);
        StringAssert.Contains(error, "The declared type 'GridCoord' could not be resolved.");
        StringAssert.Contains(error, "Variable not defined: Greeting");
    }

    private const string NameConflicts = "Name conflicts with existing module, project, or object library";

    // App, which references Lib, each with the project constant X as given (null: none): what the #If of each reads X as, as the program prints it.
    private static async Task<string[]> RunWithConstantsAsync(string? appX, string? libX, VBExecutionEngine engine)
    {
        static string Which(string module, string project) => ModuleWorkspace.StandardModule(module, "Option Explicit",
            "Public Function Which() As String", "#If X = 1 Then", $"    Which = \"{project} X=1\"", "#ElseIf X = 2 Then",
            $"    Which = \"{project} X=2\"", "#Else", $"    Which = \"{project} none\"", "#End If", "End Function");
        var program = ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()", "    Debug.Print AppMod.Which()",
            "    Debug.Print LibMod.Which()", "End Sub");
        var fileSystem = new MockFileSystem();
        WriteWorkspace(fileSystem, Root, ["App", "Lib"],
            ("App", "App", ["Lib"], [("Program.bas", program), ("AppMod.bas", Which("AppMod", "app"))]),
            ("Lib", "Lib", [], [("LibMod.bas", Which("LibMod", "lib"))]));
        foreach (var (folder, x) in new[] { ("App", appX), ("Lib", libX) })
        {
            if (x is null)
            {
                continue;
            }

            var path = Path.Combine(Root, folder, ProjectFile.FileName);
            var text = fileSystem.File.ReadAllText(path);
            var withConstant = text.Replace("\"ProjectInfo\": {", $"\"ProjectInfo\": {{ \"PrecompilerConstants\": {{ \"X\": \"{x}\" }},");
            Assert.AreNotEqual(text, withConstant, "the fixture declares the constant");
            fileSystem.File.WriteAllText(path, withConstant);
        }

        var (exit, output, error) = await RunAsync(fileSystem, Path.Combine(Root, "App"), engine);
        Assert.AreEqual(0, exit, $"{engine}: {error}");
        return output;
    }

    // MS-VBAL §3.4.1: each project compiles its modules with its own conditional-compilation arguments: the project constant of the project a module belongs
    // to is the one its #If reads, and the constants of the project that runs are not those of the project it references, nor the other way round.
    [TestMethod]
    [DataRow(null, "1", "app none|lib X=1", DisplayName = "the referenced project defines it, and the running project does not")]
    [DataRow("1", null, "app X=1|lib none", DisplayName = "the running project defines it, and the referenced project does not")]
    [DataRow("1", "2", "app X=1|lib X=2", DisplayName = "both define it, with different values")]
    [DataRow("2", "1", "app X=2|lib X=1", DisplayName = "both define it, the other way round")]
    [DataRow("0", "1", "app none|lib X=1", DisplayName = "the running project defines it as 0")]
    public async Task AnIf_IsEvaluatedWithTheConstantsOfTheProjectOfItsModule(string? appX, string? libX, string printed)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var output = await RunWithConstantsAsync(appX, libX, engine);

            CollectionAssert.AreEqual(printed.Split('|'), output, $"{engine}: {string.Join("|", output)}");
        }
    }

    // MS-VBAL §3.4: a name written in a branch that is not live is in no code, so it is not checked: the branch is live or dead by the constant of the
    // project of its module, so a referenced project that sets X = 0 hides a bare reserved name from the project that runs and sets X = 1, and one that sets
    // X = 1 does not.
    [TestMethod]
    [DataRow("0", true, DisplayName = "the referenced project's constant makes the branch dead: it loads and runs")]
    [DataRow("1", false, DisplayName = "the referenced project's constant makes the branch live: the bare reserved name is refused")]
    public async Task AReservedNameInABranch_IsCheckedByTheConstantOfTheProjectOfItsModule(string libX, bool runs)
    {
        var lib = ModuleWorkspace.StandardModule("LibMod", "Option Explicit", "Public Function Which() As String", "#If X Then",
            "    Dim a As Variant", "    a = CLngLng", "    Which = \"lib live\"", "#Else", "    Which = \"lib dead\"", "#End If", "End Function");
        var program = ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()", "    Debug.Print LibMod.Which()", "End Sub");
        var refusal = string.Format(RDCore.Runtime.LanguageCore.Exceptions.VBCompileError_ReservedNameArguments_Verbose, "CLngLng", 1);

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var fileSystem = new MockFileSystem();
            WriteWorkspace(fileSystem, Root, ["App", "Lib"], ("App", "App", ["Lib"], [("Program.bas", program)]), ("Lib", "Lib", [], [("LibMod.bas", lib)]));
            foreach (var (folder, x) in new[] { ("App", "1"), ("Lib", libX) })
            {
                var path = Path.Combine(Root, folder, ProjectFile.FileName);
                var text = fileSystem.File.ReadAllText(path);
                fileSystem.File.WriteAllText(path, text.Replace("\"ProjectInfo\": {", $"\"ProjectInfo\": {{ \"PrecompilerConstants\": {{ \"X\": \"{x}\" }},"));
            }

            var (exit, output, error) = await RunAsync(fileSystem, Path.Combine(Root, "App"), engine);

            if (runs)
            {
                Assert.AreEqual(0, exit, $"{engine}: {error}");
                CollectionAssert.AreEqual(new[] { "lib dead" }, output, $"{engine}: {string.Join("|", output)}");
            }
            else
            {
                Assert.AreNotEqual(0, exit, $"{engine}: the run is refused");
                StringAssert.Contains(error, refusal, $"{engine}: the refusal names the bare reserved name");
            }
        }
    }
}
