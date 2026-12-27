using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Runtime.Application;

/// <summary>
/// RDForms' <c>Clipboard</c>, and VB6's: its text, the formats it takes and refuses, and which projects have the name. The clipboard is one the test keeps, never the
/// machine's.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 6.6 RDForms Clipboard Object")]
public sealed class ClipboardObjectTests
{
    // a form host whose clipboard is a String of its own, which holds a text or nothing.
    private static IFormHost HostOfAClipboard(string? text = null)
    {
        var forms = Substitute.For<IFormHost>();
        forms.ClipboardHasText(Arg.Any<bool>()).Returns(_ => text is not null);
        forms.GetClipboardText(Arg.Any<bool>()).Returns(_ => text);
        forms.When(host => host.SetClipboardText(Arg.Any<string?>(), Arg.Any<bool>())).Do(call => text = call.ArgAt<string?>(0));
        return forms;
    }

    private static string Source(string[] lines) => string.Join("\r\n",
    [
        "Attribute VB_Name = \"Program\"",
        "Option Explicit",
        "Public Sub Main()",
        "    On Error Resume Next",
        .. lines.Select(line => "    " + line),
        "End Sub",
        "",
    ]);

    private static ModuleWorkspace.WorkspaceLibraries Libraries(IFormHost forms, bool allowAutomation = true, params string[] references)
        => new(references, RDCore.Tests.Runtime.Libraries.ShippedLibrariesTests.Platform,
            AllowAutomation: allowAutomation, Outside: MachineExternal.World with { Forms = forms });

    // Main of a project that references RDForms, under On Error Resume Next: what it printed. The project is an RD-VBA one, or a VB6 one, whose Clipboard is VB's.
    private static async Task<string[]> RunAsync(
        IFormHost forms, string[] lines, VBExecutionEngine? engine = null, bool unattended = false, bool allowAutomation = true, ExecutionPolicy? policy = null,
        bool isVB6 = false)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        ExecuteResult? ran = null;
        await ModuleWorkspace.InspectAsync([], Source(lines), (_, result, _) =>
        {
            ran = result;
            return Task.CompletedTask;
        }, libraries: Libraries(forms, allowAutomation, "RDForms"), language: isVB6 ? SupportedLanguages.VB6 : SupportedLanguages.RDVBA, engine: engine,
            unattended: unattended,
            environment: profile => policy is null ? profile : profile with { Policy = policy });

