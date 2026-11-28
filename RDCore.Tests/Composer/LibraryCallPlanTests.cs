using RDCore.Runtime.Composer;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;
using System.Text.Json.Nodes;

namespace RDCore.Tests.Composer;

/// <summary>
/// <strong>MS-VBAL §4.1</strong>: a call of an invocation (<see cref="ProgramCall"/>) names a standard module of a library the program references, when
/// the library is a project of the workspace, as <c>Library.Module</c>: a private module included, which the program itself cannot name. The program's
/// procedure is given the call's value, and a result call of the library is given it after the procedure, whose value is the invocation's.
/// </summary>
[TestClass]
public sealed class LibraryCallPlanTests
{
    // a cap on a hang, not a budget: each wait is on the invocation itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    private string _root = string.Empty;

    [TestInitialize]
    public void CreateWorkspaceFolder() => _root = ComposedProject.NewFolder();

    [TestCleanup]
    public void DeleteWorkspaceFolder() => Directory.Delete(_root, recursive: true);

    // the library: a private module that makes a builder and reads back what was recorded in it, and the builder, a class the program can name.
    private static readonly (string File, string Text)[] Library =
    [
        ("Startup.bas", ModuleWorkspace.StandardModule("Startup",
            "Option Private Module",
            "Public Function CreateBuilder(ByVal Name As String) As Builder",
            "Set CreateBuilder = New Builder",
            "CreateBuilder.Name = Name",
            "End Function",
            "Public Function Recorded(ByVal Builder As Builder) As String",
            "Recorded = Builder.Name & \":\" & Builder.Services",
            "End Function")),
        ("Builder.cls", ModuleWorkspace.ClassModule("Builder",
            "Attribute VB_Exposed = True",
            "Public Name As String",
            "Public Services As String",
            "Public Sub Add(ByVal Service As String)",
            "Services = Services & Service & \";\"",
            "End Sub")),
    ];

    private static readonly (string File, string Text)[] App =
    [
        ("Program.bas", ModuleWorkspace.StandardModule("Program",
            "Public Sub Run(ByVal Builder As Builder)",
            "Builder.Add \"orders\"",
            "Builder.Add \"clock\"",
            "End Sub")),
    ];

    // the workspace: the program's project (App), which references the library's (Web); the path of the program's folder.
    private string WriteWorkspace()
    {
        File.WriteAllText(Path.Combine(_root, WorkspaceFile.FileName), """{ "Folders": [ "App", "Web" ] }""");
        WriteProject("App", "App", ["Web"], App);
        WriteProject("Web", "Web", [], Library);
        return Path.Combine(_root, "App");
    }

    private void WriteProject(string folder, string name, string[] references, (string File, string Text)[] modules)
    {
        var path = Directory.CreateDirectory(Path.Combine(_root, folder)).FullName;
        foreach (var (file, text) in modules)
        {
            File.WriteAllText(Path.Combine(path, file), text);
        }

        var listedModules = string.Join(", ", modules.Select(module => $$"""{ "RelativeUri": "{{module.File}}" }"""));
        var listedReferences = string.Join(", ", references.Select(reference => $$"""{ "Name": "{{reference}}", "IsProject": true }"""));
        File.WriteAllText(Path.Combine(path, ProjectFile.FileName), $$"""
            { "Version": "1.3", "ProjectInfo": { "Name": "{{name}}", "Modules": [ {{listedModules}} ], "References": [ {{listedReferences}} ] } }
            """);
    }

    // a host's start of the program, as three calls in one run: the library makes the builder, the program's Run is given it, and the library reads what
    // Run recorded in it.
    private static ProgramInvocation Startup(string module = "Web.Startup")
        => new("Program", "Run", new Dictionary<string, JsonNode?>(StringComparer.Ordinal))
        {
            Calls = [new ProgramCall("builder", module, "CreateBuilder", [new ProgramValueArgument("Name", JsonValue.Create("app"))])],
            ProcedureArguments = [new ProgramCallArgument("Builder", "builder")],
            ResultCalls = [new ProgramCall("recorded", module, "Recorded", [new ProgramCallArgument("Builder", "builder")])],
        };

    [TestMethod]
    public async Task ACallOfALibrarysStandardModule_RunsTheLibrarysCode_AroundTheProgramsProcedure()
    {
        await using var program = await ProgramComposer.ComposeAsync(WriteWorkspace());
        await using var machine = await program.CreateMachineAsync(default);

        var result = await machine.InvokeAsync(Startup(), default).WaitAsync(Patience);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
        Assert.AreEqual("\"app:orders;clock;\"", result.Value?.ToJsonString());
    }

    // the module is the library's only by the library's name: unqualified, it names a module of the program, which has none of that name; and a library
    // the program does not reference has none.
    [TestMethod]
    [DataRow("Startup", DisplayName = "unqualified")]
    [DataRow("Nope.Startup", DisplayName = "of a library the program does not reference")]
    [DataRow("Web.Builder", DisplayName = "a class of the library")]
    public async Task ALibraryModuleNamedOtherwise_IsNotFound(string module)
    {
        await using var program = await ProgramComposer.ComposeAsync(WriteWorkspace());
        await using var machine = await program.CreateMachineAsync(default);

        var result = await machine.InvokeAsync(Startup(module), default).WaitAsync(Patience);

        Assert.AreEqual(ExecutionOutcome.NotFound, result.Outcome, result.ErrorMessage);
    }
}
