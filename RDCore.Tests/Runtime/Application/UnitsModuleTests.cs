using RDCore.External.Forms;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Runtime.Application;

/// <summary>
/// RDForms' module <c>Units</c>: the conversions of a length between pixels and twips, points or inches, which the platform computes with no form host.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 6.7 Units Module")]
public sealed class UnitsModuleTests
{
    // Main of an RD-VBA project that references RDForms, under On Error Resume Next, with the module's other procedures after it: what it printed. The form
    // host has no RDForms, and the environment allows no automation.
    private static async Task<string[]> RunAsync(VBExecutionEngine engine, string[] lines, params string[] procedures)
    {
        var source = string.Join("\r\n",
        [
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Public Sub Main()",
            "    On Error Resume Next",
            .. lines.Select(line => "    " + line),
            "End Sub",
            .. procedures,
            "",
        ]);
        var libraries = new ModuleWorkspace.WorkspaceLibraries(["RDForms"], RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform,
            AllowAutomation: false, Outside: MachineExternal.World with { Forms = UnavailableFormHost.Instance });

        ExecuteResult? ran = null;
        await ModuleWorkspace.InspectAsync([], source, (_, result, _) =>
        {
            ran = result;
            return Task.CompletedTask;
        }, libraries: libraries, language: SupportedLanguages.RDVBA, engine: engine);

        Assert.AreEqual(ExecutionOutcome.Completed, ran!.Outcome, $"{ran.ErrorMessage} {string.Join("; ", ran.Diagnostics)}");
        return [.. ran.Output.Select(line => line.Trim())];
    }

    private static void Printed(string[] expected, string[] printed)
        => Assert.IsTrue(expected.SequenceEqual(printed), $"printed [{string.Join(" | ", printed)}], expected [{string.Join(" | ", expected)}]");

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task EachConversion_GivesADouble_NotRounded_ByAnyOfItsNames(VBExecutionEngine engine)
        => Printed(
            ["Double 6.66666666666667", "150 96", "72 192 2", "-2 0", "0"],
            await RunAsync(engine,
            [
                "Dim nothingYet As Variant",
                "Debug.Print TypeName(RDForms.Units.TwipsToPixels(100)) & \" \" & RDForms.Units.TwipsToPixels(100)",
                "Debug.Print Units.PixelsToTwips(10) & \" \" & Units.PointsToPixels(72)",
                "Debug.Print PixelsToPoints(96) & \" \" & InchesToPixels(2) & \" \" & PixelsToInches(192)",
                "Debug.Print TwipsToPixels(-30) & \" \" & TwipsToPixels(nothingYet)",
                "Debug.Print Err.Number",
            ]));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnArgumentThatIsNoNumber_Is13_AndAResultPastADouble_Is6(VBExecutionEngine engine)
        => Printed(
            ["13", "6"],
            await RunAsync(engine,
            [
                "Dim text As String, length As Double",
                "text = \"abc\"",
                "length = TwipsToPixels(text)",
                "Debug.Print Err.Number",
                "Err.Clear",
                "length = InchesToPixels(1E+308)",
                "Debug.Print Err.Number",
            ]));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheProjectsOwnFunction_WinsOverTheModules(VBExecutionEngine engine)
        => Printed(
            ["1 2"],
            await RunAsync(engine,
                ["Debug.Print TwipsToPixels(30) & \" \" & Units.TwipsToPixels(30)"],
                "Private Function TwipsToPixels(ByVal twips As Double) As Double",
                "    TwipsToPixels = 1",
                "End Function"));
}
