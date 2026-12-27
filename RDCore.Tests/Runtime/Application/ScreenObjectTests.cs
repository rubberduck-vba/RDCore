using NSubstitute;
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
/// Visual Basic 6.0's <c>Screen</c>, and RDForms': the primary screen's size, in twips and in pixels, the pointer they keep, and the members they refuse.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 6.5 VB Screen Object")]
public sealed class ScreenObjectTests
{
    private static IFormHost HostOfAScreen(double width, double height)
    {
        var forms = Substitute.For<IFormHost>();
        forms.GetScreenSize(Arg.Any<bool>()).Returns(new ScreenSize(width, height));
        return forms;
    }

    // Main of a project, under On Error Resume Next: what it printed. The project is a Visual Basic 6.0 one, unless it is an RD-VBA one, and has RDForms where
    // it references it.
    private static async Task<string[]> RunAsync(
        IFormHost forms, string[] lines, bool unattended = false, bool allowAutomation = true, bool isVB6 = true, bool referencesRDForms = false)
    {
        var source = string.Join("\r\n",
        [
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Public Sub Main()",
            "    On Error Resume Next",
            .. lines.Select(line => "    " + line),
            "End Sub",
            "",
        ]);
        var libraries = new ModuleWorkspace.WorkspaceLibraries(referencesRDForms ? ["RDForms"] : [],
            RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform,
            AllowAutomation: allowAutomation, Outside: MachineExternal.World with { Forms = forms });

        ExecuteResult? ran = null;
        await ModuleWorkspace.InspectAsync([], source, (_, result, _) =>
        {
            ran = result;
            return Task.CompletedTask;
        }, libraries: libraries, language: isVB6 ? SupportedLanguages.VB6 : SupportedLanguages.RDVBA, unattended: unattended);

        Assert.AreEqual(ExecutionOutcome.Completed, ran!.Outcome, $"{ran.ErrorMessage} {string.Join("; ", ran.Diagnostics)}");
        return [.. ran.Output.Select(line => line.Trim())];
    }

    private static void Printed(string[] expected, string[] printed)
        => Assert.IsTrue(expected.SequenceEqual(printed), $"printed [{string.Join(" | ", printed)}], expected [{string.Join(" | ", expected)}]");

    [TestMethod]
    public async Task Screen_WidthAndHeight_AreThePrimaryScreens_InTwips()
    {
        var forms = HostOfAScreen(1920, 1080);

        Printed(
            ["Single 28800", "Single 16200", "11940"],
            await RunAsync(forms,
            [
                "Debug.Print TypeName(Screen.Width) & \" \" & Screen.Width",
                "Debug.Print TypeName(Screen.Height) & \" \" & Screen.Height",
                "Debug.Print (Screen.Width - 4920) / 2",
            ]));

        forms.DidNotReceive().GetScreenSize(true);
    }

    // the module is not an RDForms form's: its Screen is VB's in a VB6 project, whatever it references, and RDForms' where no VB is referenced before.
    [TestMethod]
    [DataRow(true, "RDForms.Screen", DisplayName = "in a VB6 project, by its library's name")]
    [DataRow(false, "Screen", DisplayName = "in an RD-VBA project")]
    public async Task RDFormsScreen_WidthAndHeight_AreInPixels(bool isVB6, string screen)
        => Printed(
            ["Double 1920", "Double 1080", "Single 1 1", "1920", "0"],
            await RunAsync(HostOfAScreen(1920, 1080),
            [
                $"Debug.Print TypeName({screen}.Width) & \" \" & {screen}.Width",
                $"Debug.Print TypeName({screen}.Height) & \" \" & {screen}.Height",
                $"Debug.Print TypeName({screen}.TwipsPerPixelX) & \" \" & {screen}.TwipsPerPixelX & \" \" & {screen}.TwipsPerPixelY",
                $"Debug.Print {screen}.Width / {screen}.TwipsPerPixelX",
                "Debug.Print Err.Number",
            ], isVB6: isVB6, referencesRDForms: true));

