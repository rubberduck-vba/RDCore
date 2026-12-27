using NSubstitute;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Native;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// The clipboard a UserForm reaches in an environment whose policy refuses it: by its own <c>Copy</c>, <c>Cut</c> and <c>Paste</c>, by its controls', and by
/// the <c>DataObject</c> an event gives. A stand-in server is what the calls reach, or do not: no real form, and never the machine's clipboard.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 2.6.3 Runtime Errors")]
public sealed class FormClipboardPolicyTests
{
    // automation is refused in every run: a form is the program's own whatever the policy says of it.
    private static ExecutionPolicy Policy(ExecutionPolicyMode clipboard)
        => ExecutionPolicy.Default with { Automation = new(ExecutionPolicyMode.Block), Clipboard = new(clipboard) };

    private static FormDescriptor Designer(params string[] textBoxes) => new(
        "Window", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
        new Dictionary<string, string> { ["Caption"] = "Window" },
        [.. textBoxes.Select((name, index) => new FormControlDescriptor(name, new FormControlClass("MSForms", "TextBox"), index, null, []))]);

    private static string Window(params string[] code) => string.Join("\r\n", [
        "VERSION 5.00",
        "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Window ",
        "   Caption         =   \"Window\"",
        "   OleObjectBlob   =   \"Window.frx\":0000",
        "End",
        "Attribute VB_Name = \"Window\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        .. code,
        string.Empty]);

    private static async Task<ExecuteResult> RunAsync(
        StandInServer server, ExecutionPolicyMode clipboard, FormDescriptor designer, string window, string[] lines, VBExecutionEngine? engine = null)
    {
        var forms = Substitute.For<IFormHost>();
        forms.IsAvailable.Returns(true);
        forms.Create(Arg.Any<FormDefinition>()).Returns(_ => new object());
        forms.When(host => host.Show(Arg.Any<object>(), Arg.Any<bool>(), Arg.Any<object?>())).Do(_ => server.RaiseDrop());
        var world = new ExternalWorld(server, UnavailableNativeLibraryHost.Instance) { Forms = forms };

        ExecuteResult? ran = null;
        await ModuleWorkspace.InspectAsync([], ModuleWorkspace.StandardModule("Program",
            ["Public Sub Main()", "    Dim o As Object, v As Variant", "    On Error Resume Next", .. lines, "End Sub"]), (_, result, _) =>
        {
            ran = result;
            return Task.CompletedTask;
        }, libraries: new ModuleWorkspace.WorkspaceLibraries(["MSForms"], ShippedLibrariesTests.Platform, Outside: world), engine: engine,
            environment: profile => profile with { Policy = Policy(clipboard) }, forms: [("Window", window, designer)]);
        return ran!;
    }

    private static string[] Printed(ExecuteResult ran)
    {
        Assert.AreEqual(ExecutionOutcome.Completed, ran.Outcome, $"{ran.ErrorMessage} {string.Join("; ", ran.Diagnostics)}");
        return [.. ran.Output.Select(line => line.Trim())];
    }

    // each way in: refused with 70 and never made where the clipboard is blocked, and made where it is allowed.
    [TestMethod]
    [DataRow("Window.TextBox1.Paste", DisplayName = "a control's, early bound")]
    [DataRow("Set o = Window.TextBox1: o.Copy", DisplayName = "a control's, late bound")]
    [DataRow("CallByName Window.TextBox1, \"cut\", VbMethod", DisplayName = "a control's, by CallByName")]
    [DataRow("CallByName Window.TextBox1, ChrW$(&HFF30) & \"aste\", VbMethod", DisplayName = "a control's, by a name with a full-width letter")]
    [DataRow("v = Window.TextBox1.CanPaste", DisplayName = "what a control says of the clipboard")]
    [DataRow("Window.Paste", DisplayName = "the form's, before its window is made")]
    [DataRow("Set o = Window: o.Copy", DisplayName = "the form's, late bound")]
    public Task ACallThatReachesTheClipboard_IsMadeOnlyWhereThePolicyAllowsIt(string statement)
        => IsMadeOnlyWhereAllowedAsync(statement, VBExecutionEngine.Interpreter);

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Window.TextBox1.Paste", DisplayName = "a control's, early bound")]
    [DataRow("Set o = Window.TextBox1: o.Copy", DisplayName = "a control's, late bound")]
    [DataRow("Window.Paste", DisplayName = "the form's, before its window is made")]
    public Task ACompiledCallThatReachesTheClipboard_IsMadeOnlyWhereThePolicyAllowsIt(string statement)
    {
        CompiledExecutionTests.RequirePayloads();
        return IsMadeOnlyWhereAllowedAsync(statement, VBExecutionEngine.Compiled);
    }

