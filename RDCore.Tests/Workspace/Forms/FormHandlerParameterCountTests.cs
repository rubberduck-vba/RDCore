using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Native;
using RDCore.Forms.Xaml;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.External;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// An event calls a form's event procedure only when it declares as many parameters as the event gives: one that declares more, or fewer, is left alone, with no
/// error, as the hint RDC00407 says. <c>QueryClose</c>, <c>QueryUnload</c> and <c>Unload</c>, which the session asks, are still called with another number. A
/// stand-in server and form host raise the events as <c>Show</c> is called: these run on any platform.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class FormHandlerParameterCountTests
{
    // a UserForm's events: Initialize and Terminate (the session's), QueryClose (asked, right here alone), its own Click, a control's, and a control's extender's.
    private static readonly string[] UserFormHandlers =
    [
        "Private Sub UserForm_Initialize()", "    Debug.Print \"Initialize\"", "End Sub",
        "Private Sub UserForm_Click()", "    Debug.Print \"Click\"", "End Sub",
        "Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)", "    Debug.Print \"QueryClose\"", "End Sub",
        "Private Sub UserForm_Terminate()", "    Debug.Print \"Terminate\"", "End Sub",
        "Private Sub CommandButton1_Click()", "    Debug.Print \"CommandButton1_Click\"", "End Sub",
        "Private Sub TextBox1_Enter()", "    Debug.Print \"TextBox1_Enter\"", "End Sub",
        "Private Sub TextBox1_MouseMove(ByVal Button As Integer, ByVal Shift As Integer, ByVal X As Single, ByVal Y As Single)",
        "    Debug.Print \"TextBox1_MouseMove\"", "End Sub",
    ];

    private static readonly string[] UserFormHandlersOfOtherParameters =
    [
        "Private Sub UserForm_Initialize(x As Long)", "    Debug.Print \"Initialize\"", "End Sub",
        "Private Sub UserForm_Click(x As Long)", "    Debug.Print \"Click\"", "End Sub",
        "Private Sub UserForm_Terminate(x As Long)", "    Debug.Print \"Terminate\"", "End Sub",
        "Private Sub CommandButton1_Click(x As Long)", "End Sub",
        "Private Sub TextBox1_Enter(x As Long)", "    Debug.Print \"TextBox1_Enter\"", "End Sub",
        "Private Sub TextBox1_MouseMove(Button As Integer)", "    Debug.Print \"TextBox1_MouseMove\"", "End Sub",
    ];

    // a form of Visual Basic 6.0's model, a .frm's or a .rdform's: Load (the session's), QueryUnload and Unload (asked, right here alone), its own Click and its
    // controls'.
    private static readonly string[] FormHandlers =
    [
        "Private Sub Form_Load()", "    Debug.Print \"Load\"", "End Sub",
        "Private Sub Form_Click()", "    Debug.Print \"Click\"", "End Sub",
        "Private Sub Form_QueryUnload(Cancel As Integer, UnloadMode As Integer)", "    Debug.Print \"QueryUnload\"", "End Sub",
        "Private Sub Form_Unload(Cancel As Integer)", "    Debug.Print \"Unload\"", "End Sub",
        "Private Sub Command1_Click()", "    Debug.Print \"Command1_Click\"", "End Sub",
        "Private Sub Text1_KeyPress(KeyAscii As Integer)", "    Debug.Print \"Text1_KeyPress\"", "    KeyAscii = 0", "End Sub",
        "Public Sub CallIt()", "    Command1_Click", "End Sub",
    ];

    private static readonly string[] FormHandlersOfOtherParameters =
    [
        "Private Sub Form_Load(x As Long)", "    Debug.Print \"Load\"", "End Sub",
        "Private Sub Form_Click(x As Long)", "    Debug.Print \"Click\"", "End Sub",
        "Private Sub Command1_Click(x As Long)", "    Debug.Print \"Command1_Click \" & x", "End Sub",
        "Private Sub Text1_KeyPress()", "End Sub",
        // the code's own call of a procedure an event does not call runs it.
        "Public Sub CallIt()", "    Command1_Click 1", "End Sub",
    ];

    [TestMethod]
    [DataRow(false, new[] { "Initialize", "CommandButton1_Click", "TextBox1_Enter", "TextBox1_MouseMove", "Click", "shown", "QueryClose", "Terminate", "done" },
        DisplayName = "as many parameters as the event: called")]
    [DataRow(true, new[] { "shown", "done" }, DisplayName = "one too many, or too few: not called")]
    public async Task AUserFormsEvent_CallsItsHandler_OnlyWithAsManyParameters(bool others, string[] printed)
    {
        var source = string.Join("\r\n", [
            "VERSION 5.00",
            "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Window ",
            "   Caption         =   \"Window\"",
            "   OleObjectBlob   =   \"Window.frx\":0000",
            "End",
            .. Attributes("Window"),
            .. others ? UserFormHandlersOfOtherParameters : UserFormHandlers,
            string.Empty]);
        var designer = new FormDescriptor(
            "Window", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
            new Dictionary<string, string> { ["Caption"] = "Window" },
            [
                new FormControlDescriptor("TextBox1", new FormControlClass("MSForms", "TextBox"), 0, null, []),
                new FormControlDescriptor("CommandButton1", new FormControlClass("MSForms", "CommandButton"), 1, null, []),
            ]);
        var server = new StandInServer("TextBox1", "CommandButton1");
        var forms = new StandInForms(form =>
        {
            server.Raise(server.Control("CommandButton1"), "Click");
            server.Raise(server.Control("TextBox1"), "Enter");
            server.Raise(server.Control("TextBox1"), "MouseMove", (short)1, (short)0, 2f, 3f);
            server.Raise(form, "Click");
        });

        var output = await RunAsync(server, forms, ["MSForms"], ("Window", source, designer), language: null,
            "Window.Show 0", "Debug.Print \"shown\"", "Unload Window", "Debug.Print \"done\"");

        CollectionAssert.AreEqual(printed, output, string.Join(" | ", output));
    }

    [TestMethod]
    [DataRow(false, new[] { "Load", "Command1_Click", "cmd_Click 1", "Text1_KeyPress", "Click", "Command1_Click", "QueryUnload", "Unload", "loaded 0" }, (short)0,
        DisplayName = "as many parameters as the event: called")]
    [DataRow(true, new[] { "Command1_Click 1", "loaded 0" }, (short)65, DisplayName = "one too many, or too few: not called")]
    public async Task AVisualBasicFormsEvent_CallsItsHandler_OnlyWithAsManyParameters(bool others, string[] printed, short keyAscii)
    {
        // cmd is a control array, whose events give the Index first: cmd_Click(), with as many parameters as Click alone, has one too few.
        string[] arrayHandler = others
            ? ["Private Sub cmd_Click()", "    Debug.Print \"cmd_Click\"", "End Sub"]
            : ["Private Sub cmd_Click(Index As Integer)", "    Debug.Print \"cmd_Click \" & Index", "End Sub"];
        var source = string.Join("\r\n", [
            "VERSION 5.00",
            "Begin VB.Form Form1 ",
            "   Caption         =   \"Form1\"",
            "   Begin VB.CommandButton Command1 ",
            "      Height          =   375",
            "   End",
            "   Begin VB.TextBox Text1 ",
            "      Height          =   375",
            "   End",
            "   Begin VB.CommandButton cmd ",
            "      Index           =   0",
            "   End",
            "   Begin VB.CommandButton cmd ",
            "      Index           =   1",
            "   End",
            "End",
            .. Attributes("Form1"),
            .. others ? FormHandlersOfOtherParameters : FormHandlers,
            .. arrayHandler,
            string.Empty]);
        var server = new StandInServer("Command1", "Text1", "cmd");
        object?[] key = [(short)65];
        var forms = new StandInForms(form =>
        {
            server.Raise(server.Control("Command1"), "Click");
            server.Raise(server.Control("cmd"), "Click", (short)1);
            server.Raise(server.Control("Text1"), "KeyPress", key);
            server.Raise(form, "Click");
        });

        var output = await RunAsync(server, forms, [], ("Form1", source, FormDesigner.Read(source)!), SupportedLanguages.VB6,
            "Form1.Show", "Form1.CallIt", "Unload Form1", "Debug.Print \"loaded \" & Forms.Count");

        CollectionAssert.AreEqual(printed, output, string.Join(" | ", output));
        Assert.AreEqual(keyAscii, key[0], "what the server finds in KeyAscii");
    }

    [TestMethod]
    [DataRow(false, new[] { "Load", "Command1_Click", "Text1_KeyPress", "Click", "Command1_Click", "QueryUnload", "Unload", "loaded 0" }, (short)0,
        DisplayName = "as many parameters as the event: called")]
    [DataRow(true, new[] { "Command1_Click 1", "loaded 0" }, (short)65, DisplayName = "one too many, or too few: not called")]
    public async Task AnRDFormsFormsEvent_CallsItsHandler_OnlyWithAsManyParameters(bool others, string[] printed, short keyAscii)
    {
        const string Document =
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Caption=\"Form1\">\n" +
            "  <CommandButton Name=\"Command1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"24\" TabIndex=\"0\" />\n" +
            "  <TextBox Name=\"Text1\" Left=\"8\" Top=\"40\" Width=\"81\" Height=\"19\" TabIndex=\"1\" />\n" +
            "</Form>\n";
        var source = string.Join("\r\n", [.. Attributes("Form1"), .. others ? FormHandlersOfOtherParameters : FormHandlers, string.Empty]);
        var server = new StandInServer("Command1", "Text1");
        object?[] key = [(short)65];
        var forms = new StandInForms(form =>
        {
            server.Raise(server.Control("Command1"), "Click");
            server.Raise(server.Control("Text1"), "KeyPress", key);
            server.Raise(form, "Click");
        });

        var output = await RunAsync(server, forms, [], ("Form1", source, FormXamlDocumentReader.DescriptorOf(Document)), SupportedLanguages.VB6,
            "Form1.Show", "Form1.CallIt", "Unload Form1", "Debug.Print \"loaded \" & Forms.Count");

        CollectionAssert.AreEqual(printed, output, string.Join(" | ", output));
        Assert.AreEqual(keyAscii, key[0], "what the server finds in KeyAscii");
    }

    // RDForms gives a UserForm's key handler the key itself, which Microsoft Forms gives in an object: what the handler leaves in it is what the control gets.
    [TestMethod]
    public async Task AUserFormsHandlers_AreCalled_AndChangeTheKey_AfterThePort()
    {
        var code = PortedHandlersTests.PortedUserForm(multiSelect: false, PortedHandlersTests.UserForm1With(
            "Private Sub UserForm_Activate()", "    Debug.Print \"Activate\"", "End Sub",
            "Private Sub UserForm_Resize()", "    Debug.Print \"Resize\"", "End Sub",
            "Private Sub UserForm_DblClick(ByVal Cancel As MSForms.ReturnBoolean)", "    Debug.Print \"DblClick\"", "End Sub",
            "Private Sub List1_KeyDown(ByVal KeyCode As MSForms.ReturnInteger, ByVal Shift As Integer)",
            "    Debug.Print KeyCode & \",\" & Shift",
            "    If KeyCode = vbKeyDelete Then KeyCode = 0",
            "End Sub",
            "Private Sub List1_KeyPress(ByVal KeyAscii As MSForms.ReturnInteger)",
            "    Debug.Print Chr(KeyAscii)",
            "    KeyAscii.Value = Asc(UCase(Chr(KeyAscii.Value)))",
            "End Sub",
            "Private Sub List1_DblClick(ByVal Cancel As MSForms.ReturnBoolean)", "    Cancel = True", "End Sub"));
        var server = new StandInServer("List1");
        object?[] down = [(short)46, (short)1];
        object?[] key = [(short)97];
        object?[] cancel = [false];
        var forms = new StandInForms(form =>
        {
            server.Raise(form, "Activate");
            server.Raise(form, "Resize");
            server.Raise(form, "DblClick", false);
            server.Raise(server.Control("List1"), "KeyDown", down);
            server.Raise(server.Control("List1"), "KeyPress", key);
            server.Raise(server.Control("List1"), "DblClick", cancel);
        });

        var output = await RunAsync(server, forms, [], ("UserForm1", code, PortedHandlersTests.RDFormsUserForm1(multiSelect: false)), SupportedLanguages.VB6,
            "UserForm1.Show", "Unload UserForm1");

        CollectionAssert.AreEqual(new[] { "Activate", "Resize", "DblClick", "46,1", "a" }, output, string.Join(" | ", output));
        Assert.AreEqual((short)0, down[0], "what the server finds in KeyCode");
        Assert.AreEqual((short)65, key[0], "what the server finds in KeyAscii");
        Assert.AreEqual(true, cancel[0], "what the server finds in Cancel");
    }

    // QueryClose is asked: one that declares another number of parameters is called, with 0 for what the event does not give, and can cancel. The cancelled form
    // is unloaded by a second Unload.
    [TestMethod]
    [DataRow("", "", new[] { "Unload Window" }, new[] { "QueryClose", "Terminate", "done" }, DisplayName = "no parameters: called")]
    [DataRow("Cancel As Integer", "    If Asked = 0 Then Cancel = 1: Asked = 1", new[] { "Unload Window", "Debug.Print \"kept\"", "Unload Window" },
        new[] { "QueryClose", "kept", "QueryClose", "Terminate", "done" }, DisplayName = "one too few: called, and it cancels")]
    public async Task AUserFormsQueryClose_WithAnotherCount_IsStillCalled(string parameters, string cancel, string[] unload, string[] printed)
    {
        var source = string.Join("\r\n", [
            "VERSION 5.00",
            "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Window ",
            "   Caption         =   \"Window\"",
            "   OleObjectBlob   =   \"Window.frx\":0000",
            "End",
            .. Attributes("Window"),
            "Private Asked As Long",
            $"Private Sub UserForm_QueryClose({parameters})", "    Debug.Print \"QueryClose\"", cancel, "End Sub",
            "Private Sub UserForm_Terminate()", "    Debug.Print \"Terminate\"", "End Sub",
            string.Empty]);
        var designer = new FormDescriptor(
            "Window", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
            new Dictionary<string, string> { ["Caption"] = "Window" }, []);

        var output = await RunAsync(new StandInServer(), new StandInForms(_ => { }), ["MSForms"], ("Window", source, designer), language: null,
            ["Window.Show 0", .. unload, "Debug.Print \"done\""]);

        CollectionAssert.AreEqual(printed, output, string.Join(" | ", output));
    }

    // QueryUnload and Unload are asked, as QueryClose is.
    [TestMethod]
    [DataRow("Form_Unload()", "", new[] { "Unload Form1" }, new[] { "Unload", "loaded 0" }, DisplayName = "no parameters: called")]
    [DataRow("Form_QueryUnload(Cancel As Integer)", "    If Asked = 0 Then Cancel = 1: Asked = 1",
        new[] { "Unload Form1", "Debug.Print \"loaded \" & Forms.Count", "Unload Form1" }, new[] { "QueryUnload", "loaded 1", "QueryUnload", "loaded 0" },
        DisplayName = "one too few: called, and it cancels")]
    public async Task AVisualBasicFormsUnload_WithAnotherCount_IsStillCalled(string handler, string cancel, string[] unload, string[] printed)
    {
        var name = handler["Form_".Length..handler.IndexOf('(')];
        var source = string.Join("\r\n", [
            "VERSION 5.00",
            "Begin VB.Form Form1 ",
            "   Caption         =   \"Form1\"",
            "End",
            .. Attributes("Form1"),
            "Private Asked As Long",
            $"Private Sub {handler}", $"    Debug.Print \"{name}\"", cancel, "End Sub",
            string.Empty]);

        var output = await RunAsync(new StandInServer(), new StandInForms(_ => { }), [], ("Form1", source, FormDesigner.Read(source)!), SupportedLanguages.VB6,
            ["Form1.Show", .. unload, "Debug.Print \"loaded \" & Forms.Count"]);

        CollectionAssert.AreEqual(printed, output, string.Join(" | ", output));
    }

    private static string[] Attributes(string name) =>
    [
        $"Attribute VB_Name = \"{name}\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
    ];

    private static Task<string[]> RunAsync(
        StandInServer server, StandInForms forms, string[] references, (string Name, string Source, FormDescriptor Designer) form, SupportedLanguage? language,
        params string[] body)
    {
        var world = new ExternalWorld(server, UnavailableNativeLibraryHost.Instance) { Forms = forms };
        return ModuleWorkspace.RunAsync(
            [], $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", body)}\r\nEnd Sub\r\n",
            new ModuleWorkspace.WorkspaceLibraries(references, ShippedLibrariesTests.Platform, Outside: world), [form], language);
    }

    // a server whose objects are a form's controls, by name, which raise what the test says.
    private sealed class StandInServer(params string[] controls) : IAutomationServer
    {
        private readonly Dictionary<object, IAutomationEventSink> _sinks = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, object> _controls = controls.ToDictionary(name => name, _ => new object(), StringComparer.OrdinalIgnoreCase);

        public bool IsAvailable => true;

        public object Control(string name) => _controls[name];

        // an object nobody listens to is a mistake of the test's: a handler that is not called would look the same.
        public void Raise(object source, string name, params object?[] arguments)
            => _sinks[source].OnEvent(new AutomationEvent(name, arguments, isSynchronous: true, _ => { }));

        public object CreateObject(string progId) => throw new AutomationException(unchecked((int)0x800401F3));

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
            => _controls.TryGetValue(member, out var control) ? control : throw new AutomationException(unchecked((int)0x80020006));

        public string? ClassNameOf(object target) => null;

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink) => _sinks[source] = sink;

        public void Unadvise(object source) => _ = _sinks.Remove(source);

        public void Release(object handle)
        {
        }
    }

    // forms with no window: the first that is shown raises its events then.
    private sealed class StandInForms(Action<object> shown) : IFormHost
    {
        private readonly Dictionary<object, string> _captions = new(ReferenceEqualityComparer.Instance);
        private bool _shown;

        public bool IsAvailable => true;

        public bool HostsVisualBasic6Forms => true;

        public object Create(FormDefinition form) => new object();

        public void Show(object form, bool modal, object? owner = null)
        {
            if (!_shown)
            {
                _shown = true;
                shown(form);
            }
        }

        public void Hide(object form)
        {
        }

        public bool IsShown(object form) => false;

        public string GetCaption(object form) => _captions.GetValueOrDefault(form, string.Empty);

        public void SetCaption(object form, string caption) => _captions[form] = caption;

        public FormBounds GetBounds(object form) => default;

        public void SetBounds(object form, FormBounds bounds)
        {
        }

        public void Leave(object form)
        {
        }

        public void Destroy(object form)
        {
        }

        public void Hold(bool running)
        {
        }

        public void DoEvents()
        {
        }
    }
}
