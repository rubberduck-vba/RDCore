using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.External.Interaction;
using RDCore.External.Windows.Automation;
using RDCore.External.Windows.Forms;
using RDCore.Forms.Avalonia.Controls;
using RDCore.Forms.Avalonia.Dialogs;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Abstract.StdLib;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.External;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Button = Avalonia.Controls.Button;
using Window = Avalonia.Controls.Window;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// A handler of a form calls a server, which raises an event inside the call, as Excel raises <c>Change</c> while a cell is written: the event's handler reads the
/// form, and both handlers go on. Another click, a timer's tick and another program's call wait for the form's handler; another program's event doesn't.
/// </summary>
/// <remarks>
/// The server is the test's own, called on the external host's own apartment (<see cref="ComApartment"/>), as a COM server's object is.
/// </remarks>
[TestClass]
[DoNotParallelize]
[TestCategory("External host")]
[TestCategory(TestCategories.Slow)]
[OSCondition(OperatingSystems.Windows)]
[SupportedOSPlatform("windows")]
public sealed class FormReadInAServersEventTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    internal static ILibrarySource Libraries { get; } = new CompositeLibrarySource(new InMemoryLibrarySource(new LibraryDescription
    {
        Name = "Book",
        Classes =
        [
            new ClassDescription
            {
                Name = "Cell",
                ProgId = "Book.Cell",
                IsCreatable = true,
                Members = [new MemberDescription { Name = "Fill", Kind = MemberKind.Method }],
                Events = [new EventDescription { Name = "Changed" }],
            },
        ],
    }), VisualBasicFormLifecycleTests.Shipped);

    // Fill raises Changed, and returns once it is handled. The event is raised on the apartment, as an object in the process does, or on a thread of its own while the
    // apartment waits: a test that hangs can then let the apartment go. A cell's default member is the text "again". The other objects are another server's,
    // when there is one.
    internal sealed class Cells(ComApartment apartment, bool raisesOnAThreadOfItsOwn, IAutomationServer others) : IAutomationServer
    {
        private readonly Dictionary<object, IAutomationEventSink?> _cells = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// Lets a call return whose event is never handled.
        /// </summary>
        public ManualResetEvent Let { get; } = new(false);

        /// <summary>
        /// What happens inside the next call before it raises its event: the thread that made the call waits for it.
        /// </summary>
        public Action? Meanwhile { get; set; }

        /// <summary>
        /// What happens inside a call once its event is handled, before the call returns.
        /// </summary>
        public Action? Handled { get; set; }

        /// <summary>
        /// Whether the thread that calls the server is in its call. Used on that thread.
        /// </summary>
        public bool IsCalled { get; private set; }

        public bool IsAvailable => true;

        public object CreateObject(string progId)
        {
            if (progId != "Book.Cell")
            {
                return others.CreateObject(progId);
            }

            return OnApartment(() =>
            {
                var cell = new object();
                _cells.Add(cell, null);
                return cell;
            })!;
        }

        // where a COM server's objects are called: from the thread that handles an event, and on the apartment for any other, or on the thread it answers.
        private T? OnApartment<T>(Func<T?> call)
            => EventThread.IsHere ? apartment.Counted(call) : apartment.Invoke(() => apartment.Counted(call), EventThread.Asker);

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            if (!_cells.ContainsKey(target))
            {
                return others.Invoke(target, member, invocation, arguments, byReference, culture);
            }

            var outer = IsCalled;
            IsCalled = true;
            try
            {
                return OnApartment(() => member == "[DISPID=0]" ? "again" : Fill(target));
            }
            finally
            {
                IsCalled = outer;
            }
        }

        private object? Fill(object target)
        {
            Meanwhile?.Invoke();
            void Raise()
            {
                if (_cells[target] is { } sink)
                {
                    ComAutomationServer.Raise(apartment, sink, "Changed", [], dispatchId: null);
                }
            }

            if (!raisesOnAThreadOfItsOwn)
            {
                Raise();
                return null;
            }

            var raised = ServedCallTests.OnAServersThread(Raise);
            _ = WaitHandle.WaitAny([((IAsyncResult)raised).AsyncWaitHandle, Let]);
            Handled?.Invoke();
            return null;
        }

        public string? ClassNameOf(object target) => _cells.ContainsKey(target) ? "Book.Cell" : others.ClassNameOf(target);

        public bool IsFormHostObject(object target) => !_cells.ContainsKey(target) && others.IsFormHostObject(target);

        public bool? IsInstanceOf(object target, string library, string className)
            => _cells.ContainsKey(target) ? null : others.IsInstanceOf(target, library, className);

        public bool MoveNext(object enumerator, out object? current) => others.MoveNext(enumerator, out current);

        public void Reset(object enumerator) => others.Reset(enumerator);

        public void Advise(object source, IAutomationEventSink sink)
        {
            if (_cells.ContainsKey(source))
            {
                _cells[source] = sink;
                return;
            }

            others.Advise(source, sink);
        }

        public void Unadvise(object source)
        {
            if (_cells.ContainsKey(source))
            {
                _cells[source] = null;
                return;
            }

            others.Unadvise(source);
        }

        public void Release(object handle)
        {
            if (!_cells.ContainsKey(handle))
            {
                others.Release(handle);
            }
        }
    }

    // how the program ended, and what it printed. One that hangs fails the test at its bound, and is let go: the thread of the forms is the whole test process's.
    private static async Task<(ExecutionOutcome Outcome, string Printed)> RunAsync(
        IAutomationServer servers, IFormHost forms, Cells cells, string[] references, (string Name, string Source, FormDescriptor Designer) form,
        SupportedLanguage? language, params string[] body)
        => await RunAsync(servers, forms, cells, [], references, form, language, body);

    // the same, of a program that has classes too.
    private static async Task<(ExecutionOutcome Outcome, string Printed)> RunAsync(
        IAutomationServer servers, IFormHost forms, Cells cells, (string Name, string Source)[] classes, string[] references,
        (string Name, string Source, FormDescriptor Designer) form, SupportedLanguage? language, params string[] body)
    {
        using var host = ExternalHosts.InThisProcess(servers, forms, RDFormsHosting.DialogsOf(forms));
        var world = ExternalHosts.WorldOf(host);
        world = world with { Interaction = new RemoteUserInteraction((RemoteAutomationServer)world.Automation, NoUserInteraction.Instance) };
        var program = ModuleWorkspace.StandardModule("Program", ["Public Sub Main()", .. body, "End Sub"]);
        ExecuteResult? ran = null;
        var running = ModuleWorkspace.InspectAsync(classes, program, (_, result, _) =>
        {
            ran = result;
            return Task.CompletedTask;
        }, libraries: new ModuleWorkspace.WorkspaceLibraries([.. references, "Book"], Libraries, Outside: world), language: language, forms: [form]);
        try
        {
            if (await Task.WhenAny(running, Task.Delay(Bound)) != running)
            {
                cells.Let.Set();
                host.Dispose();
                _ = await Task.WhenAny(running, Task.Delay(Bound));
                Assert.Fail("the form's thread waits for the server's call, and never read the form for the event's handler");
            }

            await running;
            return (ran!.Outcome, string.Join(" | ", ran.Output.Select(line => line.Trim())));
        }
        finally
        {
            // a program that is gone holds the windows' messages no more.
            forms.Hold(false);
        }
    }

    // Changed is what the row says. Command1's handler says the error of its call, and closes the form. Text1's own handler calls the server again for some texts:
    // another cell ("again"), one whose event has a handler that reads the form ("heard"), another cell after a stop ("stopped"), or another cell before
    // an End ("ended").
    internal static string VisualBasicForm(string changed) => string.Join("\r\n",
        "VERSION 5.00",
        "Begin VB.Form Form1 ",
        "   Caption         =   \"Form1\"",
        "   ClientHeight    =   3195",
        "   Begin VB.Timer Timer1 ",
        "      Interval        =   60000",
        "      Left            =   0",
        "      Top             =   0",
        "   End",
        "   Begin VB.TextBox Text1 ",
        "      TabIndex        =   0",
        "      Text            =   \"as designed\"",
        "   End",
        "   Begin VB.CommandButton Command1 ",
        "      TabIndex        =   1",
        "   End",
        "   Begin VB.CommandButton Command2 ",
        "      TabIndex        =   2",
        "   End",
        "End",
        "Attribute VB_Name = \"Form1\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        "Private WithEvents Source As Book.Cell",
        "Private Other As Book.Cell",
        "Private WithEvents Inner As Book.Cell",
        "Public Sub FromMain()",
        "    Command1_Click",
        "End Sub",
        "Private Sub Command1_Click()",
        "    Set Other = New Book.Cell",
        "    Set Source = New Book.Cell",
        "    On Error Resume Next",
        "    Source.Fill",
        "    If Err.Number <> 0 Then",
        "        Debug.Print \"error \" & Err.Number",
        "        Unload Me",
        "    End If",
        "    Debug.Print \"filled\"",
        "End Sub",
        "Private Sub Command2_Click()",
        "    Debug.Print \"second\"",
        "    Unload Me",
        "End Sub",
        "Private Sub Timer1_Timer()",
        "    Debug.Print \"tick\"",
        "    Unload Me",
        "End Sub",
        "Private Sub Text1_Change()",
        "    Debug.Print \"text \" & Text1.Text",
        "    Select Case Text1.Text",
        "    Case \"again\"",
        "        WriteBack Other",
        "    Case \"heard\"",
        "        Set Inner = New Book.Cell",
        "        WriteBack Inner",
        "    Case \"stopped\"",
        "        Stop",
        "        WriteBack Other",
        "    Case \"ended\"",
        "        WriteBack Other",
        "        End",
        "    End Select",
        "End Sub",
        "Private Sub WriteBack(ByVal Target As Book.Cell)",
        "    On Error Resume Next",
        "    Target.Fill",
        "    If Err.Number <> 0 Then",
        "        Debug.Print \"error \" & Err.Number",
        "        Err.Clear",
        "    End If",
        "    Debug.Print \"filled inside\"",
        "End Sub",
        "Private Sub Inner_Changed()",
        "    Debug.Print \"read \" & Text1.Text",
        "End Sub",
        "Private Sub Source_Changed()",
        "    " + changed.Replace(": ", "\r\n    "),
        "End Sub",
        string.Empty);

    private static void Click(Window window, string button)
        => window.GetLogicalDescendants().OfType<Button>().Single(shown => RDFormsControl.GetInstance(shown) is { } control && control.Name == button)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    // runs a program that shows the form modal, whose user clicks Command1 once it is shown, and answers Yes to a message box. Meanwhile is what happens
    // while the form's thread waits for the server, before the event is raised; the clock is the one the form's Timer counts on, which moves only when it
    // is moved.
    private static async Task<(ExecutionOutcome Outcome, string Printed)> ClickedAsync(string changed, Action<Cells, Window, ManualClock>? meanwhile = null)
    {
        using var apartment = new ComApartment();
        var cells = new Cells(apartment, raisesOnAThreadOfItsOwn: true, UnavailableAutomationServer.Instance);
        var (servers, forms) = RDFormsHosting.Compose(cells, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = true });
        var source = VisualBasicForm(changed);
        var clock = new ManualClock();
        RDFormsUI.Start(RDFormsPlatform.Headless, string.Empty);
        var user = new RDCore.Forms.Avalonia.Rendering.RDFormsProgram();
        var clicking = RDFormsUI.Run(user, () => Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            if (window is RDFormsMessageBox dialog)
            {
                Dispatcher.UIThread.Post(() => dialog.Choose(VBMsgBoxResult.VBYes));
                return;
            }

            RDFormsControl.SetTimeProvider(window, clock);
            cells.Meanwhile = () => meanwhile?.Invoke(cells, window, clock);
            Dispatcher.UIThread.Post(() => Click(window, "Command1"), DispatcherPriority.Background);
        }));
        try
        {
            var ended = await RunAsync(servers, forms, cells, ["VB", "VBRUN"], ("Form1", source, FormDesigner.Read(source)!), SupportedLanguages.VB6,
                "Form1.Show vbModal", "Debug.Print \"back\"");

            // nothing waits for either thread once the program is over.
            await Task.Run(() => RDFormsUI.Run(user, () => true)).WaitAsync(Bound);
            await Task.Run(() => apartment.Invoke(() => true)).WaitAsync(Bound);
            return ended;
        }
        finally
        {
            // capped too: a failure that leaves the forms' thread waiting is not to hang the run.
            await Task.Run(() => RDFormsUI.Run(user, clicking.Dispose)).WaitAsync(Bound);
        }
    }

    // the click is raised inside the program's own call, as one on a modal form is.
    [TestMethod]
    [DataRow("Debug.Print Text1.Text", "as designed | filled", DisplayName = "the event's handler reads a control")]
    [DataRow("Text1.Text = \"new\": Debug.Print \"changed\"", "text new | changed | filled", DisplayName = "the event's handler sets a control, whose own handler runs")]
    [DataRow("On Error Resume Next: Text1.SelStart = -1: Debug.Print \"error \" & Err.Number: Err.Clear", "error 380 | filled",
        DisplayName = "the event's handler sets a value the control refuses")]
    [DataRow("Debug.Print \"changed\"", "changed | filled", DisplayName = "the event's handler leaves the form alone")]
    public async Task AVisualBasicFormsClick_ThatCallsAServer_GoesOnOnceTheEventOfTheCallIsHandled(string changed, string printed)
        => Assert.AreEqual((ExecutionOutcome.Completed, printed), await ValueSetAsync(changed));

    // Text1's handler calls the server while the server waits for Changed's: each handler goes on once the one it caused is over, in the order the code says.
    [TestMethod]
    [DataRow("Form1.Command1.Value = True", "again", "text again | filled inside | changed | filled", DisplayName = "in a form's click")]
    [DataRow("Form1.FromMain", "again", "text again | filled inside | changed | filled", DisplayName = "in a call of the program's own thread")]
    [DataRow("Form1.Command1.Value = True", "heard", "text heard | read heard | filled inside | changed | filled",
        DisplayName = "the second call raises an event too, whose handler reads the form")]
    public async Task AControlTheEventsHandlerSets_WhoseOwnHandlerCallsTheServer_IsHandledInside(string main, string text, string printed)
        => Assert.AreEqual((ExecutionOutcome.Completed, printed), await ValueSetAsync($"Text1.Text = \"{text}\": Debug.Print \"changed\"", main));

    // the forms' thread calls the server twice for one assignment: for the value of the object, its default member's, then for Text1's handler.
    [TestMethod]
    [DataRow("Form1.Command1.Value = True", DisplayName = "in a form's click")]
    [DataRow("Form1.FromMain", DisplayName = "in a call of the program's own thread")]
    public async Task AControlTheEventsHandlerGivesTheServersObject_WhoseOwnHandlerCallsTheServer_IsHandledInside(string main)
        => Assert.AreEqual((ExecutionOutcome.Completed, "text again | filled inside | changed | filled"),
            await ValueSetAsync("Dim box As Object: Set box = Text1: box.Text = Source: Debug.Print \"changed\"", main));

    // the second call's failure is the control's handler's, and no other's.
    [TestMethod]
    public async Task ACallOfTheControlsHandlerThatFails_GivesThatHandlerItsError()
    {
        var calls = 0;
        var ended = await ValueSetAsync("Text1.Text = \"again\": Debug.Print \"changed\"", meanwhile: () =>
        {
            if (++calls == 2)
            {
                throw new AutomationException(unchecked((int)0x800A03EC), "The sheet is protected.");
            }
        });

        Assert.AreEqual((ExecutionOutcome.Completed, "text again | error 1004 | filled inside | changed | filled"), ended);
    }

    // the program itself clicks Command1, on a form it does not show. Meanwhile is what happens inside each call of the server, before its event.
    private static async Task<(ExecutionOutcome Outcome, string Printed)> ValueSetAsync(
        string changed, string main = "Form1.Command1.Value = True", Action? meanwhile = null)
    {
        using var apartment = new ComApartment();
        var cells = new Cells(apartment, raisesOnAThreadOfItsOwn: true, UnavailableAutomationServer.Instance) { Meanwhile = meanwhile };
        var (servers, forms) = RDFormsHosting.Compose(cells, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = true });
        var source = VisualBasicForm(changed);
        return await RunAsync(servers, forms, cells, ["VB", "VBRUN"], ("Form1", source, FormDesigner.Read(source)!), SupportedLanguages.VB6,
            "Load Form1", main, "Unload Form1");
    }

    // the click is queued as the calls for the form's thread are, before the read of the event's handler: making whatever is queued would raise it first.
    [TestMethod]
    public async Task ASecondClick_WhileTheFormWaitsForTheServer_IsRaisedOnceTheFirstIsOver()
        => Assert.AreEqual((ExecutionOutcome.Completed, "as designed | filled | second | back"), await ClickedAsync("Debug.Print Text1.Text",
            (_, window, _) => RDFormsUI.Dispatcher.Post(() => Click(window, "Command2"), DispatcherPriority.Send)));

    // the click is queued while the form waits for the call of the control's own handler, inside the event's.
    [TestMethod]
    public async Task ASecondClick_WhileTheControlsHandlerWaitsForTheServer_IsRaisedOnceTheFirstIsOver()
    {
        var calls = 0;
        var ended = await ClickedAsync("Text1.Text = \"again\"", (_, window, _) =>
        {
            if (++calls == 2)
            {
                RDFormsUI.Dispatcher.Post(() => Click(window, "Command2"), DispatcherPriority.Send);
            }
        });

        Assert.AreEqual((ExecutionOutcome.Completed, "text again | filled inside | filled | second | back"), ended);
    }

    [TestMethod]
    public async Task ATimersTick_WhileTheFormWaitsForTheServer_IsRaisedOnceTheClickIsOver()
        => Assert.AreEqual((ExecutionOutcome.Completed, "as designed | filled | tick | back"), await ClickedAsync("Debug.Print Text1.Text",
            (_, _, clock) => clock.Advance(TimeSpan.FromMinutes(1))));

    // the forms of every program are on one thread: another's call waits for the click to be over.
    [TestMethod]
    public async Task AnotherProgramsCall_WhileTheFormWaitsForTheServer_IsMadeOnceTheClickIsOver()
    {
        bool? madeInTheCall = null;
        Thread? other = null;
        var ended = await ClickedAsync("Debug.Print Text1.Text", (cells, window, clock) =>
        {
            var asking = new Thread(() => RDFormsUI.Run(new RDCore.Forms.Avalonia.Rendering.RDFormsProgram(), () => madeInTheCall = cells.IsCalled)) { IsBackground = true };
            other = asking;
            asking.Start();

            // its call is asked for once it waits.
            _ = SpinWait.SpinUntil(() => !asking.IsAlive || (asking.ThreadState & ThreadState.WaitSleepJoin) != 0, Bound);
            RDFormsUI.Dispatcher.Post(() => Click(window, "Command2"), DispatcherPriority.Send);
        });

        Assert.AreEqual((ExecutionOutcome.Completed, "as designed | filled | second | back"), ended);
        Assert.IsTrue(other!.Join(Bound), "the other program's call was never made");
        Assert.IsFalse(madeInTheCall, "the other program's call was made in the middle of the click");
    }

    // the apartment can't tell whose event comes during its call: another program's is taken for one of the call, so that what its handler asks of its forms is made in
    // the middle of the click, as the event's own is, and in the windows' own context, where what RDForms awaits goes on.
    [TestMethod]
    public async Task AnotherProgramsEvent_WhileTheFormWaitsForTheServer_HasItsFormCallsMadeInTheClick()
    {
        var goesOn = false;
        bool? madeInTheCall = null;
        SynchronizationContext? context = null;
        var ended = await ClickedAsync("Debug.Print Text1.Text: Unload Me", (cells, _, _) =>
        {
            var raise = ServedCallTests.Listened(callsOfAHandler: 1, () => RDFormsUI.Run(new RDCore.Forms.Avalonia.Rendering.RDFormsProgram(), () =>
            {
                madeInTheCall = cells.IsCalled;
                context = SynchronizationContext.Current;
            }));
            var raising = new Thread(() => raise()) { IsBackground = true };
            raising.Start();
            goesOn = raising.Join(Bound);
        });

        Assert.AreEqual((ExecutionOutcome.Completed, "as designed | filled | back"), ended);
        Assert.IsTrue(goesOn, "the other program's handler waits for the click");
        Assert.IsTrue(madeInTheCall);
        Assert.IsInstanceOfType<AvaloniaSynchronizationContext>(context);
    }

    // what the forms' thread asks of the apartment is handed to a thread the apartment waits for, until that thread is answered. A call of another thread that is made
    // meanwhile, in the loop of a message box, is inside that answer.
    [TestMethod]
    public void OnlyAThreadTheApartmentWaitsFor_IsHandedCalls_UntilItIsAnswered()
    {
        RDFormsUI.Start(RDFormsPlatform.Headless, string.Empty);
        var program = new RDCore.Forms.Avalonia.Rendering.RDFormsProgram();
        EventThread? notWaitedFor = null, waitedFor = null, inside = null;

        EventThread.Handle(false, () => notWaitedFor = RDFormsUI.Run(program, () => EventThread.Asker));
        EventThread.Handle(true, () => RDFormsUI.Run(program, () =>
        {
            waitedFor = EventThread.Asker;
            var isMade = false;
            var asking = new Thread(() => RDFormsUI.Run(program, () =>
            {
                inside = EventThread.Asker;
                isMade = true;
            })) { IsBackground = true };
            asking.Start();
            _ = SpinWait.SpinUntil(() =>
            {
                RDFormsUI.Pump();
                return isMade;
            }, Bound);
        }));
        var after = RDFormsUI.Run(program, () => EventThread.Asker);

        Assert.IsNull(notWaitedFor);
        Assert.IsNotNull(waitedFor);
        Assert.AreSame(waitedFor, inside);
        Assert.IsNull(after);
    }

    // the server's failure is the click's to handle, and the form's thread goes on.
    [TestMethod]
    public async Task ACallThatFails_GivesTheClickItsError()
        => Assert.AreEqual((ExecutionOutcome.Completed, "error 1004 | filled | back"), await ClickedAsync("Debug.Print \"changed\"",
            (_, _, _) => throw new AutomationException(unchecked((int)0x800A03EC), "The sheet is protected.")));

    // the event's handler shows a message box, which the form's thread shows, and lets its user answer, while it waits.
    [TestMethod]
    public async Task AMsgBoxInTheEventsHandler_IsAnswered_AndTheClickGoesOn()
        => Assert.AreEqual((ExecutionOutcome.Completed, "6 | filled | back"), await ClickedAsync("Debug.Print MsgBox(\"Sure?\", vbYesNo): Unload Me"));

    // the event's handler closes the form whose click still runs: the click goes on to its end, and Show returns.
    [TestMethod]
    public async Task AnUnloadInTheEventsHandler_LetsTheClickGoOn()
        => Assert.AreEqual((ExecutionOutcome.Completed, "unloaded | filled | back"), await ClickedAsync("Unload Me: Debug.Print \"unloaded\""));

    // an End hides the modal form from the event's handler, which its thread has to do while it waits; neither handler nor Main goes on.
    [TestMethod]
    public async Task AnEndInTheEventsHandler_EndsTheProgram()
        => Assert.AreEqual((ExecutionOutcome.Halted, "changed"), await ClickedAsync("Debug.Print \"changed\": End"));

    // the End comes once the control's handler has called the server: none of the three handlers that wait for one another goes on, nor does Main.
    [TestMethod]
    public async Task AnEndInTheControlsHandler_AfterItsCallOfTheServer_EndsTheProgram()
        => Assert.AreEqual((ExecutionOutcome.Halted, "text ended | filled inside"), await ClickedAsync("Text1.Text = \"ended\": Debug.Print \"changed\""));

    // a UserForm lives on the apartment itself, where a server in the process raises its events too.
    [TestMethod]
    [TestCategory("MSForms")]
    public async Task AUserFormsChange_ThatCallsAServer_GoesOnOnceTheEventsHandlerReadTheForm()
    {
        FormHostingTests.RequireMicrosoftForms();
        using var apartment = new ComApartment();
        var cells = new Cells(apartment, raisesOnAThreadOfItsOwn: false, new ComAutomationServer(apartment));
        var form = FormHostingTests.ExampleView(
            "Private WithEvents Source As Book.Cell",
            "Private Sub AmountBox_Change()", "    Set Source = New Book.Cell", "    Source.Fill", "    Debug.Print \"filled\"", "End Sub",
            "Private Sub Source_Changed()", "    Debug.Print AmountBox.Text", "End Sub");

        var ended = await RunAsync(cells, new WindowsFormHost(apartment), cells, ["MSForms"], form, language: null,
            "ExampleView.AmountBox.Text = \"42\"", "Unload ExampleView");

        Assert.AreEqual((ExecutionOutcome.Completed, "42 | filled"), ended);
    }

    // the event comes on a thread of its own, as Excel's does, while the apartment waits for it inside the call: the UserForm is made and used there.
    [TestMethod]
    [TestCategory("MSForms")]
    [DataRow("",
        "Dim shown As ExampleView: Set shown = New ExampleView: shown.Caption = \"changed\": shown.Show vbModeless: "
        + "Debug.Print shown.Caption & \" \" & shown.Visible: Unload shown",
        "Activate | changed True | QueryClose | Terminate | handled | filled", DisplayName = "a new form, shown modeless")]
    [DataRow("", "ExampleView.Caption = \"modal\": ExampleView.Show vbModal: Debug.Print \"returned\": Unload ExampleView",
        "Activate | returned | QueryClose | Terminate | handled | filled", DisplayName = "a modal form, which hides itself")]
    [DataRow("ExampleView.Show vbModeless",
        "ExampleView.Caption = \"changed\": ExampleView.Left = 30: Debug.Print ExampleView.Caption & \" \" & ExampleView.Left: "
        + "ExampleView.Hide: Debug.Print ExampleView.Visible: Unload ExampleView",
        "Activate | changed 30 | False | QueryClose | Terminate | handled | filled", DisplayName = "a form that Main showed")]
    [DataRow("ExampleView.Show vbModeless", "DoEvents: Unload ExampleView", "Activate | QueryClose | Terminate | handled | filled",
        DisplayName = "DoEvents, with a form shown")]
    [DataRow("", "ExampleView.Width = 300: Debug.Print \"set\": Unload ExampleView", "Resize 300 | set | QueryClose | Terminate | handled | filled",
        DisplayName = "a size, whose Resize runs inside")]
    public async Task AUserFormInTheEventsHandler_IsUsed_AndTheCallGoesOn(string before, string changed, string printed)
        => Assert.AreEqual((ExecutionOutcome.Completed, printed), await UserFormAsync(before, changed + ": Debug.Print \"handled\""));

    // the user closes the modal form that the handler shows, and the form writes a cell as it closes: the handler of that second event reads the form, though
    // the apartment is in a call again, inside the form's loop.
    [TestMethod]
    [TestCategory("MSForms")]
    public async Task AModalUserFormInTheEventsHandler_ThatCallsTheServerAsItIsClosed_IsReadByThatCallsHandler()
    {
        var caption = $"ExampleView {Guid.NewGuid():N}";
        var isClosed = false;

        var ended = await UserFormAsync(string.Empty,
            $"ExampleView.Caption = \"{caption}\": ExampleView.Show vbModal: Debug.Print \"returned\": Debug.Print \"handled\"",
            (apartment, cells) => new Thread(() =>
            {
                // the window is shown inside the program's calls, and the apartment is free there only once the form's loop has begun.
                var window = IntPtr.Zero;
                _ = SpinWait.SpinUntil(() => IsWindowVisible(window = FindWindow("RDCore.UserForm", caption)) && !apartment.IsBlocked, Bound);
                isClosed = PostMessage(window, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
            }) { IsBackground = true }.Start(),
            "Set Answer = New Book.Cell", "Answer.Fill", "Debug.Print \"written\"");

        Assert.AreEqual((ExecutionOutcome.Completed, $"Activate | QueryClose | read {caption} | written | Terminate | returned | handled | filled"), ended);
        Assert.IsTrue(isClosed);
    }

    // an End hides the form that Main showed; neither the handler nor Main goes on.
    [TestMethod]
    [TestCategory("MSForms")]
    public async Task AnEndInTheEventsHandler_HidesTheUserForm()
    {
        var caption = $"ExampleView {Guid.NewGuid():N}";
        (bool IsThere, bool IsShown)? form = null;

        // looked at before the call returns: the end of the program destroys the window.
        var ended = await UserFormAsync($"ExampleView.Caption = \"{caption}\": ExampleView.Show vbModeless", "Debug.Print \"changed\": End",
            (_, cells) => cells.Handled = () =>
            {
                var window = FindWindow("RDCore.UserForm", caption);
                form = (window != IntPtr.Zero, IsWindowVisible(window));
            });

        Assert.AreEqual((ExecutionOutcome.Halted, "Activate | changed"), ended);
        Assert.AreEqual((true, false), form);
    }

    // Main does what is given, then calls the server, whose event's handler is the row's. The form does what closing says in its QueryClose; an event of its
    // own cell, Answer, has a handler that reads the form.
    private static async Task<(ExecutionOutcome Outcome, string Printed)> UserFormAsync(
        string before, string changed, Action<ComApartment, Cells>? arrange = null, params string[] closing)
    {
        FormHostingTests.RequireMicrosoftForms();
        using var apartment = new ComApartment();
        var cells = new Cells(apartment, raisesOnAThreadOfItsOwn: true, new ComAutomationServer(apartment));
        var sheet = ModuleWorkspace.ClassModule("Sheet",
            "Private WithEvents Source As Book.Cell",
            "Public Sub Enter()", "    Set Source = New Book.Cell", "    Source.Fill", "End Sub",
            "Private Sub Source_Changed()", "    " + changed.Replace(": ", "\r\n    "), "End Sub");
        var form = FormHostingTests.ExampleView(
            "Private WithEvents Answer As Book.Cell",
            "Private Sub Answer_Changed()", "    Debug.Print \"read \" & Me.Caption", "End Sub",
            "Private Sub UserForm_Activate()", "    Debug.Print \"Activate\"", "    If Me.Caption = \"modal\" Then Me.Hide", "End Sub",
            "Private Sub UserForm_QueryClose(Cancel As Integer, CloseMode As Integer)", "    Debug.Print \"QueryClose\"",
            string.Join("\r\n", closing), "End Sub",
            "Private Sub UserForm_Resize()", "    Debug.Print \"Resize \" & Me.Width", "End Sub",
            "Private Sub UserForm_Terminate()", "    Debug.Print \"Terminate\"", "End Sub");
        arrange?.Invoke(apartment, cells);

        return await RunAsync(cells, new WindowsFormHost(apartment), cells, [("Sheet", sheet)], ["MSForms"], form, language: null,
            before.Replace(": ", "\r\n"), "Dim entered As Sheet", "Set entered = New Sheet", "entered.Enter", "Debug.Print \"filled\"");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