    private static async Task IsMadeOnlyWhereAllowedAsync(string statement, VBExecutionEngine engine)
    {
        var (blocked, allowed) = (new StandInServer(), new StandInServer());
        string[] lines = [statement, "Debug.Print Err.Number"];

        CollectionAssert.AreEqual(new[] { "70" }, Printed(await RunAsync(blocked, ExecutionPolicyMode.Block, Designer("TextBox1"), Window(), lines, engine)));
        CollectionAssert.AreEqual(new[] { "0" }, Printed(await RunAsync(allowed, ExecutionPolicyMode.Allow, Designer("TextBox1"), Window(), lines, engine)));
        Assert.IsEmpty(blocked.Reached, string.Join(", ", blocked.Reached));
        Assert.HasCount(1, allowed.Reached, string.Join(", ", allowed.Reached));
    }

    [TestMethod]
    [DataRow("CallByName Window.TextBox1, \"[DISPID=3]\", VbMethod", ExecutionPolicyMode.Block, DisplayName = "its number, blocked")]
    [DataRow("CallByName Window.TextBox1, \"[DISPID=3]\", VbMethod", ExecutionPolicyMode.Allow, DisplayName = "its number, allowed")]
    [DataRow("CallByName Window.TextBox1, \"Paste\" & Chr$(0), VbMethod", ExecutionPolicyMode.Block, DisplayName = "a name COM ends sooner, blocked")]
    [DataRow("CallByName Window.TextBox1, \"Paste\" & Chr$(0), VbMethod", ExecutionPolicyMode.Allow, DisplayName = "a name COM ends sooner, allowed")]
    public async Task ANameNoMemberCanHave_IsError438_AndReachesNoControl(string statement, ExecutionPolicyMode clipboard)
    {
        var server = new StandInServer();

        CollectionAssert.AreEqual(new[] { "438" }, Printed(await RunAsync(server, clipboard, Designer("TextBox1"), Window(), [statement, "Debug.Print Err.Number"])));
        Assert.IsEmpty(server.Reached, string.Join(", ", server.Reached));
    }

