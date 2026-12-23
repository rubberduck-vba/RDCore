using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.External.Native;
using RDCore.Forms.Avalonia.Controls;
using RDCore.Forms.Avalonia.Dialogs;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Abstract.StdLib;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.External;
using RDCore.Tests.Runtime.Libraries;
using System.Collections.Concurrent;
using System.Globalization;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// A program whose RDForms forms are in its own process: its handlers run on the windows' thread, which answers calls while it waits for an outside server or for
/// the session's turn. The windows are headless, and the server is a stand-in across the external host's pipe, which makes one call at a time, as a COM apartment
/// does: a call that is not made for the event it waits for would wait for that event.
/// </summary>
/// <remarks>
/// One program at a time: the programs of a process share its windows' thread, and one's DoEvents would click the other's buttons.
/// </remarks>
[TestClass]
[DoNotParallelize]
[TestCategory("External host")]
public sealed class InProcessFormTests
{
    // a cap on a hang, not a budget: a program that deadlocks never ends.
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(1);

    // the program that hung, if one did: it keeps the windows' thread, and no program after it can be told from it.
    private static string? _hung;

    private static readonly LibraryDescription Outside = new()
    {
        Name = "Outside",
        Classes =
        [
            new ClassDescription
            {
                Name = "Server",
                ProgId = "Outside.Server",
                IsCreatable = true,
                Members =
                [
                    Method("Ask", "Message"),
                    Method("Say", "Message"),
                ],
                Events = [new EventDescription { Name = "Told", Parameters = [new ParameterDescription { Name = "Message", Type = "String", IsByVal = true }] }],
            },
        ],
    };

    private static MemberDescription Method(string name, string parameter) => new()
    {
        Name = name,
        Kind = MemberKind.Method,
        Parameters = [new ParameterDescription { Name = parameter, Type = "String", IsByVal = true }],
    };

    private static ILibrarySource Libraries() => new CompositeLibrarySource(new InMemoryLibrarySource(Outside), VisualBasicFormLifecycleTests.Shipped);

    // a server that raises Told while a call of Ask is made, and makes one call at a time: the calls of the handlers of an event are made on the thread that
    // raised it.
    private sealed class StandInServer : IAutomationServer
    {
        private readonly object _apartment = new();
        private readonly ConcurrentDictionary<object, IAutomationEventSink> _sinks = new(ReferenceEqualityComparer.Instance);

        public bool IsAvailable => true;

        public object CreateObject(string progId) => new();

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            lock (_apartment)
            {
                if (member == "Ask" && _sinks.TryGetValue(target, out var sink))
                {
                    sink.OnEvent(new AutomationEvent("Told", [arguments[0]], isSynchronous: true, _ => { }));
                }

                return null;
            }
        }

