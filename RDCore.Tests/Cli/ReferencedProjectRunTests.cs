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
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli.Repl;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>RD-VBAL §2.2.3.2</strong>, <strong>MS-VBAL §4.1</strong>: <c>rdc run</c> loads the projects of the workspace that the project references, as the
/// language server defines them in its session, and runs their code. A reference that names no project of the workspace, or more than one, refuses the run,
/// naming the reference.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §2.2.3.2 RDCoreReference")]
public sealed class ReferencedProjectRunTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-refrun-ws");

    private static readonly string Greetings = ModuleWorkspace.StandardModule("Greetings", "Option Explicit",
        "Public Function Greeting(ByVal Name As String) As String", "    Greeting = \"ahoy \" & Name", "End Function");

    private static readonly string GridCoord = ModuleWorkspace.ClassModule("GridCoord", "Attribute VB_Exposed = True",
        "Attribute VB_Creatable = True", "Option Explicit",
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

    private static async Task<(int Exit, string[] Output, string Error)> RunAsync(MockFileSystem fileSystem, string? path = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var runner = new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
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

    private const string NameConflicts = "Name conflicts with existing module, project, or object library";
}