    [TestMethod]
    [DataRow("Window.TextBox1.Paste", DisplayName = "early bound")]
    [DataRow("Set o = Window.TextBox1: o.Paste", DisplayName = "late bound")]
    public async Task WhereThePolicyHaltsTheClipboard_AControlsPasteStopsTheProgram(string statement)
    {
        var server = new StandInServer();

        var ran = await RunAsync(server, ExecutionPolicyMode.Halt, Designer("TextBox1"), Window(), ["Debug.Print \"before\"", statement, "Debug.Print \"after\""]);

        Assert.AreEqual((ExecutionOutcome.RuntimeError, (int?)50003), (ran.Outcome, ran.ErrorNumber), ran.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "before" }, ran.Output.Select(line => line.Trim()).ToArray());
        Assert.IsEmpty(server.Reached, string.Join(", ", server.Reached));
    }

    [TestMethod]
    public async Task TheDataObjectAnEventGives_DoesNotReachTheClipboard_WhereThePolicyBlocksIt()
    {
        var server = new StandInServer();
        var window = Window(
            "Private Sub TextBox1_BeforeDropOrPaste(ByVal Cancel As MSForms.ReturnBoolean, ByVal Action As MSForms.fmAction, ByVal Data As MSForms.DataObject, "
                + "ByVal X As Single, ByVal Y As Single, ByVal Effect As MSForms.ReturnEffect, ByVal Shift As Integer)",
            "    On Error Resume Next",
            "    Data.GetFromClipboard", "    Debug.Print Err.Number", "    Err.Clear",
            "    Data.PutInClipboard", "    Debug.Print Err.Number",
            "End Sub");

        var printed = Printed(await RunAsync(server, ExecutionPolicyMode.Block, Designer("TextBox1"), window, ["Window.Show 0", "Debug.Print \"shown\""]));

        CollectionAssert.AreEqual(new[] { "70", "70", "shown" }, printed, string.Join(" | ", printed));
        Assert.IsEmpty(server.Reached, string.Join(", ", server.Reached));
    }

    // a control of Microsoft Forms and one of another library, whose late-bound Copy is one member: neither is answered by what was decided of the other.
    [TestMethod]
    public async Task TheCopyOfAControlOfAnotherLibrary_IsDecidedApart()
    {
        var server = new StandInServer();

        var printed = Printed(await RunAsync(server, ExecutionPolicyMode.Block, Designer(), Window(),
        [
            "Dim other As Object",
            "Set o = Window.Controls.Add(\"Forms.Custom.1\")",
            "Set other = Window.Controls.Add(\"Other.Custom.1\")",
            "o.Copy", "Debug.Print Err.Number", "Err.Clear",
            "other.Copy", "Debug.Print Err.Number", "Err.Clear",
            "o.Copy", "Debug.Print Err.Number",
        ]));

        CollectionAssert.AreEqual(new[] { "70", "0", "70" }, printed, string.Join(" | ", printed));
        Assert.HasCount(1, server.Reached, string.Join(", ", server.Reached));
    }

    // a control the designer names Copy, or with an accent, is not a member of Microsoft Forms.
    [TestMethod]
    [DataRow("Copy")]
    [DataRow("\u00C9tiquette")]
    public async Task ADesignersControl_IsReached_WhereThePolicyBlocksTheClipboard(string control)
    {
        var printed = Printed(await RunAsync(new StandInServer(control), ExecutionPolicyMode.Block, Designer(control), Window(),
            [$"Debug.Print Window.{control}.Text", "Set o = Window", $"Debug.Print o.{control}.Text", "Debug.Print Err.Number"]));

        CollectionAssert.AreEqual(new[] { "typed", "typed", "0" }, printed, string.Join(" | ", printed));
    }

    // a UserForm's server: its text box, its Controls, whose Add makes a control of the library its ProgID begins with, and the calls that reach the clipboard.
    private sealed class StandInServer(string textBox = "TextBox1") : IAutomationServer
    {
        private readonly object _textBox = new();
        private readonly object _controls = new();
        private readonly Dictionary<object, string> _classes = new(ReferenceEqualityComparer.Instance);
        private IAutomationEventSink? _sink;

        public List<string> Reached { get; } = [];

        public bool IsAvailable => true;

        public object CreateObject(string progId) => throw new AutomationException(unchecked((int)0x800401F3));

        public void RaiseDrop() => _sink!.OnEvent(new AutomationEvent("BeforeDropOrPaste",
            [Of("MSForms.ReturnBoolean"), 3, Of("MSForms.DataObject"), 0f, 0f, Of("MSForms.ReturnEffect"), (short)0], isSynchronous: true, _ => { }));

        private object Of(string className)
        {
            var made = new object();
            _classes[made] = className;
            return made;
        }

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            if (string.Equals(member, textBox, StringComparison.OrdinalIgnoreCase))
            {
                return _textBox;
            }

            switch (member.TrimEnd('\0').ToUpperInvariant())
            {
                case "CONTROLS":
                    return _controls;
                case "ADD":
                    return Of((string)arguments[0]! == "Forms.Custom.1" ? "MSForms.Custom" : "Other.Custom");
                case "TEXT":
                    return "typed";
                case "COPY" or "CUT" or "PASTE" or "CANPASTE" or "GETFROMCLIPBOARD" or "PUTINCLIPBOARD" or "[DISPID=3]" or "\uFF30ASTE":
                    Reached.Add(member);
                    return member.Equals("CanPaste", StringComparison.OrdinalIgnoreCase) ? true : null;
                default:
                    throw new AutomationException(unchecked((int)0x80020006));
            }
        }

        public string? ClassNameOf(object target)
            => ReferenceEquals(target, _textBox) ? "MSForms.TextBox"
            : ReferenceEquals(target, _controls) ? "MSForms.Controls"
            : _classes.GetValueOrDefault(target);

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink)
        {
            if (ReferenceEquals(source, _textBox))
            {
                _sink = sink;
            }
        }

        public void Unadvise(object source)
        {
        }

        public void Release(object handle)
        {
        }
    }
}
