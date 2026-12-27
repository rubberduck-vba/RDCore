using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Native;
using RDCore.Forms.Xaml;
using RDCore.SDK.Semantics;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.External;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// An event calls a form's event procedure only when it declares the event's parameters. One with other parameters loads when it has nothing in it, is left alone,
/// with no error, as the hint RDC00407 says, and stops nothing: a form whose <c>QueryClose</c>, <c>QueryUnload</c> or <c>Unload</c> is one is unloaded. A
/// stand-in server and form host raise the events as <c>Show</c> is called: these run on any platform.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class FormHandlerParameterCountTests
{
    // a UserForm's events: Initialize and Terminate (the session's), QueryClose (asked, right here alone), its own Click, the form
    // object's Activate, a control's, and a control's extender's.
    private static readonly string[] UserFormHandlers =
    [
        "Private Sub UserForm_Initialize()", "    Debug.Print \"Initialize\"", "End Sub",
        "Private Sub UserForm_Click()", "    Debug.Print \"Click\"", "End Sub",
        "Private Sub UserForm_Activate()", "    Debug.Print \"Activate\"", "End Sub",
        "Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)", "    Debug.Print \"QueryClose\"", "End Sub",
        "Private Sub UserForm_Terminate()", "    Debug.Print \"Terminate\"", "End Sub",
        "Private Sub CommandButton1_Click()", "    Debug.Print \"CommandButton1_Click\"", "End Sub",
        "Private Sub TextBox1_Enter()", "    Debug.Print \"TextBox1_Enter\"", "End Sub",
        "Private Sub TextBox1_MouseMove(ByVal Button As Integer, ByVal Shift As Integer, ByVal X As Single, ByVal Y As Single)",
        "    Debug.Print \"TextBox1_MouseMove\"", "End Sub",
    ];

    private static readonly string[] UserFormHandlersOfOtherParameters =
    [
        "Private Sub UserForm_Initialize(x As Long)", "End Sub",
        "Private Sub UserForm_Click(x As Long)", "End Sub",
        "Private Sub UserForm_Terminate(x As Long)", "End Sub",
        "Private Sub CommandButton1_Click(x As Long)", "End Sub",
        "Private Sub TextBox1_Enter(x As Long)", "End Sub",
        "Private Sub TextBox1_MouseMove(Button As Integer)", "End Sub",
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
        "Private Sub Form_Load(x As Long)", "End Sub",
        "Private Sub Form_Click(x As Long)", "End Sub",
        "Private Sub Command1_Click(x As Long)", "End Sub",
        "Private Sub Text1_KeyPress()", "End Sub",
        // the code can still call a procedure an event does not call.
        "Public Sub CallIt()", "    Command1_Click 1", "    Debug.Print \"called\"", "End Sub",
    ];

    [TestMethod]
    [DataRow(false, new[] { "Initialize", "CommandButton1_Click", "TextBox1_Enter", "TextBox1_MouseMove", "Click", "Activate", "shown", "QueryClose", "Terminate", "done" },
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
            server.Raise(form, "Activate");
        });

        var output = await RunAsync(server, forms, ["MSForms"], ("Window", source, designer), language: null,
            "Window.Show 0", "Debug.Print \"shown\"", "Unload Window", "Debug.Print \"done\"");

        CollectionAssert.AreEqual(printed, output, string.Join(" | ", output));
    }

    [TestMethod]
    [DataRow(false, new[] { "Load", "Command1_Click", "cmd_Click 1", "Text1_KeyPress", "Click", "Command1_Click", "QueryUnload", "Unload", "loaded 0" }, (short)0,
        DisplayName = "as many parameters as the event: called")]
    [DataRow(true, new[] { "called", "loaded 0" }, (short)65, DisplayName = "one too many, or too few: not called")]
    public async Task AVisualBasicFormsEvent_CallsItsHandler_OnlyWithAsManyParameters(bool others, string[] printed, short keyAscii)
    {
        // cmd is a control array, whose events give the Index first: cmd_Click(), with as many parameters as Click alone, has one too few.
        string[] arrayHandler = others
            ? ["Private Sub cmd_Click()", "End Sub"]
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
    [DataRow(true, new[] { "called", "loaded 0" }, (short)65, DisplayName = "one too many, or too few: not called")]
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

    private const string Distances = "ActionX As RDForms.fmScrollAction, ActionY As RDForms.fmScrollAction, RequestDx As Single, RequestDy As Single, "
        + "ActualDx As Single, ActualDy As Single";

    // an RDForms form's events are those of RDForms.Form, where VB.Form has a DblClick with no Cancel and no ViewScroll. What the event calls is what the editor
    // takes for its handler: the other, which compiles with nothing in it, is the hint RDC00407's.
    [TestMethod]
    [DataRow("Form", "DblClick", "Cancel As Boolean", "Cancel = True", true, DisplayName = "the form's DblClick, with its Cancel")]
    [DataRow("Form", "DblClick", "", "", false, DisplayName = "the form's DblClick, as VB6 declares it")]
    [DataRow("Form", "ViewScroll", Distances, "Debug.Print ActionX & ActionY & RequestDx & RequestDy & ActualDx & ActualDy", true, DisplayName = "the form's ViewScroll")]
    [DataRow("Frame1", "ViewScroll", Distances, "Debug.Print ActionX & ActionY & RequestDx & RequestDy & ActualDx & ActualDy", true, DisplayName = "a Frame's ViewScroll")]
    public async Task AnRDFormsEvent_CallsWhatTheEditorTakesForItsHandler(string source, string raised, string parameters, string body, bool isCalled)
    {
        const string Document =
            "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Caption=\"Form1\">\n" +
            "  <Frame Name=\"Frame1\" Left=\"8\" Top=\"8\" Width=\"81\" Height=\"60\" TabIndex=\"0\" />\n" +
            "</Form>\n";
        var name = $"{source}_{raised}";
        string[] statements = isCalled ? ["    Debug.Print \"called\"", $"    {body}"] : [];
        var code = string.Join("\r\n", [.. Attributes("Form1"), $"Private Sub {name}({parameters})", .. statements, "End Sub", string.Empty]);
        (string, string, FormDescriptor) form = ("Form1", code, FormXamlDocumentReader.DescriptorOf(Document));
        var server = new StandInServer("Frame1");
        object?[] arguments = raised == "DblClick" ? [false] : [1, 2, 3f, 4f, 5f, 6f];
        var forms = new StandInForms(shown => server.Raise(source == "Form" ? shown : server.Control(source), raised, arguments));

        var output = await RunAsync(server, forms, [], form, SupportedLanguages.VB6, "Form1.Show", "Unload Form1", "Debug.Print \"done\"");
        var payload = await ModuleWorkspace.SemanticsAsync([], "Attribute VB_Name = \"Program\"\r\n", language: SupportedLanguages.VB6,
            libraries: new ModuleWorkspace.WorkspaceLibraries([], ShippedLibrariesTests.Platform), forms: [form]);
        var role = payload.Modules.Single(module => module.Module.Fragment.TrimStart('#') == "Form1").Declarations.First(declared => declared.Name == name).Role;

        string[] printed = !isCalled ? ["done"] : raised == "DblClick" ? ["called", "done"] : ["called", "123456", "done"];
        CollectionAssert.AreEqual(printed, output, string.Join(" | ", output));
        Assert.AreEqual(isCalled ? DeclarationRole.EventHandler : DeclarationRole.UnmatchedEventHandler, role);
        if (raised == "DblClick")
        {
            Assert.AreEqual(isCalled, arguments[0], "what the server finds in Cancel");
        }
    }

    // RDForms raises a DblClick with its Cancel on a form that is not ported too, whose handlers VB6 gives none. The port writes it.
    [TestMethod]
    public async Task AVisualBasicFormsDblClick_CallsItsHandler_BeforeAndAfterThePort()
    {
        var source = string.Join("\r\n", [
            "VERSION 5.00",
            "Begin VB.Form Form1 ",
            "   Caption         =   \"Form1\"",
            "   Begin VB.TextBox Text1 ",
            "      Height          =   375",
            "   End",
            "End",
            .. Attributes("Form1"),
            "Private Sub Form_DblClick()", "    Debug.Print \"form\"", "End Sub",
            "Private Sub Text1_DblClick()", "    Debug.Print \"text\"", "End Sub",
            string.Empty]);
        var (code, designer) = await RDCore.Tests.External.PortedHandlersTests.PortedAsync(source);
        foreach (var form in new[] { ("Form1", source, FormDesigner.Read(source)!), ("Form1", code, designer) })
        {
            var server = new StandInServer("Text1");
            var forms = new StandInForms(shown =>
            {
                server.Raise(shown, "DblClick", false);
                server.Raise(server.Control("Text1"), "DblClick", false);
            });

            var output = await RunAsync(server, forms, [], form, SupportedLanguages.VB6, "Form1.Show", "Unload Form1");

            CollectionAssert.AreEqual(new[] { "form", "text" }, output, $"{form.Item3.Kind}: {string.Join(" | ", output)}");
        }
    }

    // RDForms gives a UserForm's key handler the key itself, which Microsoft Forms gives in an object: what the handler leaves in it is what the control gets.
    [TestMethod]
    public async Task AUserFormsHandlers_AreCalled_AndChangeTheKey_AfterThePort()
    {
        var code = RDCore.Tests.External.PortedHandlersTests.PortedUserForm(multiSelect: false, RDCore.Tests.External.PortedHandlersTests.UserForm1With(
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

        var output = await RunAsync(server, forms, [],
            ("UserForm1", code, RDCore.Tests.External.PortedHandlersTests.RDFormsUserForm1(multiSelect: false)), SupportedLanguages.VB6, "UserForm1.Show", "Unload UserForm1");

        CollectionAssert.AreEqual(new[] { "Activate", "Resize", "DblClick", "46,1", "a" }, output, string.Join(" | ", output));
        Assert.AreEqual((short)0, down[0], "what the server finds in KeyCode");
        Assert.AreEqual((short)65, key[0], "what the server finds in KeyAscii");
        Assert.AreEqual(true, cancel[0], "what the server finds in Cancel");
    }

    [TestMethod]
    [DataRow("", DisplayName = "no parameters")]
    [DataRow("Cancel As Integer", DisplayName = "one too few")]
    [DataRow("Cancel As Long, CloseMode As Integer", DisplayName = "another type")]
    [DataRow("ByVal Cancel As Integer, ByVal CloseMode As Integer", DisplayName = "ByVal for ByRef")]
    public async Task AUserFormsEmptyQueryClose_WithOtherParameters_IsNotCalled_AndTheFormUnloads(string parameters)
    {
        var source = string.Join("\r\n", [
            "VERSION 5.00",
            "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Window ",
            "   Caption         =   \"Window\"",
            "   OleObjectBlob   =   \"Window.frx\":0000",
            "End",
            .. Attributes("Window"),
            $"Private Sub UserForm_QueryClose({parameters})", "End Sub",
            "Private Sub UserForm_Terminate()", "    Debug.Print \"Terminate\"", "End Sub",
            string.Empty]);
        var designer = new FormDescriptor(
            "Window", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
            new Dictionary<string, string> { ["Caption"] = "Window" }, []);

        var output = await RunAsync(new StandInServer(), new StandInForms(_ => { }), ["MSForms"], ("Window", source, designer), language: null,
            "Window.Show 0", "Unload Window", "Debug.Print \"done\"");

        CollectionAssert.AreEqual(new[] { "Terminate", "done" }, output, string.Join(" | ", output));
    }

    [TestMethod]
    [DataRow("Form_Unload()", DisplayName = "Unload, no parameters")]
    [DataRow("Form_Unload(Cancel As Long)", DisplayName = "Unload, another type")]
    [DataRow("Form_QueryUnload(Cancel As Integer)", DisplayName = "QueryUnload, one too few")]
    [DataRow("Form_QueryUnload(ByVal Cancel As Integer, ByVal UnloadMode As Integer)", DisplayName = "QueryUnload, ByVal for ByRef")]
    public async Task AVisualBasicFormsEmptyUnload_WithOtherParameters_IsNotCalled_AndTheFormUnloads(string handler)
    {
        var source = string.Join("\r\n", [
            "VERSION 5.00",
            "Begin VB.Form Form1 ",
            "   Caption         =   \"Form1\"",
            "End",
            .. Attributes("Form1"),
            $"Private Sub {handler}", "End Sub",
            string.Empty]);

        var output = await RunAsync(new StandInServer(), new StandInForms(_ => { }), [], ("Form1", source, FormDesigner.Read(source)!), SupportedLanguages.VB6,
            "Form1.Show", "Unload Form1", "Debug.Print \"loaded \" & Forms.Count");

        CollectionAssert.AreEqual(new[] { "loaded 0" }, output, string.Join(" | ", output));
    }

    // a mouse event of a control of another library is described with its positions as Longs, passed by value, and VB6 declares them as Singles, by reference: the
    // handler written VB6's way is called, and gets each argument as the type it declares it as.
    [TestMethod]
    public async Task AnotherLibrarysMouseEvent_CallsAHandlerWrittenAsVB6DeclaresIt_OfTheControlAndOfAVariable()
    {
        const string Header = "(Button As Integer, Shift As Integer, x As Single, y As Single)";
        var source = string.Join("\r\n", [
            "VERSION 5.00",
            "Begin VB.Form Form1 ",
            "   Caption         =   \"Form1\"",
            "   Begin MSComctlLib.ListView ListView1 ",
            "      Height          =   375",
            "   End",
            "End",
            .. Attributes("Form1"),
            "Private WithEvents Other As MSComctlLib.ListView",
            "Private Sub Form_Load()", "    Set Other = ListView1", "End Sub",
            $"Private Sub ListView1_MouseDown{Header}", "    Debug.Print \"control \" & Button & \" \" & (x + 0.5) & \" \" & TypeName(y)", "End Sub",
            $"Private Sub Other_MouseDown{Header}", "    Debug.Print \"variable \" & Button & \" \" & (x + 0.5) & \" \" & TypeName(y)", "End Sub",
            string.Empty]);
        var server = new StandInServer("ListView1");
        var forms = new StandInForms(_ => server.Raise(server.Control("ListView1"), "MouseDown", (short)1, (short)0, 120, 240));

        var output = await RunAsync(server, forms, ["MSComctlLib"], ("Form1", source, FormDesigner.Read(source)!), SupportedLanguages.VB6, "Form1.Show", "Unload Form1");

        CollectionAssert.AreEqual(new[] { "control 1 120.5 Single", "variable 1 120.5 Single" }, output, string.Join(" | ", output));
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