        Assert.AreEqual(ExecutionOutcome.Completed, ran!.Outcome, $"{ran.ErrorMessage} {string.Join("; ", ran.Diagnostics)}");
        return [.. ran.Output.Select(line => line.Trim())];
    }

    private static void Printed(string[] expected, string[] printed)
        => Assert.IsTrue(expected.SequenceEqual(printed), $"printed [{string.Join(" | ", printed)}], expected [{string.Join(" | ", expected)}]");

    [TestMethod]
    public async Task Clipboard_KeepsTheTextItIsGiven()
        => Printed(
            ["String [] Boolean False", "[] True", "[42] True", "[a] True", "[] False", "0"],
            await RunAsync(HostOfAClipboard("before"),
            [
                "Clipboard.Clear",
                "Debug.Print TypeName(Clipboard.GetText) & \" [\" & Clipboard.GetText & \"] \" & TypeName(Clipboard.GetFormat(1)) & \" \" & Clipboard.GetFormat(1)",
                "Clipboard.SetText \"\"",
                "Debug.Print \"[\" & Clipboard.GetText & \"] \" & Clipboard.GetFormat(1)",
                "Clipboard.SetText 42",
                "Debug.Print \"[\" & Clipboard.GetText & \"] \" & Clipboard.GetFormat(1)",
                "Clipboard.SetText \"a\" & Chr$(0) & \"b\", 1",
                "Debug.Print \"[\" & Clipboard.GetText(1) & \"] \" & Clipboard.GetFormat(1)",
                "Clipboard.Clear",
                "Debug.Print \"[\" & Clipboard.GetText & \"] \" & Clipboard.GetFormat(1)",
                "Debug.Print Err.Number",
            ]));

    // the error of GetText and of SetText for each format: the text is read, or left as it was by a write that is refused.
    [TestMethod]
    public async Task Clipboard_AFormatThatIsNoText_IsRefused()
        => Printed(
            [
                "0 old 0 new", "0 old 0 new",
                "460 460 old", "460 460 old", "460 460 old", "460 460 old", "460 460 old", "460 460 old",
                "6 6 old", "94 94 old", "438 438 old", "438 438 old",
            ],
            await RunAsync(HostOfAClipboard(),
            [
                "Dim kind As Variant, got As String, heard As String",
                "For Each kind In Array(1, 1.4, 0, 2, 15, -1, Empty, True, 32768, Null, \"1\", \"My format\")",
                "    Clipboard.SetText \"old\"",
                "    Err.Clear",
                "    got = \"\"",
                "    got = Clipboard.GetText(kind)",
                "    heard = Err.Number & \" \" & got",
                "    Err.Clear",
                "    Clipboard.SetText \"new\", kind",
                "    Debug.Print Trim$(heard) & \" \" & Err.Number & \" \" & Clipboard.GetText",
                "Next",
            ]));

    // a kind of data that is not read is not said to be missing from the clipboard.
    [TestMethod]
    public async Task Clipboard_GetFormat_IsFalseForANumberThatIsNoKindOfData()
        => Printed(
            ["0 True", "0 False", "0 False", "0 False", "438 None", "438 None", "438 None", "438 None", "6 None", "94 None"],
            await RunAsync(HostOfAClipboard("text"),
            [
                "Dim kind As Variant, answer As Variant",
                "For Each kind In Array(1, 0, 7, -1, 2, 8, 15, \"1\", 32768, Null)",
                "    Err.Clear",
                "    answer = \"None\"",
                "    answer = Clipboard.GetFormat(kind)",
                "    Debug.Print Err.Number & \" \" & answer",
                "Next",
            ]));

    // early and late bound, in an environment that allows no automation too.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task Clipboard_IsOneDataObject_HoweverItIsNamed(VBExecutionEngine engine)
        => Printed(
            ["DataObject True True", "[] False", "[\u00E9] True", "0", "438", "\u00E9"],
            await RunAsync(HostOfAClipboard("before"),
            [
                "Dim early As RDForms.DataObject, late As Object",
                "Set early = Clipboard",
                "Set late = RDForms.Clipboard",
                "Debug.Print TypeName(late) & \" \" & (early Is Clipboard) & \" \" & (late Is early)",
                "late.Clear",
                "Debug.Print \"[\" & Clipboard.GetText & \"] \" & Clipboard.GetFormat(1)",
                "late.SetText \"\u00E9\"",
                "Debug.Print \"[\" & early.GetText(1) & \"] \" & late.GetFormat(1)",
                "Debug.Print Err.Number",
                "early.PutInClipboard",
                "Debug.Print Err.Number",
                "Debug.Print Clipboard.GetText",
            ], engine, allowAutomation: false));

    // VB's object and RDForms' are two objects of one clipboard.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task VB6sClipboard_IsVBsObject_AndTheSameClipboard(VBExecutionEngine engine)
        => Printed(
            ["Clipboard True True False", "[] False", "[a] [a] True", "0", "438", "[b]"],
            await RunAsync(HostOfAClipboard("before"),
            [
                "Dim early As VB.Clipboard, late As Object, picture As Object",
                "Set early = Clipboard",
                "Set late = VB.Global.Clipboard",
                "Debug.Print TypeName(late) & \" \" & (early Is Clipboard) & \" \" & (late Is early) & \" \" & (late Is RDForms.Clipboard)",
                "early.Clear",
                "Debug.Print \"[\" & Clipboard.GetText & \"] \" & Clipboard.GetFormat(1)",
                "late.SetText \"a\"",
                "Debug.Print \"[\" & Clipboard.GetText(1) & \"] [\" & RDForms.Clipboard.GetText & \"] \" & late.GetFormat(1)",
                "Debug.Print Err.Number",
                "Set picture = Clipboard.GetData",
                "Debug.Print Err.Number",
                "RDForms.Clipboard.SetText \"b\"",
                "Debug.Print \"[\" & Clipboard.GetText & \"]\"",
            ], engine, allowAutomation: false, isVB6: true));

    // VB6's behaviour, but for rich text and links, which are not implemented: 438.
    [TestMethod]
    public async Task VB6sClipboard_TakesAFormatAsVB6Does()
        => Printed(
            [
                "0 old 0 new", "0 old 0 new", "0 old 0 new",
                "460 460 old", "460 460 old", "460 460 old", "460 460 old", "460 460 old",
                "6 6 old", "13 13 old", "13 13 old", "438 438 old", "438 438 old",
            ],
            await RunAsync(HostOfAClipboard(),
            [
                "Dim kind As Variant, got As String, heard As String",
                "For Each kind In Array(1, 1.4, \"1\", 0, 2, -1, Empty, True, 32768, \"bad\", Null, -16639, -16640)",
                "    Clipboard.SetText \"old\"",
                "    Err.Clear",
                "    got = \"\"",
                "    got = Clipboard.GetText(kind)",
                "    heard = Err.Number & \" \" & got",
                "    Err.Clear",
                "    Clipboard.SetText \"new\", kind",
                "    Debug.Print Trim$(heard) & \" \" & Err.Number & \" \" & Clipboard.GetText",
                "Next",
            ], isVB6: true));

    // a kind of data that is not read is not said to be missing: 438, where VB6 answers.
    [TestMethod]
    public async Task VB6sClipboard_GetFormat_TakesAnInteger()
        => Printed(
            ["0 True", "0 True", "0 True", "0 False", "0 False", "0 False", "6 None", "13 None", "94 None", "438 None", "438 None"],
            await RunAsync(HostOfAClipboard("text"),
            [
                "Dim kind As Variant, answer As Variant",
                "For Each kind In Array(1, 1.4, \"1\", 0, 7, -1, 32768, \"bad\", Null, 2, -16639)",
                "    Err.Clear",
                "    answer = \"None\"",
                "    answer = Clipboard.GetFormat(kind)",
                "    Debug.Print Err.Number & \" \" & answer",
                "Next",
            ], isVB6: true));

    // the policy decides VB's as it decides RDForms': refused as it runs, and not loaded where it is halted.
    [TestMethod]
    [TestCategory("RD-VBAL 2.6.3 Runtime Errors")]
    public async Task VB6sClipboard_IsThePolicysToRefuse()
    {
        var forms = HostOfAClipboard("secret");
        ExecutionPolicy Clipboards(ExecutionPolicyMode mode) => ExecutionPolicy.Default with { Clipboard = new(mode) };

        Printed(["70"], await RunAsync(forms, ["Clipboard.SetText \"x\"", "Debug.Print Err.Number"], policy: Clipboards(ExecutionPolicyMode.Block), isVB6: true));
        var errors = await ModuleWorkspace.LoadErrorsAsync(Source(["Clipboard.Clear"]), Libraries(forms),
            profile => profile with { Policy = Clipboards(ExecutionPolicyMode.Halt) }, SupportedLanguages.VB6);

        forms.DidNotReceive().SetClipboardText(Arg.Any<string?>(), Arg.Any<bool>());
        Assert.HasCount(1, errors, string.Join("; ", errors));
        StringAssert.Contains(errors[0], VBCompileErrorInfo.GetErrorString(VBCompileErrorId.BlockedByExecutionPolicy));
    }

    // a project with neither an RDForms form nor a reference to RDForms keeps the name for its own code.
    [TestMethod]
    [DataRow(false, DisplayName = "without RDForms: not defined")]
    [DataRow(true, DisplayName = "with a reference to RDForms: defined")]
    public async Task Clipboard_IsANameOfAProjectWithRDFormsOnly(bool referencesRDForms)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([], Source(["Debug.Print Clipboard.GetText"]),
            Libraries(HostOfAClipboard(), references: referencesRDForms ? ["RDForms"] : []), SupportedLanguages.RDVBA);

        Assert.AreEqual(!referencesRDForms, errors.Any(error => error.Contains(VBCompileErrorInfo.GetErrorString(VBCompileErrorId.VariableNotDefined))),
            string.Join("; ", errors));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "attended")]
    [DataRow(true, DisplayName = "unattended")]
    public async Task Clipboard_TellsTheHostWhetherTheProgramRunsUnattended(bool unattended)
    {
        var forms = HostOfAClipboard();

        Printed(["x True"], await RunAsync(forms,
            ["Clipboard.SetText \"x\"", "Debug.Print Clipboard.GetText & \" \" & Clipboard.GetFormat(1)"], unattended: unattended));

        forms.Received().SetClipboardText("x", unattended);
        forms.Received().GetClipboardText(unattended);
        forms.Received().ClipboardHasText(unattended);
        forms.DidNotReceive().SetClipboardText(Arg.Any<string?>(), !unattended);
        forms.DidNotReceive().GetClipboardText(!unattended);
        forms.DidNotReceive().ClipboardHasText(!unattended);
    }

    private static readonly string[] EachMember =
    [
        "Dim answer As Variant",
        "answer = Clipboard.GetText",
        "Debug.Print Err.Number & \" \" & Err.Description",
        "Err.Clear",
        "answer = Clipboard.GetFormat(1)",
        "Debug.Print Err.Number",
        "Err.Clear",
        "Clipboard.SetText \"x\"",
        "Debug.Print Err.Number",
        "Err.Clear",
        "Clipboard.Clear",
        "Debug.Print Err.Number",
    ];

    [TestMethod]
    public async Task Clipboard_AnotherProgramHolds_Raises521()
    {
        var forms = Substitute.For<IFormHost>();
        var busy = new AutomationException(IFormHost.ClipboardBusy, "busy");
        forms.ClipboardHasText(Arg.Any<bool>()).Returns(_ => throw busy);
        forms.GetClipboardText(Arg.Any<bool>()).Returns(_ => throw busy);
        forms.When(host => host.SetClipboardText(Arg.Any<string?>(), Arg.Any<bool>())).Do(_ => throw busy);

        Printed([$"521 {VBRuntimeErrorInfo.GetErrorString(VBRuntimeErrorId.CantOpenClipboard)}", "521", "521", "521"], await RunAsync(forms, EachMember));
        Assert.AreNotEqual(VBRuntimeErrorInfo.GetErrorString(VBRuntimeErrorId.ApplicationDefinedOrObjectDefinedError),
            VBRuntimeErrorInfo.GetErrorString(VBRuntimeErrorId.CantOpenClipboard), "the error has a description of its own");
    }

    // read or written, early or late bound, the clipboard is not reached.
    [TestMethod]
    [TestCategory("RD-VBAL 2.6.3 Runtime Errors")]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task Clipboard_ThePolicyBlocks_Raises70_AndIsNotReached(VBExecutionEngine engine)
    {
        var forms = HostOfAClipboard("secret");

        Printed(["70 None", "70", "70", "70", "70"], await RunAsync(forms,
            [
                "Dim answer As Variant, late As Object",
                "answer = \"None\"",
                "answer = Clipboard.GetText",
                "Debug.Print Err.Number & \" \" & answer",
                "Err.Clear",
                "answer = Clipboard.GetFormat(1)",
                "Debug.Print Err.Number",
                "Err.Clear",
                "Clipboard.SetText \"x\"",
                "Debug.Print Err.Number",
                "Err.Clear",
                "Clipboard.Clear",
                "Debug.Print Err.Number",
                "Err.Clear",
                "Set late = Clipboard",
                "answer = late.GetText",
                "Debug.Print Err.Number",
            ], engine, policy: ExecutionPolicy.Default with { Clipboard = new(ExecutionPolicyMode.Block) }));

        Assert.IsEmpty(forms.ReceivedCalls().Where(call => call.GetMethodInfo().Name.Contains("Clipboard", StringComparison.Ordinal)));
    }

    // halted, the name keeps the module from loading; blocked, the module loads.
    [TestMethod]
    [TestCategory("RD-VBAL 2.6.3 Runtime Errors")]
    [DataRow(ExecutionPolicyMode.Halt, 1)]
    [DataRow(ExecutionPolicyMode.Block, 0)]
    public async Task Clipboard_ThePolicyHalts_KeepsTheModuleFromLoading(ExecutionPolicyMode mode, int expected)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync(Source(["Clipboard.Clear"]), Libraries(HostOfAClipboard(), references: "RDForms"),
            profile => profile with { Policy = ExecutionPolicy.Default with { Clipboard = new(mode) } });

        Assert.HasCount(expected, errors, string.Join("; ", errors));
        Assert.IsTrue(errors.All(error => error.Contains(VBCompileErrorInfo.GetErrorString(VBCompileErrorId.BlockedByExecutionPolicy))
            && error.Contains(nameof(ExecutionCategory.Clipboard))), string.Join("; ", errors));
    }

    // a host with no RDForms.
    [TestMethod]
    public async Task Clipboard_WithNoRDForms_Raises429()
        => Printed(
            [$"429 {VBRuntimeErrorInfo.GetErrorString(VBRuntimeErrorId.ActiveXComponentCantCreateObject)}", "429", "429", "429"],
            await RunAsync(UnavailableFormHost.Instance, EachMember));
}
