using Avalonia.Controls;
using Avalonia.Threading;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.External.Native;
using RDCore.External.Windows.Automation;
using RDCore.External.Windows.Forms;
using RDCore.Forms.Avalonia.Rendering;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using RDCore.Tests.Workspace.Forms;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.Versioning;

namespace RDCore.Tests.External;

/// <summary>
/// What the platform and a form host do with a form that its program let go of, or whose <c>Initialize</c> failed, and with a control that the program
/// removed. A program with each kind of form runs in its own process and through an external host: a VB6 form and an RDForms form in RDForms' headless
/// windows; a UserForm in a stand-in for Microsoft Forms, and in Microsoft Forms where the machine has it.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class FormsAreLetGoOfTests
{
    private const string Closed = "closed by its user";

    // a program that makes one form in each way there is to let go of one, and says which way it is before it does.
    private static string Ways(FormDesignerKind kind, bool closes = true)
    {
        // a UserForm that is never unloaded goes with its last reference; a form of VB6's model is loaded until it is unloaded.
        var letGo = kind == FormDesignerKind.MSForms ? "" : "    Unload f";
        return string.Join("\r\n",
            "Attribute VB_Name = \"Program\"", "Option Explicit", "Public Failing As Boolean",
            "Public Sub Main()",
            "    Unloaded", closes ? "    ClosedByItsUser" : "", "    NeverShown", "    HiddenOnly", "    Failed", "    FailedByItsName", kind == FormDesignerKind.MSForms ? "    Added" : "", "    Failing = False",
            "    Debug.Print \"done \" & Forgotten",
            // a program that leaves a form of VB6's model loaded would never end.
            "    If Forgotten > 0 Then End", "End Sub",
            "Private Sub Unloaded()", "    Dim f As View", "    Set f = New View", "    f.Caption = \"unloaded\"", "    f.Show 0", "    DoEvents", "    Unload f", "End Sub",
            "Private Sub ClosedByItsUser()", "    Dim f As View", "    Set f = New View", $"    f.Caption = \"{Closed}\"", "    f.Show 1", "End Sub",
            "Private Sub NeverShown()", "    Dim f As View", "    Set f = New View", "    f.Caption = \"never shown\"", letGo, "End Sub",
            "Private Sub HiddenOnly()", "    Dim f As View", "    Set f = New View", "    f.Caption = \"hidden\"", "    f.Show 0", "    DoEvents", "    f.Hide", letGo, "End Sub",
            "Private Sub Failed()", "    Dim f As View", "    Failing = True", "    On Error Resume Next", "    Set f = New View", "    Debug.Print Err.Number & \" \" & (f Is Nothing)", "End Sub",
            "Private Sub FailedByItsName()", "    On Error Resume Next", "    Load View", "    Debug.Print Err.Number", "End Sub",
            kind == FormDesignerKind.MSForms ? Adding : "",
            "Private Function Forgotten() As Long", kind == FormDesignerKind.MSForms ? "    Forgotten = UserForms.Count" : "    Forgotten = Forms.Count", "End Function",
            "");
    }

    private const string Adding = "Private Sub Added()\r\n    On Error Resume Next\r\n    UserForms.Add \"View\"\r\n    Debug.Print Err.Number\r\nEnd Sub";

    private static string[] Code(FormDesignerKind kind) =>
    [
        $"Private Sub {(kind == FormDesignerKind.MSForms ? "UserForm" : "Form")}_Initialize()",
        "    If Failing Then", "        Me.Caption = \"failed\"", "        Err.Raise 1000", "    End If", "End Sub",
    ];

    [TestMethod]
    [DataRow(FormDesignerKind.MSForms, false)]
    [DataRow(FormDesignerKind.MSForms, true)]
    [DataRow(FormDesignerKind.VisualBasic6, false)]
    [DataRow(FormDesignerKind.VisualBasic6, true)]
    [DataRow(FormDesignerKind.RDForms, false)]
    [DataRow(FormDesignerKind.RDForms, true)]
    public async Task AFormTheProgramLetGoOf_IsReleased(FormDesignerKind kind, bool external)
    {
        var seen = new Seen();
        await RunAsync(kind, external, seen, Ways(kind), Code(kind), result =>
        {
            var added = kind == FormDesignerKind.MSForms ? 1 : 0;
            Assert.AreEqual($"1000 True | 1000 | {(added > 0 ? "1000 | " : "")}done 0", string.Join(" | ", result.Output.Select(line => line.Trim())), result.ErrorMessage);
            Assert.HasCount(6 + added, seen.Made, "premise: the forms that were made");
            Assert.AreEqual("", seen.Kept(), "the forms the server was not told to release");
        });
    }

    // the same UserForm in Microsoft Forms itself, whose window no user closes here.
    [TestMethod]
    [TestCategory("MSForms")]
    [TestCategory(TestCategories.Slow)]
    [SupportedOSPlatform("windows")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AUserFormOfMicrosoftForms_IsReleased_OnceTheProgramLetGoOfIt(bool external)
    {
        FormHostingTests.RequireMicrosoftForms();
        using var apartment = new ComApartment();
        var seen = new Seen();
        await RunAsync(FormDesignerKind.MSForms, external, seen, Ways(FormDesignerKind.MSForms, closes: false), Code(FormDesignerKind.MSForms), result =>
        {
            Assert.AreEqual("1000 True | 1000 | 1000 | done 0", string.Join(" | ", result.Output.Select(line => line.Trim())), result.ErrorMessage);
            Assert.HasCount(6, seen.Made, "premise: the forms that were made");
            Assert.AreEqual("", seen.Kept(), "the forms the server was not told to release");
        }, new ComAutomationServer(apartment), new WindowsFormHost(apartment));
    }

    [TestMethod]
    public void AControlThatIsRemoved_IsNoLongerInItsFormsTables()
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = (RDFormsObject)host.Create(RDForm());
        try
        {
            var controls = host.Server.Invoke(form, "Controls", AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture)!;
            var added = (RDFormsObject)host.Server.Invoke(controls, "Add", AutomationInvocation.Method, ["RDForms.TextBox", "Added"], [false, false], CultureInfo.InvariantCulture)!;
            Assert.AreSame(added, form.Form.HandleOf(added.Component), "premise: the form keeps one handle for a control it has");

            _ = host.Server.Invoke(controls, "Remove", AutomationInvocation.Method, ["Added"], [false], CultureInfo.InvariantCulture);

            // the focus that leaves a removed control still asks for its handle: the one it gets is not kept either.
            var asked = form.Form.HandleOf(added.Component);
            Assert.AreNotSame(added, asked, "the handle the program has is out of the table");
            Assert.AreNotSame(asked, form.Form.HandleOf(added.Component), "a removed control's handle is not kept");
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // the form's object outlives it in a program's cycle of references, and its window is not to.
    [TestMethod]
    public void ADestroyedForm_KeepsNoWindow()
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = (RDFormsObject)host.Create(RDForm());

        host.Destroy(form);

        _ = Assert.ThrowsExactly<AutomationException>(() => _ = form.Form.Window);
    }

    private static FormDefinition RDForm()
        => new("View", ReadOnlyMemory<byte>.Empty) { Kind = FormDesignerKind.RDForms, DesignerText = ControlsItemsInRDFormsTests.RDFormsDesigner };

    // a cycle of references keeps the objects in it, as in MS-VBA: a form that is in one is there once unloaded, and its caption loads it again.
    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6)]
    [DataRow(FormDesignerKind.RDForms)]
    public async Task AnUnloadedFormInACycleOfReferences_AnswersAsEver(FormDesignerKind kind)
    {
        var program = string.Join("\r\n", "Attribute VB_Name = \"Program\"", "Option Explicit",
            "Public Sub Main()", "    Dim f As View", "    Set f = New View", "    Set f.Kept = f", "    f.Show 0", "    DoEvents", "    Unload f",
            "    Debug.Print f.Caption & \" \" & Forms.Count", "    Unload f", "    Debug.Print Forms.Count", "End Sub", "");
        await RunAsync(kind, external: false, new Seen(), program, ["Public Kept As Object"],
            result => Assert.AreEqual("View 1 | 0", string.Join(" | ", result.Output.Select(line => line.Trim())), result.ErrorMessage));
    }

    private static async Task RunAsync(FormDesignerKind kind, bool external, Seen seen, string program, string[] code, Action<ExecuteResult> assert,
        IAutomationServer? servers = null, IFormHost? microsoftForms = null)
    {
        RDFormsUI.Start(RDFormsPlatform.Headless, string.Empty);
        var user = new RDFormsProgram();
        var acting = RDFormsUI.Run(user, () => Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            if (window.Title == Closed)
            {
                Dispatcher.UIThread.Post(() => ((RDFormsFormWindow)window).UnloadRequestHandler!(0), DispatcherPriority.Background);
            }
        }));
        var userForms = new UserForms();
        var (automation, forms) = RDFormsHosting.Compose(servers ?? userForms, microsoftForms ?? userForms, ProgramCoercion.Of, new FormsOptions { Headless = true });
        forms = Watched.Of(forms, seen);
        // a form goes when the server that answers for it is told to release it.
        automation = ControlsItemsInRDFormsTests.Releases.Of(automation, seen.Released);
        using var host = external ? ExternalHosts.InThisProcess(automation, forms) : null;
        var remote = host is null ? null : new RemoteAutomationServer(host);
        var outside = remote is null
            ? new ExternalWorld(automation, UnavailableNativeLibraryHost.Instance) { Forms = forms }
            : new ExternalWorld(remote, UnavailableNativeLibraryHost.Instance) { Forms = remote, Host = host };
        var (form, libraries, language) = kind == FormDesignerKind.MSForms
            ? (UserForm(code), new ModuleWorkspace.WorkspaceLibraries(["MSForms"], ShippedLibrariesTests.Platform), null)
            : ControlsItemsInRDFormsTests.Of(kind, code);
        try
        {
            await ModuleWorkspace.InspectAsync([], program, (_, result, _) =>
            {
                RDFormsUI.Run(user, RDFormsUI.Pump);
                assert(result);
                return Task.CompletedTask;
            }, libraries: libraries with { Outside = outside }, language: language, forms: [form]);
        }
        finally
        {
            RDFormsUI.Run(user, acting.Dispose);
        }
    }

    // a UserForm with no controls.
    private static (string, string, FormDescriptor) UserForm(string[] code) =>
    (
        "View",
        string.Join("\r\n", ["VERSION 5.00", "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} View ", "   Caption         =   \"View\"", "End",
            "Attribute VB_Name = \"View\"", "Attribute VB_PredeclaredId = True", "Option Explicit", .. code, ""]),
        new FormDescriptor("View", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
            new Dictionary<string, string> { ["Caption"] = "View" }, [])
    );

    // the forms the form host made, and what the server was told to release.
    public sealed class Seen
    {
        public ConcurrentQueue<object> Made { get; } = new();

        public ConcurrentQueue<object> Released { get; } = new();

        // by the order they were made in.
        public string Kept() => string.Join(", ", Made.Index().Where(of => !Released.Contains(of.Item)).Select(of => of.Index));
    }

    // a form host that says which forms it makes.
    public class Watched : DispatchProxy
    {
        private IFormHost _forms = null!;
        private Seen _seen = null!;

        internal static IFormHost Of(IFormHost forms, Seen seen)
        {
            var proxy = Create<IFormHost, Watched>();
            ((Watched)(object)proxy)._forms = forms;
            ((Watched)(object)proxy)._seen = seen;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            var result = method!.Invoke(_forms, BindingFlags.DoNotWrapExceptions, null, arguments, null);
            if (method.Name == nameof(IFormHost.Create))
            {
                _seen.Made.Enqueue(result!);
            }

            return result;
        }
    }

    // a stand-in for Microsoft Forms, its form host and its server: all it knows of a form is on the form itself.
    private sealed class UserForms : IFormHost, IAutomationServer
    {
        private sealed class Form
        {
            public Form() => Controls = new Collection(this);

            public string Caption { get; set; } = "";

            public bool IsShown { get; set; }

            public IAutomationEventSink? Sink { get; set; }

            public Collection Controls { get; }
        }

        // as the real one does, a form's collection holds the form.
        private sealed class Collection(Form form)
        {
            public Form Form => form;
        }

        public bool IsAvailable => true;

        public object Create(FormDefinition form) => new Form();

        public void Show(object form, bool modal, object? owner = null)
        {
            var shown = (Form)form;
            shown.IsShown = true;
            if (shown.Caption == Closed)
            {
                shown.Sink!.OnEvent(new AutomationEvent(FormWindowEvents.Close, [], isSynchronous: true, _ => { }));
            }
        }

        public void Hide(object form) => ((Form)form).IsShown = false;

        public bool IsShown(object form) => ((Form)form).IsShown;

        public string GetCaption(object form) => ((Form)form).Caption;

        public void SetCaption(object form, string caption) => ((Form)form).Caption = caption;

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

        public object CreateObject(string progId) => throw new AutomationException(unchecked((int)0x800401F3));

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
            => target is Form form && member == "Controls" ? form.Controls : throw new AutomationException(unchecked((int)0x80020006));

        public string? ClassNameOf(object target) => null;

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink) => ((Form)source).Sink = sink;

        public void Unadvise(object source) => ((Form)source).Sink = null;

        public void Release(object handle)
        {
        }
    }
}