    // two objects, each of its class and in its unit however it is reached, and one mouse pointer.
    [TestMethod]
    public async Task RDFormsScreen_AndVBs_AreTwoObjects_WithOnePointer()
        => Printed(
            ["28800 1920", "False True True", "11 11", "380 11"],
            await RunAsync(HostOfAScreen(1920, 1080),
            [
                "Dim old As VB.Screen, own As RDForms.Screen",
                "Set old = Screen",
                "Set own = RDForms.Screen",
                "Debug.Print old.Width & \" \" & own.Width",
                "Debug.Print (old Is own) & \" \" & (old Is VB.Screen) & \" \" & (own Is RDForms.Globals.Screen)",
                "RDForms.Screen.MousePointer = 11",
                "Debug.Print Screen.MousePointer & \" \" & RDForms.Screen.MousePointer",
                "RDForms.Screen.MousePointer = 16",
                "Debug.Print Err.Number & \" \" & Screen.MousePointer",
            ], referencesRDForms: true));

    [TestMethod]
    public async Task Screen_OfAProgramRunUnattended_AsksTheHostSo()
    {
        var forms = HostOfAScreen(1920, 1280);

        Printed(["28800"], await RunAsync(forms, ["Debug.Print Screen.Width"], unattended: true));

        forms.Received().GetScreenSize(true);
    }

    // a host with no RDForms: the size is 429, the next statement runs, and a pixel is 15 twips still.
    [TestMethod]
    public async Task Screen_WithNoRDForms_RaisesForItsSizeOnly()
        => Printed(
            ["Single 15", "Single 15", "429", "429"],
            await RunAsync(UnavailableFormHost.Instance,
            [
                "Dim size As Single",
                "Debug.Print TypeName(Screen.TwipsPerPixelX) & \" \" & Screen.TwipsPerPixelX",
                "Debug.Print TypeName(Screen.TwipsPerPixelY) & \" \" & Screen.TwipsPerPixelY",
                "size = Screen.Width",
                "Debug.Print Err.Number",
                "Err.Clear",
                "size = Screen.Height",
                "Debug.Print Err.Number",
            ]));

    // one object however it is named, early and late bound, in an environment that allows no automation too.
    [TestMethod]
    public async Task Screen_IsOneObject_HoweverItIsNamed()
        => Printed(
            ["Screen", "True True", "15", "0"],
            await RunAsync(UnavailableFormHost.Instance,
            [
                "Dim early As Screen, late As Object",
                "Set early = VB.Screen",
                "Set late = Screen",
                "Debug.Print TypeName(early)",
                "Debug.Print (early Is Screen) & \" \" & (late Is VB.Global.Screen)",
                "Debug.Print late.TwipsPerPixelX",
                "Debug.Print Err.Number",
            ], allowAutomation: false));

    // VB6's rows: each value assigned in turn, then Err.Number and what the pointer is after it.
    [TestMethod]
    public async Task Screen_MousePointer_KeepsVB6sValues()
        => Printed(
            ["Integer 0", "0 0", "0 15", "0 99", "380 99", "380 99", "380 99", "380 99", "0 2", "0 2", "0 4", "0 11", "13 11", "6 11", "6 11"],
            await RunAsync(UnavailableFormHost.Instance,
            [
                "Dim value As Variant",
                "Debug.Print TypeName(Screen.MousePointer) & \" \" & Screen.MousePointer",
                "For Each value In Array(0, 15, 99, 16, -1, 100, True, 1.6, 2.5, 3.5, \"11\", \"abc\", 32768, 1E+100)",
                "    Err.Clear",
                "    Screen.MousePointer = value",
                "    Debug.Print Err.Number & \" \" & Screen.MousePointer",
                "Next",
            ]));

    [TestMethod]
    public async Task Screen_TheMembersNotImplemented_Raise438()
        => Printed(
            ["438", "438", "438", "438", "438", "438"],
            await RunAsync(UnavailableFormHost.Instance,
            [
                "Dim number As Variant, held As Object",
                "number = Screen.FontCount",
                "Debug.Print Err.Number",
                "Err.Clear",
                "number = Screen.Fonts(0)",
                "Debug.Print Err.Number",
                "Err.Clear",
                "Set held = Screen.ActiveForm",
                "Debug.Print Err.Number",
                "Err.Clear",
                "Set held = Screen.ActiveControl",
                "Debug.Print Err.Number",
                "Err.Clear",
                "Set held = Screen.MouseIcon",
                "Debug.Print Err.Number",
                "Err.Clear",
                "Set Screen.MouseIcon = Nothing",
                "Debug.Print Err.Number",
            ]));
}
