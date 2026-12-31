using Avalonia.Controls;
using Avalonia.Headless;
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
/// A form that its program let go of is held by nothing, whichever way it went, while the session lives on; and neither is a control that the program removed
/// from a form that is still there. Each kind of form, in the program's process and through an external host: a VB6 form and an RDForms form in RDForms'
/// headless windows; a UserForm in a stand-in for Microsoft Forms, which holds nothing itself, and in Microsoft Forms where the machine has it.
/// </summary>
/// <remarks>
/// What is held is asked of weak references after full collections, with nothing left to run or to draw: neither time nor the size of anything is measured.
/// </remarks>
[TestClass]
[TestCategory(TestCategories.Slow)]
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
    public async Task AFormTheProgramLetGoOf_IsHeldByNothing(FormDesignerKind kind, bool external)
    {
        var seen = new Seen();
        await RunAsync(kind, external, seen, Ways(kind), Code(kind), result =>
        {
            var added = kind == FormDesignerKind.MSForms ? 1 : 0;
            Assert.AreEqual($"1000 True | 1000 | {(added > 0 ? "1000 | " : "")}done 0", string.Join(" | ", result.Output.Select(line => line.Trim())), result.ErrorMessage);
            Assert.HasCount(6 + added, seen.Forms, "premise: the forms that were made");
            Assert.AreEqual("", seen.Held(seen.Forms), "the forms still held");
        });
    }

    // the same UserForm in Microsoft Forms itself, whose window no user closes here.
    [TestMethod]
    [TestCategory("MSForms")]
    [SupportedOSPlatform("windows")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AUserFormOfMicrosoftForms_IsHeldByNothing_OnceTheProgramLetGoOfIt(bool external)
    {
        FormHostingTests.RequireMicrosoftForms();
        using var apartment = new ComApartment();
        var seen = new Seen();
        await RunAsync(FormDesignerKind.MSForms, external, seen, Ways(FormDesignerKind.MSForms, closes: false), Code(FormDesignerKind.MSForms), result =>
        {
            Assert.AreEqual("1000 True | 1000 | 1000 | done 0", string.Join(" | ", result.Output.Select(line => line.Trim())), result.ErrorMessage);
            Assert.HasCount(6, seen.Forms, "premise: the forms that were made");
            Assert.AreEqual("", seen.Held(seen.Forms), "the forms still held");
        }, new ComAutomationServer(apartment), new WindowsFormHost(apartment));
    }

    // a program that ends with its forms loaded: by an End, or by the error of a form's Load, which ends it.
    [TestMethod]
    [DataRow(FormDesignerKind.MSForms, "End")]
    [DataRow(FormDesignerKind.VisualBasic6, "End")]
    [DataRow(FormDesignerKind.RDForms, "End")]
    [DataRow(FormDesignerKind.VisualBasic6, "Load other")]
    [DataRow(FormDesignerKind.RDForms, "Load other")]
    public async Task AFormLoadedWhenItsProgramEnded_IsHeldByNothing(FormDesignerKind kind, string ends)
    {
        var seen = new Seen();
        var program = string.Join("\r\n", "Attribute VB_Name = \"Program\"", "Option Explicit", "Public Failing As Boolean", "Private kept As View",
            "Public Sub Main()", "    Dim other As View", "    Set kept = New View", "    kept.Caption = \"kept\"", "    kept.Show 0", "    DoEvents",
            "    Set other = New View", "    Failing = True", $"    {ends}", "    Debug.Print \"after\"", "End Sub", "");
        string[] code = kind == FormDesignerKind.MSForms ? [] : ["Private Sub Form_Load()", "    If Failing Then Err.Raise 1000", "End Sub"];
        await RunAsync(kind, external: false, seen, program, code, result =>
        {
            Assert.AreEqual(ends == "End" ? ExecutionOutcome.Halted : ExecutionOutcome.RuntimeError, result.Outcome, result.ErrorMessage);
            Assert.IsEmpty(result.Output);
            Assert.IsGreaterThan(ends == "End" ? 0 : 1, seen.Forms.Count, "premise: the forms that were made");
            Assert.AreEqual("", seen.Held(seen.Forms), "the forms still held");
        });
    }

    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6, "VB.TextBox", false)]
    [DataRow(FormDesignerKind.RDForms, "RDForms.TextBox", false)]
    [DataRow(FormDesignerKind.VisualBasic6, "VB.TextBox", true)]
    [DataRow(FormDesignerKind.RDForms, "RDForms.TextBox", true)]
    public async Task AControlRemovedFromAForm_IsHeldByNothing_WhileTheFormIsThere(FormDesignerKind kind, string progId, bool focus)
    {
        var seen = new Seen();
        var program = string.Join("\r\n", "Attribute VB_Name = \"Program\"", "Option Explicit", "Public kept As View",
            "Public Sub Main()", "    Dim added As Object", "    Set kept = New View", "    kept.Show 0", "    DoEvents",
            $"    Set added = kept.Controls.Add(\"{progId}\", \"Extra\")", "    added.Visible = True", $"    added.{(kind == FormDesignerKind.RDForms ? "Value" : "Text")} = \"a\"", kind == FormDesignerKind.RDForms ? "" : "    added.Font.Bold = True",
            focus ? "    added.SetFocus" : "", "    DoEvents", "    Set added = Nothing", "    kept.Controls.Remove \"Extra\"", "    DoEvents", "    kept.Hide", "    Unload kept", "End Sub", "");
        await RunAsync(kind, external: false, seen, program, [], result =>
        {
            Assert.IsTrue(string.IsNullOrEmpty(result.ErrorMessage), result.ErrorMessage);
            Assert.HasCount(1, seen.Controls, "premise: the control that was removed");
            Assert.AreEqual("", seen.HeldAtHide, "the controls still held, the form being there");
        });
    }

    // a cycle of references keeps the objects in it, as in MS-VBA: a form that is in one stays, and its window does not.
    [TestMethod]
    [DataRow(FormDesignerKind.VisualBasic6)]
    [DataRow(FormDesignerKind.RDForms)]
    public Task AnUnloadedFormInACycleOfReferences_KeepsNoWindow(FormDesignerKind kind) => InACycleAsync(kind, "", "0");

    // the same form, with a control of its own in a variable: 462 is what a control of an unloaded form answers.
    [TestMethod]
    [Ignore("needs RDCore.Forms 0.6.0: until then, the form's model holds the window it was shown in")]
    [DataRow(FormDesignerKind.VisualBasic6, "Controls(\"Text1\")")]
    [DataRow(FormDesignerKind.RDForms, "Controls(\"Text1\")")]
    [DataRow(FormDesignerKind.VisualBasic6, "Controls")]
    [DataRow(FormDesignerKind.RDForms, "Controls")]
    public Task AnUnloadedFormInACycleOfReferences_ThatHoldsAControl_KeepsNoWindow(FormDesignerKind kind, string control)
        => InACycleAsync(kind, $"    Set f.Box = f.{control}", "462");

    // the unloaded form answers as ever: its caption loads it again, in a window of its own.
    private static async Task InACycleAsync(FormDesignerKind kind, string holds, string answer)
    {
        var seen = new Seen();
        var program = string.Join("\r\n", "Attribute VB_Name = \"Program\"", "Option Explicit",
            "Public Sub Main()", "    Dim f As View", "    Set f = New View", "    Set f.Kept = f", holds, "    f.Show 0", "    DoEvents", "    Unload f",
            "    On Error Resume Next", "    If Not f.Box Is Nothing Then Debug.Print f.Box.Name", "    Debug.Print Err.Number", "    Err.Clear",
            "    Debug.Print f.Caption & \" \" & Err.Number & \" \" & Forms.Count", "    Unload f", "    Debug.Print Forms.Count", "End Sub", "");
        await RunAsync(kind, external: false, seen, program, ["Public Kept As Object, Box As Object"], result =>
        {
            Assert.AreEqual($"{answer} | View 0 1 | 0", string.Join(" | ", result.Output.Select(line => line.Trim())), result.ErrorMessage);
            Assert.HasCount(2, seen.Windows, "premise: the windows that were made");
            Assert.AreEqual("", seen.Held(seen.Windows), "the windows still held");
        });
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
        var (automation, forms) = RDFormsHosting.Compose(servers ?? userForms, microsoftForms ?? userForms, new FormsOptions { Headless = true });
        forms = Watched.Of(forms, seen);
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
            await ModuleWorkspace.InspectAsync([], program, (provider, result, _) =>
            {
                RDFormsUI.Run(user, RDFormsUI.Pump);
                assert(result);
                // the session is there still: what it holds is what the test asks.
                GC.KeepAlive(provider);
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

    // what the program made, held by weak references only.
    public sealed class Seen
    {
        public ConcurrentQueue<WeakReference> Forms { get; } = new();

        public ConcurrentQueue<WeakReference> Controls { get; } = new();

        public ConcurrentQueue<WeakReference> Windows { get; } = new();

        // the removed controls still held when the program hid the form.
        public string? HeldAtHide { get; set; }

        // the ones that full collections leave, by the order they were made in.
        public string Held(IEnumerable<WeakReference> made)
        {
            for (var collected = 0; collected < 3; collected++)
            {
                // what the windows still have to draw holds it until it is drawn.
                RDFormsUI.Run(new RDFormsProgram(), () =>
                {
                    RDFormsUI.Pump();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    RDFormsUI.Pump();
                });
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            return string.Join(", ", made.Index().Where(of => of.Item.IsAlive).Select(of => of.Index));
        }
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
            if (method!.Name == nameof(IFormHost.Hide))
            {
                _seen.HeldAtHide = _seen.Held(_seen.Controls);
            }

            var result = method.Invoke(_forms, BindingFlags.DoNotWrapExceptions, null, arguments, null);
            if (method.Name == nameof(IFormHost.Create))
            {
                var form = (result as RDFormsObject)?.Form;
                _seen.Forms.Enqueue(new WeakReference(form ?? result));
                if (form is not null)
                {
                    var seen = _seen;
                    seen.Windows.Enqueue(new WeakReference(form.Window));
                    form.Model.ControlRemoved += (_, removed) => seen.Controls.Enqueue(new WeakReference(removed.Control));
                }
            }

            return result;
        }
    }

    // a stand-in for Microsoft Forms, its form host and its server: all it knows of a form is on the form itself, so that nothing here holds one.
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