        public string? ClassNameOf(object target) => "Outside.Server";

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink) => _sinks[source] = sink;

        public void Unadvise(object source) => _ = _sinks.TryRemove(source, out _);

        public void Release(object handle)
        {
        }
    }

    // the form host of a program, with a user who clicks the buttons of a form once it is shown, in order, each once the last one's handler is over.
    private sealed class Used(IFormHost forms, Action<RDFormsObject> use) : IFormHost
    {
        private readonly ConcurrentQueue<RDFormsObject> _created = new();
        private bool _used;

        // the forms whose windows are there still: what a program that does not end waits for.
        public string Loaded => string.Join(", ", _created.Where(form => !form.Form.IsDestroyed).Select(form => form.Component.Name));

        public bool IsAvailable => forms.IsAvailable;

        public bool HostsVisualBasic6Forms => forms.HostsVisualBasic6Forms;

        public object Create(FormDefinition form)
        {
            var created = forms.Create(form);
            _created.Enqueue(RDFormsAutomationServer.HandleOf(created));
            return created;
        }

        public void Show(object form, bool modal, object? owner = null)
        {
            if (!_used)
            {
                _used = true;
                use(RDFormsAutomationServer.HandleOf(form));
            }

            forms.Show(form, modal, owner);
        }

        public void Hide(object form) => forms.Hide(form);

        public bool IsShown(object form) => forms.IsShown(form);

        public string GetCaption(object form) => forms.GetCaption(form);

        public void SetCaption(object form, string caption) => forms.SetCaption(form, caption);

        public FormBounds GetBounds(object form) => forms.GetBounds(form);

        public void SetBounds(object form, FormBounds bounds) => forms.SetBounds(form, bounds);

        public void Leave(object form) => forms.Leave(form);

        public void Destroy(object form) => forms.Destroy(form);

        public void Hold(bool running) => forms.Hold(running);

        public void DoEvents() => forms.DoEvents();
    }

    private static void Click(RDFormsObject form, string[] buttons, int next = 0) => Dispatcher.UIThread.Post(() =>
    {
        if (next == buttons.Length || form.Form.IsDestroyed)
        {
            return;
        }

        // the next click is the user's once this one's handler is over: a DoEvents or a window inside it takes none.
        form.Form.Window.GetLogicalDescendants().OfType<Button>().Single(button => RDFormsControl.GetInstance(button) is { } instance && instance.Name == buttons[next])
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click(form, buttons, next + 1);
    }, DispatcherPriority.Background);

    private static string Form(string name, params string[] body) => string.Join("\r\n", [
        "VERSION 5.00",
        $"Begin VB.Form {name} ",
        $"   Caption         =   \"{name}\"",
        "   ClientHeight    =   3195",
        "   Begin VB.CommandButton Command1 ", "      Caption         =   \"1\"", "   End",
        "   Begin VB.CommandButton Command2 ", "      Caption         =   \"2\"", "   End",
        "   Begin VB.TextBox Text1 ", "      Text            =   \"Text1\"", "   End",
        "End",
        $"Attribute VB_Name = \"{name}\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        .. body,
        string.Empty]);

    private static string Sub(string name, string body) => $"Private Sub {name}\r\n{body.Replace(": ", "\r\n")}\r\nEnd Sub";

    // the program: Form1 holds the server in a WithEvents variable, and the handlers are what a row says they do. Command2 unloads it. Form2 hides as soon
    // as it is shown.
    private static (string, string, FormDescriptor)[] Forms(string click, string told, string change)
    {
        var first = Form("Form1", "Private WithEvents Server As Outside.Server", "Private Changing As Boolean",
            Sub("Form_Load()", "Set Server = New Outside.Server"),
            Sub("Command1_Click()", $"Debug.Print \"click\": {click}: Debug.Print \"clicked\""),
            Sub("Command2_Click()", "Debug.Print \"close\": Unload Me"),
            Sub("Server_Told(ByVal Message As String)", $"Debug.Print \"told \" & Message: {told}: Debug.Print \"handled \" & Message"),
            Sub("Text1_Change()", change));
        var second = Form("Form2", Sub("Form_Resize()", "Debug.Print \"shown \" & Form1.Text1.Text: Me.Hide"));
        return [("Form1", first, FormDesigner.Read(first)!), ("Form2", second, FormDesigner.Read(second)!)];
    }

    private static string Program(string main) => $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{main.Replace(": ", "\r\n")}\r\nEnd Sub\r\n";

    private static async Task<(ExecuteResult Result, string[] Printed)> RunAsync(
        VBExecutionEngine engine, string main, string click, string told, string change, string[] clicks)
    {
        Assert.IsNull(_hung, "a program of an earlier test hung, and has the windows' thread");

        // the program's forms are in its process, and its server is across a pipe.
        using var host = ExternalHosts.InThisProcess(new StandInServer(), UnavailableFormHost.Instance);
        var servers = new RemoteAutomationServer(host);
        var (automation, hosted) = RDFormsHosting.Compose(servers, servers, new FormsOptions { Headless = true });
        var forms = new Used(hosted, form => Click(form, clicks));
        var world = new ExternalWorld(automation, UnavailableNativeLibraryHost.Instance) { Forms = forms, Interaction = RDFormsHosting.DialogsOf(hosted)! };
        ExecuteResult? ran = null;
        try
        {
            await ModuleWorkspace.InspectAsync([], Program(main), (_, result, _) =>
            {
                ran = result;
                return Task.CompletedTask;
            }, libraries: new ModuleWorkspace.WorkspaceLibraries(["VB", "VBRUN", "Outside"], Libraries(), Outside: world), language: SupportedLanguages.VB6, engine: engine,
                forms: Forms(click, told, change)).WaitAsync(Bound);
        }
        catch (TimeoutException)
        {
            // a windows' thread that dispatches its messages takes this one at once; one that waits for something else takes none.
            var taken = RDFormsUI.IsStarted ? RDFormsUI.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Send).GetTask() : Task.CompletedTask;
            var idle = await Task.WhenAny(taken, Task.Delay(TimeSpan.FromSeconds(5))) == taken;
            _hung = $"{engine}: the program did not end. Main: {main}. The windows' thread {(idle ? "is idle" : "waits")}. Loaded: {forms.Loaded}";
            Assert.Fail(_hung);
        }

        return (ran!, [.. ran!.Output.Select(line => line.Trim())]);
    }

    private static async Task AssertPrintsAsync(string expected, string main, string click, string told, string change, string[] clicks)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var (result, printed) = await RunAsync(engine, main, click, told, change, clicks);

            Assert.AreEqual(expected, string.Join(" | ", printed), $"{engine}: {result.Outcome} {result.ErrorMessage}");
            Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, $"{engine}: {result.ErrorMessage}");
        }
    }

    // a button's handler calls an outside server, which raises an event before it answers: the event's handler needs the windows' thread, which waits for the
    // server.
    [TestMethod]
    [DataRow("Debug.Print Text1.Text", "", "click | told x | Text1 | handled x | clicked | close", DisplayName = "reads a text box")]
    [DataRow("Text1.Text = \"new\": Debug.Print Text1.Text", "Debug.Print \"change\"", "click | told x | change | new | handled x | clicked | close",
        DisplayName = "writes a text box, whose Change runs")]
    [DataRow("If Message = \"x\" Then Text1.Text = \"new\"", "Server.Say \"changed\": Server.Ask \"y\"",
        "click | told x | told y | handled y | handled x | clicked | close", DisplayName = "writes a text box, whose Change calls the server, which raises again")]
    [DataRow("Form2.Show vbModal: Unload Form2", "", "click | told x | shown Text1 | handled x | clicked | close", DisplayName = "shows a modal form")]
    [DataRow("DoEvents: Debug.Print Text1.Text", "", "click | told x | Text1 | handled x | clicked | close", DisplayName = "calls DoEvents")]
    public async Task AHandlerThatCallsAnOutsideServer_WhoseEventUsesTheForm_IsAnswered(string told, string change, string expected)
    {
        await AssertPrintsAsync(expected, "Form1.Show", "Server.Ask \"x\"", told, change, ["Command1", "Command2"]);
        await AssertPrintsAsync($"{expected} | back", "Form1.Show vbModal: Debug.Print \"back\"", "Server.Ask \"x\"", told, change, ["Command1", "Command2"]);
    }

    // the same call from Main: the windows' thread is free, and answers.
    [TestMethod]
    public Task AnOutsideServerCalledFromMain_WhoseEventUsesTheForm_IsAnswered()
        => AssertPrintsAsync("click | told x | change | handled x | clicked | click | told x | handled x | clicked | close",
            "Load Form1: Form1.Command1.Value = True: Form1.Show", "Server.Ask \"x\"", "Text1.Text = \"new\"", "Debug.Print \"change\"", ["Command1", "Command2"]);

    // what a handler does on the windows' thread, in order: nothing else of the program runs in the middle of it, unless it waits for it.
    [TestMethod]
    [DataRow("DoEvents: Debug.Print Text1.Text", "click | Text1 | clicked | close", DisplayName = "DoEvents")]
    [DataRow("Form2.Show vbModal: Unload Form2", "click | shown Text1 | clicked | close", DisplayName = "shows a modal form")]
    [DataRow("Form2.Show: Unload Form2", "click | shown Text1 | clicked | close", DisplayName = "shows a modeless form")]
    [DataRow("Unload Me: Debug.Print \"unloaded\"", "click | unloaded | clicked", DisplayName = "closes its own form")]
    [DataRow("On Error Resume Next: Err.Raise 5: Debug.Print Err.Number", "click | 5 | clicked | close", DisplayName = "handles its error")]
    public Task WhatAHandlerDoes_IsDoneInOrder(string click, string expected)
        => AssertPrintsAsync(expected, "Form1.Show", click, "", "", ["Command1", "Command2"]);

    [TestMethod]
    public async Task AMsgBoxInAHandler_IsAnswered_WhileTheHandlerWaits()
    {
        var prompt = $"Sure? {Guid.NewGuid():N}";
        RDFormsUI.Start(RDFormsPlatform.Headless, string.Empty);
        var program = new RDCore.Forms.Avalonia.Rendering.RDFormsProgram();
        var opened = RDFormsUI.Run(program, () => Window.WindowOpenedEvent.AddClassHandler<RDFormsMessageBox>((dialog, _) =>
        {
            if (dialog.Prompt == prompt)
            {
                Dispatcher.UIThread.Post(() => dialog.Choose(VBMsgBoxResult.VBYes));
            }
        }));

        try
        {
            await AssertPrintsAsync("click | 6 | clicked | close", "Form1.Show", $"Debug.Print MsgBox(\"{prompt}\", vbYesNo)", "", "", ["Command1", "Command2"]);
            await AssertPrintsAsync("click | told x | 6 | handled x | clicked | close", "Form1.Show", "Server.Ask \"x\"", $"Debug.Print MsgBox(\"{prompt}\", vbYesNo)", "",
                ["Command1", "Command2"]);
        }
        finally
        {
            RDFormsUI.Run(program, opened.Dispose);
        }
    }

    // an error no handler traps ends a program that waits for its forms.
    [TestMethod]
    public async Task AHandlersError_EndsTheProgramThatWaitsForItsForms()
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var (result, printed) = await RunAsync(engine, "Form1.Show", "Err.Raise 5", "", "", ["Command1"]);

            Assert.AreEqual((ExecutionOutcome.RuntimeError, 5, "click"), (result.Outcome, result.ErrorNumber, string.Join(" | ", printed)), engine.ToString());
        }
    }

    // a handler that waits makes the calls other threads ask it for, each for the event its own thread handles, and handles none of the windows' messages: a click
    // made meanwhile is handled once the handler is over.
    [TestMethod]
    public async Task AHandlerThatWaits_MakesTheCallsItIsAskedFor_AndHandlesNoMessage()
    {
        Assert.IsNull(_hung, "a program of an earlier test hung, and has the windows' thread");
        RDFormsUI.Start(RDFormsPlatform.Headless, string.Empty);

        var said = new ConcurrentQueue<string>();
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var answered = new ManualResetEventSlim();
        var handler = RDFormsUI.Dispatcher.InvokeAsync(() =>
        {
            var outer = RemoteAutomationServer.HandlingEvent;
            RemoteAutomationServer.HandlingEvent = 7;
            try
            {
                Dispatcher.UIThread.Post(() =>
                {
                    said.Enqueue("message");
                    dispatched.SetResult();
                }, DispatcherPriority.Background);
                ServedThread.Current!.WaitFor(answered.WaitHandle);
                said.Enqueue($"handler of {RemoteAutomationServer.HandlingEvent}");
            }
            finally
            {
                RemoteAutomationServer.HandlingEvent = outer;
            }
        }, DispatcherPriority.Send).GetTask();

        var asked = Task.Run(() =>
        {
            var outer = RemoteAutomationServer.HandlingEvent;
            RemoteAutomationServer.HandlingEvent = 8;
            try
            {
                RDFormsUI.Run(new RDCore.Forms.Avalonia.Rendering.RDFormsProgram(), () => said.Enqueue($"call for {RemoteAutomationServer.HandlingEvent}"));
            }
            finally
            {
                RemoteAutomationServer.HandlingEvent = outer;
                answered.Set();
            }
        });

        await Task.WhenAll(asked, handler, dispatched.Task).WaitAsync(Bound);

        Assert.AreEqual("call for 8 | handler of 7 | message", string.Join(" | ", said));
    }
}
