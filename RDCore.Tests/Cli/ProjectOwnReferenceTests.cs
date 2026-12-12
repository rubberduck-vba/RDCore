using System.IO.Abstractions.TestingHelpers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using RDCore.CLI;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Commands;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Composer;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli.Repl;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §4.1</strong>, <strong>RD-VBAL §2.2.3.2</strong>: the code of a project that the session's project references binds against that project's
/// own references, and the code of the session's project sees none of them: a library that only the referenced project references is the referenced
/// project's. <c>rdc run</c>, <c>rdc compose</c> and the environment host compose the session so.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §2.2.3.2 RDCoreReference")]
public sealed class ProjectOwnReferenceTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-ownrefs-ws");

    // NavalLib's module, whose code names a type of Widgets and one of its constants: NavalLib references Widgets.
    private static readonly string Modes = ModuleWorkspace.StandardModule("Modes", "Option Explicit", "Public Function Current() As Long",
        "    Dim mode As Widgets.WidgetMode", "    mode = wgOn", "    Current = mode", "End Function");

    // NavalConsole's program, which prints what NavalLib's code answers.
    internal static readonly string Program = ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()",
        "    Debug.Print Answer()", "End Sub", "Public Function Answer() As Long", "    Answer = Current()", "End Function");

    // what the program prints: wgOn.
    internal static readonly string[] Printed = ["1"];

    // the library that only NavalLib references.
    internal static ILibrarySource Libraries => new InMemoryLibrarySource(LibraryFixtures.Widgets);

    // NavalConsole, whose program is program and which references NavalLib only, and NavalLib, which references the library Widgets; written under root in
    // fileSystem, a new one when none is given.
    internal static MockFileSystem Workspace(string root, string? program = null, MockFileSystem? fileSystem = null)
    {
        fileSystem ??= new MockFileSystem();
        ReferencedProjectRunTests.WriteWorkspace(fileSystem, root, ["NavalConsole", "NavalLib"],
            ("NavalConsole", "NavalConsole", ["NavalLib"], [("Program.bas", program ?? Program)]),
            ("NavalLib", "NavalLib", [], [("Modes.bas", Modes)]));
        fileSystem.File.WriteAllText(Path.Combine(root, "NavalLib", ProjectFile.FileName), """
            { "Version": "1.3", "ProjectInfo": { "Name": "NavalLib", "Modules": [ { "RelativeUri": "Modes.bas" } ], "References": [ { "Name": "Widgets" } ] } }
            """);
        return fileSystem;
    }

    private static async Task<(int Exit, string[] Output, string Error)> RunAsync(MockFileSystem fileSystem)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var runner = new BenchRunner(RuntimeEnvironmentProfile.Default, fileSystem, Substitute.For<IErrorDetailsRecorder>(), NullLoggerFactory.Instance,
            Libraries);
        var command = new RunCommand(fileSystem, TestProjectFileLoader.Of(fileSystem), runner, Substitute.For<IErrorDetailsRecorder>(), output, error,
            new ScriptedKeys(interactive: false), Options.Create(new AppOptions()));
        var exit = await command.ExecuteAsync([Path.Combine(Root, "NavalConsole")], CancellationToken.None);
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).ToArray();
        return (exit, lines, error.ToString());
    }

    [TestMethod]
    public async Task TheCodeOfAReferencedProject_BindsAgainstTheLibrariesItsProjectReferences()
    {
        var (exit, output, error) = await RunAsync(Workspace(Root));

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(Printed, output, string.Join("|", output));
    }

    // MS-VBAL §3.4: a block a #If branch splits is read from the live lines by rdc run, whichever branch the project's constants make live.
    [TestMethod]
    [DataRow(false, new[] { "ran" }, DisplayName = "the second branch is live")]
    [DataRow(true, new string[0], DisplayName = "the first branch is live")]
    public async Task ABlockAnIfBranchSplits_IsRunFromTheLiveLines(bool first, string[] printed)
    {
        var program = ModuleWorkspace.StandardModule("Program", "Option Explicit", $"#Const FIRST = {first}", "Public Sub Main()", "    Dim b As Boolean",
            "#If FIRST Then", "    If b Then", "#Else", "    If Not b Then", "#End If", "        Debug.Print \"ran\"", "    End If", "End Sub");

        var (exit, output, error) = await RunAsync(Workspace(Root, program));

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(printed, output, string.Join("|", output));
    }

    // a project's references are its own: the session's project does not reference Widgets, and does not see it through the project it references.
    [TestMethod]
    public async Task TheCodeOfTheSessionsProject_DoesNotSeeALibraryOnlyAReferencedProjectReferences()
    {
        var program = ModuleWorkspace.StandardModule("Program", "Option Explicit", "Public Sub Main()",
            "    Dim mode As Widgets.WidgetMode", "    Debug.Print Current()", "End Sub");

        var (exit, output, error) = await RunAsync(Workspace(Root, program));

        Assert.AreEqual(ProgramRunner.Refused, exit);
        Assert.IsEmpty(output);
        StringAssert.Contains(error, "Program: ");
        StringAssert.Contains(error, "'Widgets'");
    }

    // the composition says the projects the project references, and each machine composed from it again binds their code as the first session did.
    [TestMethod]
    public async Task AMachineOfAComposition_ComposedAgainFromIt_BindsAReferencedProjectsCodeAgainstItsOwnReferences()
    {
        var fileSystem = Workspace(Root);
        var composed = await ProgramComposer.ComposeImageAsync(Path.Combine(Root, "NavalConsole"), options: null, default, fileSystem, Libraries);
        await composed.Loaded.DisposeAsync();
        var image = ProgramCompositionImage.Of(composed.Image.ToJson(), "the composition");

        await using var program = new ComposedProgram(image, composed.Services);
        await using var machine = await program.CreateMachineAsync(default);
        var result = await machine.InvokeAsync(
            new ProgramInvocation("Program", "Answer", new Dictionary<string, JsonNode?>(StringComparer.Ordinal)), default);

        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
        Assert.AreEqual("1", result.Value?.ToJsonString());
    }

    // the environment host reads the projects the project references when it composes its session again, and the session holds their libraries.
    [TestMethod]
    public async Task TheEnvironmentHost_ComposesItsSessionWithTheProjectsTheProjectReferences_AndTheirLibraries()
    {
        var fileSystem = Workspace(Root);
        var folder = Path.Combine(Root, "NavalConsole");
        using var session = new EnvironmentSessionProvider(
            RuntimeEnvironmentProfile.Default, fileSystem, NullLogger<EnvironmentSessionProvider>.Instance, Libraries);
        var project = await TestProjectFileLoader.Of(fileSystem).LoadAsync(folder);
        session.Compose(project.ProjectInfo, new Uri(project.Uri));
        var sut = new HostProjectReloadHandler(session, TestProjectFileLoader.Of(fileSystem), Options.Create(new SdkAppOptions()),
            NullLogger<HostProjectReloadHandler>.Instance, new ErrorDetailsRecorder(), fileSystem);

        var reloaded = await sut.Handle(new HostProjectReloadParams { WorkspaceRoot = new Uri(folder) }, CancellationToken.None);

        Assert.IsTrue(reloaded.Composed);
        CollectionAssert.AreEqual(new[] { "NavalLib" }, session.Composed!.ReferencedProjects.Select(each => each.Name).ToArray());
        Assert.IsTrue(session.Composed.Libraries.Any(library => library.Name == "Widgets"),
            string.Join(", ", session.Composed.Libraries.Select(library => library.Name)));
    }
}
