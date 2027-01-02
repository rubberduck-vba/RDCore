using System.IO.Abstractions.TestingHelpers;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.External.Forms;
using RDCore.Runtime.Execution.External.Application;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;

namespace RDCore.Tests.Runtime.Application;

/// <summary>
/// The unit of Visual Basic 6.0's <c>Screen</c>: pixels in an RD-VBA project, twips in a Visual Basic 6.0 one, whose project file says another once it has an
/// RDForms form. Its four lengths follow it together, in the code of every module, with either engine.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 6.5 VB Screen Object")]
public sealed class ScreenUnitTests
{
    private const string InTwips = "Single 28800 Single 16200 Single 15 Single 15";
    private const string InPixels = "Single 1920 Single 1080 Single 1 Single 1";

    private static readonly string Lengths = "Debug.Print " + string.Join(" & \" \" & ",
        new[] { "Width", "Height", "TwipsPerPixelX", "TwipsPerPixelY" }.Select(member => $"TypeName(VB.Screen.{member}) & \" \" & CStr(VB.Screen.{member})"));

    private static readonly string Program = string.Join("\r\n",
        "Attribute VB_Name = \"Program\"", "Option Explicit", "Public Sub Main()", $"    {Lengths}", "End Sub", string.Empty);

    private static ModuleWorkspace.WorkspaceLibraries Libraries(IFormHost forms, params string[] references)
        => new(references, ShippedLibrariesTests.Platform, Outside: MachineExternal.World with { Forms = forms });

    private static IFormHost HostOfAScreen()
    {
        var forms = Substitute.For<IFormHost>();
        forms.GetScreenSize(Arg.Any<bool>()).Returns(new ScreenSize(1920, 1080));
        return forms;
    }

    // a form the program never loads: what matters is that the project lists its .rdform.
    private static readonly (string, string, FormDescriptor)[] ARdform =
    [
        ("Form2", "Attribute VB_Name = \"Form2\"\r\nAttribute VB_PredeclaredId = True\r\n",
            new FormDescriptor("Form2", FormDesignerKind.RDForms, new FormControlClass("RDForms", "Form"), new Dictionary<string, string>(), [])),
    ];

    private static IEnumerable<object?[]> Projects()
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            yield return [engine, false, false, null, InPixels];
            yield return [engine, false, false, ProjectScreenUnit.Twips, InPixels];
            yield return [engine, false, true, null, InPixels];
            yield return [engine, true, false, null, InTwips];
            yield return [engine, true, false, ProjectScreenUnit.Pixels, InTwips];
            yield return [engine, true, true, null, InTwips];
            yield return [engine, true, true, ProjectScreenUnit.Twips, InTwips];
            yield return [engine, true, true, ProjectScreenUnit.Pixels, InPixels];
        }
    }

    public static string NameOf(System.Reflection.MethodInfo _, object?[] row)
        => $"{row[0]}, {(row[1] is true ? "VB6" : "RD-VBA")}{(row[2] is true ? " with a .rdform" : "")}, ScreenUnit {row[3] ?? "not given"}";

    [TestMethod]
    [DynamicData(nameof(Projects), DynamicDataDisplayName = nameof(NameOf))]
    public async Task TheLengthsOfVBsScreen_AreInTheProjectsUnit(
        VBExecutionEngine engine, bool isVB6, bool hasAnRDFormsForm, ProjectScreenUnit? said, string expected)
    {
        var printed = await ModuleWorkspace.RunInAUnitAsync(Program, Libraries(HostOfAScreen(), "VB"), isVB6 ? SupportedLanguages.VB6 : SupportedLanguages.RDVBA,
            said, hasAnRDFormsForm ? ARdform : [], engine);

        CollectionAssert.AreEqual(new[] { expected }, printed, string.Join(" | ", printed));
    }

    // under a debugger, and in a session a test runs in, which is composed of its own.
    [TestMethod]
    public async Task ADebuggedProgram_HasTheProjectsUnit()
    {
        var printed = await ModuleWorkspace.RunInAUnitAsync(
            Program, Libraries(HostOfAScreen(), "VB"), SupportedLanguages.VB6, ProjectScreenUnit.Pixels, ARdform, debug: true);

        CollectionAssert.AreEqual(new[] { InPixels }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public async Task ARunSession_HasTheProjectsUnit()
        => await ModuleWorkspace.WithRunSessionsAsync([], Program, async (_, runs) =>
        {
            var session = await runs.OpenAsync(ModuleWorkspace.ProjectUri, CancellationToken.None);

            var ran = await runs.ExecuteAsync(
                new HostRunSessionExecuteParams { SessionId = session, ModuleName = "Program", EntryPoint = "Main", Arguments = [] }, CancellationToken.None);

            Assert.AreEqual(ExecutionOutcome.Completed, ran.Outcome, ran.ErrorMessage);
            CollectionAssert.AreEqual(new[] { InPixels }, ran.Output.Select(line => line.Trim()).ToArray());
        }, Libraries(HostOfAScreen(), "VB"), forms: ARdform, language: SupportedLanguages.VB6, screenUnit: ProjectScreenUnit.Pixels);

    // the project file as it is read: a value that is not a unit is ignored, and the program runs. A project that is composed again has the unit its file now says.
    [TestMethod]
    [DataRow("\"Pixels\"", ProjectScreenUnit.Pixels)]
    [DataRow("\"pixels\"", ProjectScreenUnit.Pixels)]
    [DataRow("\"Twips\"", ProjectScreenUnit.Twips)]
    [DataRow("\"Inches\"", ProjectScreenUnit.Twips, DisplayName = "no unit")]
    [DataRow("15", ProjectScreenUnit.Twips, DisplayName = "a number")]
    [DataRow("null", ProjectScreenUnit.Twips, DisplayName = "null")]
    public async Task TheUnit_IsTheOneTheProjectFileSays_EachTimeTheProjectIsComposed(string written, ProjectScreenUnit expected)
    {
        var profile = new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false, SourceLanguage: SupportedLanguages.VB6);
        using var provider = new EnvironmentSessionProvider(profile, new MockFileSystem(), NullLogger<EnvironmentSessionProvider>.Instance);
        var root = new Uri(ModuleWorkspace.Root);

        var session = provider.Compose(await ReadAsync(written), root);
        Assert.AreEqual(expected, SessionScreen.UnitOf(session));

        var other = expected == ProjectScreenUnit.Pixels ? ProjectScreenUnit.Twips : ProjectScreenUnit.Pixels;
        Assert.AreEqual(other, SessionScreen.UnitOf(provider.Compose(await ReadAsync($"\"{other}\""), root)));
    }

    private static async Task<RDCoreProject> ReadAsync(string unit)
    {
        var json = $$"""
            { "Version": "{{ProjectFile.SchemaVersion}}", "ProjectInfo": { "Name": "Project1", "Modules": [ { "RelativeUri": "Form2.rdform" } ], "ScreenUnit": {{unit}} } }
            """;
        return (await ProjectFile.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)), ModuleWorkspace.Root)).ProjectInfo;
    }
}
