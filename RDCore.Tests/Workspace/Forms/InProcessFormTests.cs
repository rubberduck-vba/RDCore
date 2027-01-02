using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.External.Native;
using RDCore.Forms.Avalonia.Controls;
using RDCore.Forms.Avalonia.Dialogs;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Client;
using RDCore.SDK.Client.Connection;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Abstract.StdLib;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server;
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
                    Method("Await", "Message"),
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
    // raised it. A call of Await does what the test says.
    private sealed class StandInServer(Action? awaited = null) : IAutomationServer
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
                else if (member == "Await")
                {
                    awaited?.Invoke();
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

        // the form of that name, once the program has made it.
        public RDFormsObject? Named(string name) => _created.FirstOrDefault(form => form.Component.Name == name);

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

    private const string ShownWithForm1 = "Debug.Print \"shown \" & Form1.Text1.Text";

    // the program: Form1 holds the server in a WithEvents variable, and the handlers are what a row says they do. Command2 unloads it. Form2 hides as soon
    // as it is shown.
    private static (string, string, FormDescriptor)[] Forms(string click, string told, string change, string shown = ShownWithForm1)
    {
        var first = Form("Form1", "Private WithEvents Server As Outside.Server", "Private Changing As Boolean",
            Sub("Form_Load()", "Set Server = New Outside.Server"),
            Sub("Command1_Click()", $"Debug.Print \"click\": {click}: Debug.Print \"clicked\""),
            Sub("Command2_Click()", "Debug.Print \"close\": Unload Me"),
            Sub("Server_Told(ByVal Message As String)", $"Debug.Print \"told \" & Message: {told}: Debug.Print \"handled \" & Message"),
            Sub("Text1_Change()", change));
        var second = Form("Form2", Sub("Form_Resize()", $"{shown}: Me.Hide"));
        return [("Form1", first, FormDesigner.Read(first)!), ("Form2", second, FormDesigner.Read(second)!)];
    }

    private static string Program(string main) => $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{main.Replace(": ", "\r\n")}\r\nEnd Sub\r\n";

    private static Task<(ExecuteResult Result, string[] Printed)> RunAsync(
        VBExecutionEngine engine, string main, string click, string told, string change, string[] clicks, IAutomationServer? inProcess = null)
        => RunAsync(engine, main, Forms(click, told, change), (_, form) => Click(form, clicks), inProcess);

    // use: what the user does once the first form is shown.
    private static async Task<(ExecuteResult Result, string[] Printed)> RunAsync(
        VBExecutionEngine engine, string main, (string, string, FormDescriptor)[] designed, Action<Used, RDFormsObject> use,
        IAutomationServer? inProcess = null, bool formsAcrossThePipe = false, Task? cancelWhen = null,
        Func<EnvironmentSessionProvider, ExecuteResult, Task>? atItsStop = null)
    {
        Assert.IsNull(_hung, "a program of an earlier test hung, and has the windows' thread");

        // the program's forms are in its process, and its server is across a pipe, unless the test gives one that is in the process too; or its forms are across
        // the pipe with its server, as an external host has them.
        Used? forms = null;
        Used UsedForms(IFormHost hosted) => forms = new Used(hosted, form => use(forms!, form));
        ExternalHost host;
        ExternalWorld world;
        if (formsAcrossThePipe)
        {
            var (outside, hosted) = RDFormsHosting.Compose(new StandInServer(), UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = true });
            host = ExternalHosts.InThisProcess(outside, UsedForms(hosted));
            var servers = new RemoteAutomationServer(host);
            world = new ExternalWorld(servers, UnavailableNativeLibraryHost.Instance) { Forms = servers };
        }
        else
        {
            host = ExternalHosts.InThisProcess(new StandInServer(), UnavailableFormHost.Instance);
            var servers = new RemoteAutomationServer(host);
            var (automation, hosted) = RDFormsHosting.Compose(inProcess ?? servers, servers, ProgramCoercion.Of, new FormsOptions { Headless = true });
            world = new ExternalWorld(automation, UnavailableNativeLibraryHost.Instance)
            {
                Forms = UsedForms(hosted),
                Interaction = RDFormsHosting.DialogsOf(hosted)!,
            };
        }

        using var hosting = host;
        ExecuteResult? ran = null;
        try
        {
            await ModuleWorkspace.InspectAsync([], Program(main), (provider, result, _) =>
            {
                ran = result;
                return atItsStop is null ? Task.CompletedTask : atItsStop(provider, result);
            }, cancelWhen: cancelWhen is null ? null : _ => cancelWhen, debug: atItsStop is not null,
                libraries: new ModuleWorkspace.WorkspaceLibraries(["VB", "VBRUN", "Outside"], Libraries(), Outside: world), language: SupportedLanguages.VB6, engine: engine,
                forms: designed).WaitAsync(Bound);
        }
        catch (TimeoutException)
        {
            // a windows' thread that dispatches its messages takes this one at once; one that waits for something else takes none.
            var taken = RDFormsUI.IsStarted ? RDFormsUI.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Send).GetTask() : Task.CompletedTask;
            var idle = await Task.WhenAny(taken, Task.Delay(TimeSpan.FromSeconds(5))) == taken;
            _hung = $"{engine}: the program did not end. Main: {main}. The windows' thread {(idle ? "is idle" : "waits")}. Loaded: {forms?.Loaded}";
            Assert.Fail(_hung);
        }

        return (ran!, [.. ran!.Output.Select(line => line.Trim())]);
    }

    private static async Task AssertPrintsAsync(
        string expected, string main, string click, string told, string change, string[] clicks, IAutomationServer? inProcess = null,
        string shown = ShownWithForm1, bool formsAcrossThePipe = false)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var (result, printed) = await RunAsync(
                engine, main, Forms(click, told, change, shown), (_, form) => Click(form, clicks), inProcess, formsAcrossThePipe);

            Assert.AreEqual(expected, string.Join(" | ", printed), $"{engine}: {result.Outcome} {result.ErrorMessage}");
            Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, $"{engine}: {result.ErrorMessage}");
        }
    }

    // a button's handler calls an outside server, which raises an event before it answers: the event's handler needs the windows' thread, which waits for the
    // server.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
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
    [TestCategory(TestCategories.Slow)]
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

    // a modal form is hidden by the end of the run that waits for it, and nobody has to close it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Form1.Show vbModal: Debug.Print \"back\"", "", "", ExecutionOutcome.Interrupted, DisplayName = "the program's own")]
    [DataRow("Form1.Show", "Me.Hide: Me.Show vbModal", "click", ExecutionOutcome.Halted, DisplayName = "a handler's, once the program's code is over")]
    public async Task AStop_HidesTheModalFormThatIsWaitedFor(string main, string click, string printed, ExecutionOutcome outcome)
    {
        static void OnceShown(RDFormsObject form, Action then) => Dispatcher.UIThread.Post(() =>
        {
            if (form.Form.Window.IsVisible)
            {
                then();
            }
            else
            {
                OnceShown(form, then);
            }
        }, DispatcherPriority.Background);

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.IsNull(_hung, "a program of an earlier test hung, and has the windows' thread");
            using var host = ExternalHosts.InThisProcess(new StandInServer(), UnavailableFormHost.Instance);
            var servers = new RemoteAutomationServer(host);
            var (automation, hosted) = RDFormsHosting.Compose(servers, servers, ProgramCoercion.Of, new FormsOptions { Headless = true });
            var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RDFormsObject? modal = null;
            // the click's handler runs before what is posted after it, unless it waits in its own modal form, which lets it run.
            var forms = new Used(hosted, form => OnceShown(form, () =>
            {
                modal = form;
                Click(form, click.Length > 0 ? ["Command1"] : []);
                OnceShown(form, () => shown.TrySetResult());
            }));
            var world = new ExternalWorld(automation, UnavailableNativeLibraryHost.Instance) { Forms = forms, Interaction = RDFormsHosting.DialogsOf(hosted)! };
            ExecuteResult? ran = null;
            var running = ModuleWorkspace.InspectAsync([], Program(main), (_, result, _) =>
            {
                ran = result;
                return Task.CompletedTask;
            }, cancelWhen: _ => shown.Task, libraries: new ModuleWorkspace.WorkspaceLibraries(["VB", "VBRUN", "Outside"], Libraries(), Outside: world),
                language: SupportedLanguages.VB6, engine: engine, forms: Forms(click, "", ""));
            try
            {
                await running.WaitAsync(Bound);
            }
            catch (TimeoutException)
            {
                // the program is let go of, so that the tests after this one have the windows' thread.
                Dispatcher.UIThread.Post(() => modal?.Form.Hide(), DispatcherPriority.Send);
                await running.WaitAsync(Bound);
                Assert.Fail($"{engine}: the stop did not hide the form.");
            }

            Assert.AreEqual(outcome, ran!.Outcome, $"{engine}: {ran.ErrorMessage}");
            Assert.AreEqual(printed, string.Join(" | ", ran.Output.Select(line => line.Trim())), engine.ToString());
        }
    }

    // an error no handler traps ends the program: one that waits for its forms, also after the handler unloaded the last of them, and one whose own code
    // still runs (measured in VB6).
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Form1.Show", "Err.Raise 5", "click", DisplayName = "with a form loaded")]
    [DataRow("Form1.Show", "Unload Me: DoEvents: Debug.Print Forms.Count: Err.Raise 5", "click | 0", DisplayName = "with no form left")]
    [DataRow("Form1.Show: Do: DoEvents: Loop While Forms.Count > 0: Debug.Print \"after\"", "Unload Me: DoEvents: Debug.Print Forms.Count: Err.Raise 5", "click | 0",
        DisplayName = "with no form left, Main in a loop of DoEvents")]
    public async Task AHandlersError_EndsTheProgram(string main, string click, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var (result, printed) = await RunAsync(engine, main, click, "", "", ["Command1"]);

            Assert.AreEqual((ExecutionOutcome.RuntimeError, 5, expected), (result.Outcome, result.ErrorNumber, string.Join(" | ", printed)), engine.ToString());
        }
    }

    // the window raises its first Resize inside Show: the error of its handler ends the program there, and a modal form is hidden for it. The click only
    // unloads the form of a program that goes on, so that its run is over.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("vbModal")]
    [DataRow("vbModeless")]
    public async Task AnErrorInFormResize_AsTheFormIsShown_EndsTheProgram(string modal)
    {
        var form = Form("Form1", Sub("Form_Resize()", "Debug.Print \"Resize\": Err.Raise 5"), Sub("Command1_Click()", "Unload Me"));
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var (result, printed) = await RunAsync(engine, $"On Error Resume Next: Form1.Show {modal}: Debug.Print \"after\"",
                [("Form1", form, FormDesigner.Read(form)!)], (_, shown) => Click(shown, ["Command1"]));

            Assert.AreEqual((ExecutionOutcome.RuntimeError, 5, "Resize"), (result.Outcome, result.ErrorNumber, string.Join(" | ", printed)), engine.ToString());
        }
    }

    // a button of a modal form, which a handler of the other form shows, ends the program: none of the program's code runs after the Show (observed in
    // Excel, of an error).
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Err.Raise 5", ExecutionOutcome.RuntimeError, 5)]
    [DataRow("End", ExecutionOutcome.Halted, 0)]
    public async Task AHandlerOfAModalForm_ThatEndsTheProgram_RunsNothingAfterTheShow(string ends, ExecutionOutcome outcome, int number)
    {
        static void ClickOnceShown(Used forms, string name) => Dispatcher.UIThread.Post(() =>
        {
            if (forms.Named(name) is { } form && form.Form.Window.IsVisible)
            {
                Click(form, ["Command1"]);
            }
            else
            {
                ClickOnceShown(forms, name);
            }
        }, DispatcherPriority.Background);

        var first = Form("Form1", Sub("Command1_Click()", "Debug.Print \"click\": Form2.Show vbModal: Debug.Print \"after\""));
        var second = Form("Form2", Sub("Command1_Click()", $"Debug.Print \"second\": {ends}: Debug.Print \"after it\""));
        (string, string, FormDescriptor)[] designed = [("Form1", first, FormDesigner.Read(first)!), ("Form2", second, FormDesigner.Read(second)!)];
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var (result, printed) = await RunAsync(engine, "Form1.Show", designed,
                (forms, form) =>
                {
                    Click(form, ["Command1"]);
                    ClickOnceShown(forms, "Form2");
                });

            Assert.AreEqual((outcome, number, "click | second"), (result.Outcome, result.ErrorNumber, string.Join(" | ", printed)), engine.ToString());
        }
    }

    // a handler that unloads the last form, then makes a call that lets other code run, runs to its end; the program ends then, and so does a modal Show
    // (measured in VB6). Form2 is shown modal once the last form is unloaded, and hides as soon as it is.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Form1.Show", "Debug.Print \"b\": Server.Say \"x\"", "click | b | clicked", DisplayName = "calls an outside server")]
    [DataRow("Form1.Show", "Debug.Print \"b\": DoEvents", "click | b | clicked", DisplayName = "calls DoEvents")]
    [DataRow("Form1.Show", "Set Form1 = Nothing: Debug.Print \"b\": Server.Say \"x\"", "click | b | clicked",
        DisplayName = "lets go of the form, and calls an outside server")]
    [DataRow("Form1.Show vbModal: Debug.Print \"main\"", "Debug.Print \"b\": Server.Say \"x\"", "click | b | clicked | main",
        DisplayName = "calls an outside server, under a modal Show")]
    [DataRow("Form1.Show", "Form2.Show vbModal: Unload Form2: Debug.Print \"b\": Server.Say \"x\"", "click | shown | b | clicked",
        DisplayName = "shows another form modal, and calls an outside server")]
    [DataRow("Form1.Show vbModal: Debug.Print \"main\"", "Form2.Show vbModal: Unload Form2: Debug.Print \"b\": Server.Say \"x\"",
        "click | shown | b | clicked | main",
        DisplayName = "shows another form modal, under a modal Show")]
    public async Task AHandlerThatUnloadsTheLastForm_RunsToItsEnd(string main, string then, string expected)
    {
        await AssertPrintsAsync(expected, main, $"Unload Me: {then}", "", "", ["Command1"], shown: "Debug.Print \"shown\"");
        await AssertPrintsAsync(expected, main, $"Unload Me: {then}", "", "", ["Command1"], shown: "Debug.Print \"shown\"", formsAcrossThePipe: true);
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnEnd_AfterTheLastFormIsUnloaded_EndsTheProgram()
    {
        foreach (var acrossThePipe in new[] { false, true })
        {
            foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
            {
                var (result, printed) = await RunAsync(
                    engine, "Form1.Show", Forms("Unload Me: Server.Say \"x\": End", "", ""), (_, form) => Click(form, ["Command1"]),
                    formsAcrossThePipe: acrossThePipe);

                Assert.AreEqual((ExecutionOutcome.Halted, "click"), (result.Outcome, string.Join(" | ", printed)),
                    $"{engine}, forms across the pipe: {acrossThePipe}");
            }
        }
    }

    // a loop that never ends by itself, with no form left, is what the user stops: the stop interrupts the handler, and the run ends as an End ends it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ADoEventsLoop_WithNoFormLeft_IsEndedByAStop()
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var looping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = new StandInServer(() => looping.TrySetResult());

            var (result, printed) = await RunAsync(
                engine, "Form1.Show", Forms("Unload Me: Do: DoEvents: Server.Await \"x\": Loop", "", ""), (_, form) => Click(form, ["Command1"]),
                server, cancelWhen: looping.Task);

            Assert.AreEqual((ExecutionOutcome.Halted, "click"), (result.Outcome, string.Join(" | ", printed)), $"{engine}: {result.ErrorMessage}");
        }
    }

    // a debugger that stops the handler once the last form is unloaded has a program to go on with, or to end.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(true, DisplayName = "resumed")]
    [DataRow(false, DisplayName = "ended")]
    public async Task AHandlerThatStops_AfterItsLastFormIsUnloaded_WaitsForTheDebugger(bool resumed)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            _ = await RunAsync(engine, "Form1.Show", Forms("Unload Me: Stop", "", ""), (_, form) => Click(form, ["Command1"]),
                atItsStop: async (provider, stopped) =>
            {
                Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, $"{engine}: {stopped.ErrorMessage}");
                if (resumed)
                {
                    var ended = await provider.Execution.ResumeAsync(step: null, CancellationToken.None).WaitAsync(WaitBound);
                    var printed = string.Join(" | ", ended.Output.Select(line => line.Trim()));
                    Assert.AreEqual((ExecutionOutcome.Completed, "clicked"), (ended.Outcome, printed), $"{engine}: {ended.ErrorMessage}");
                }
                else
                {
                    _ = await provider.Execution.TerminateAsync(wipe: true).WaitAsync(WaitBound);
                }

                Assert.AreEqual(ProgramState.Idle, provider.Execution.State, engine.ToString());
            });
        }
    }

    // a cap on a hang of one wait, which is over before its program's own is (Bound): the wait is given up, the windows' thread goes on, and what hung is the
    // failure of its own test alone.
    private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(20);

    // a handler, in both engines, that calls a server of its own process, which waits for something on the windows' thread: what the wait fails with is the
    // failure of the test, and the program ends whether it does or not.
    private static async Task AssertAHandlersWaitEndsAsync(Action wait)
    {
        var failures = new ConcurrentQueue<string>();
        var waits = 0;
        var server = new StandInServer(() =>
        {
            waits++;
            try
            {
                Assert.IsTrue(RDFormsUI.Dispatcher.CheckAccess(), "the handler does not run on the windows' thread");
                wait();
            }
            catch (Exception exception)
            {
                failures.Enqueue(exception.Message);
            }
        });

        await AssertPrintsAsync("click | clicked | close", "Form1.Show", "Server.Await \"x\"", "", "", ["Command1", "Command2"], server);

        Assert.AreEqual(string.Empty, string.Join(Environment.NewLine, failures));
        Assert.AreEqual(2, waits, "one wait for each engine");
    }

    // waits for work that continues in the context of the thread that waits, and says whether it ended.
    private static bool WaitsForWork()
    {
        static async Task Continued() => await Task.Yield();

#pragma warning disable VSTHRD002 // the subject.
        return Continued().Wait(WaitBound);
#pragma warning restore VSTHRD002
    }

    // a library in the process that waits for work of its own, as an extension's can: the work is not continued on the thread that waits. What RDForms awaits in
    // a call the handler makes is.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task AHandlersCall_ThatWaitsForWorkThatContinuesInItsContext_Ends()
        => AssertAHandlersWaitEndsAsync(() =>
        {
            var inACall = RDFormsUI.Run(new RDCore.Forms.Avalonia.Rendering.RDFormsProgram(), () => SynchronizationContext.Current);
            Assert.IsInstanceOfType<AvaloniaSynchronizationContext>(inACall, "a call to RDForms is not in the windows' own context");
            Assert.IsTrue(WaitsForWork(), "the work waits for the windows' thread, which waits for the work");
        });

    // FontBold of a control that holds a font of the program's changes that font, whose FontChanged is handled before the change returns, on the windows' thread.
    [TestMethod]
    public void AChangeOfTheProgramsFont_WhoseHandlerWaitsForWorkThatContinuesInItsContext_Ends()
    {
        var ended = new List<bool>();
        var session = Substitute.For<ISessionObjectHost>();
        session.Invoke(Arg.Any<SessionObjectCall>()).Returns(_ =>
        {
            ended.Add(WaitsForWork());
            return null;
        });
        var font = new SessionObjectReference("font 7", session)
        {
            Font = new SessionFont("Arial", IsNamed: true, 12m, 400, 0, Italic: false, Underline: false, Strikethrough: false),
        };
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = host.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty)
        {
            Kind = FormDesignerKind.VisualBasic6,
            Caption = "Form1",
            DesignerText = Form("Form1"),
        });
        try
        {
            var text = host.Server.Invoke(form, "Text1", AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture)!;
            _ = host.Server.Invoke(text, "Font", AutomationInvocation.Set, [font], [false], CultureInfo.InvariantCulture);
            _ = host.Server.Invoke(text, "FontBold", AutomationInvocation.Let, [true], [false], CultureInfo.InvariantCulture);
        }
        finally
        {
            host.Destroy(form);
        }

        CollectionAssert.AreEqual(new[] { true }, ended, "the work waits for the windows' thread, which waits for the work");
    }

    // whether an external host starts as a call of the handler starts it: in the context of the windows' thread, which waits for it. The start blocks a thread of
    // its own, which stops the host as well, so that one that hangs can be given up.
    private static bool Starts(Func<ExternalHost> create)
    {
        var context = SynchronizationContext.Current;
        var started = false;
        var starting = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            using var host = create();
            started = host.TryConnect(out _);
        })
        {
            IsBackground = true,
        };
        starting.Start();
        Assert.IsTrue(starting.Join(WaitBound), "the start of the external host waits for the windows' thread, which waits for the start");
        return started;
    }

    // the first call that needs the external host starts it, and waits for the connection to its process.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task AHandlerThatIsTheFirstToStartTheExternalHost_IsAnswered_WhenItsProcessCannotStart()
        => AssertAHandlersWaitEndsAsync(() =>
        {
            static async Task NoProcess()
            {
                await Task.Yield();
                throw new InvalidOperationException("The process cannot start.");
            }

            var process = Substitute.For<IRDCoreServerProcess>();
            process.HasExited.Returns(true);
            process.StartAsync(default!, default!, default!, default).ReturnsForAnyArgs(_ => NoProcess());
            var connection = new ChildConnection(process, Substitute.For<ILanguageServerProtocolTransportLayer>(), NullLogger<ChildConnection>.Instance);

            Assert.IsFalse(Starts(() => new ExternalHost(() => new ExternalHostProcess(connection, "rdc"), NullLogger<ExternalHost>.Instance)),
                "the external host has no process");
            _ = process.ReceivedWithAnyArgs(1).StartAsync(default!, default!, default!, default);
        });

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public Task AHandlerThatIsTheFirstToStartTheExternalHost_StartsItsProcess()
        => AssertAHandlersWaitEndsAsync(() => Assert.IsTrue(Starts(ExternalHosts.New), "the external host did not start"));

    private sealed class Clicked(Action<AutomationEvent> click) : IAutomationEventSink
    {
        public void OnEvent(AutomationEvent raised)
        {
            if (raised.Name == "Click")
            {
                click(raised);
            }
        }
    }

    // what is said when the user clicks a button of a form while no program runs, and a program is started: `click` hears the click on the windows' thread, and
    // `program` is the program's thread. A program that hangs is let go by the end of its hold, and fails with `hung`.
    private static async Task<string> SaidAsync(
        string hung, Action<SessionTurn, ConcurrentQueue<string>, AutomationEvent> click, Action<SessionTurn, ConcurrentQueue<string>, Action> program)
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var turn = new SessionTurn();
        turn.Running += host.Hold;
        var said = new ConcurrentQueue<string>();
        var form = host.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty)
        {
            Kind = FormDesignerKind.VisualBasic6,
            Caption = "Form1",
            DesignerText = Form("Form1"),
        });
        try
        {
            var button = host.Server.Invoke(form, "Command1", AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture)!;
            host.Server.Advise(button, new Clicked(raised => click(turn, said, raised)));
            host.Show(form, modal: false);
            Click(RDFormsAutomationServer.HandleOf(form), ["Command1"]);

            // a call of the program that raises nothing: the windows' thread makes it after the hold the program asked for as it started.
            var ran = Task.Run(() => program(turn, said, () => _ = host.IsShown(form)));
            try
            {
                await ran.WaitAsync(WaitBound);
            }
            catch (TimeoutException)
            {
                host.Hold(false);
                await ran.WaitAsync(WaitBound);
                Assert.Fail(hung);
            }

            return string.Join(" | ", said);
        }
        finally
        {
            host.Destroy(form);
        }
    }

    // a click comes as a program starts, and waits; the program's DoEvents waits for the click.
    [TestMethod]
    [DataRow(true, DisplayName = "the click waits to be let in")]
    [DataRow(false, DisplayName = "the click waits for the turn")]
    public async Task AProgramThatStartsWhileAClickWaits_HandlesIt_InItsDoEvents(bool toBeLetIn)
    {
        using var clicked = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();

        var order = await SaidAsync("the program's DoEvents waits for the click, whose thread holds the windows' messages until the program ends",
            (turn, said, raised) =>
            {
                using (turn.Waiting())
                {
                    clicked.Set();
                    started.Wait();
                    while (toBeLetIn && !turn.IsOpenForEvents)
                    {
                        raised.Serve(TimeSpan.FromMilliseconds(10));
                    }

                    turn.RunEvent(() => said.Enqueue("click"), raised.Serve);
                }
            },
            (turn, said, call) =>
            {
                clicked.Wait();
                turn.Enter();
                started.Set();
                call();
                said.Enqueue("called");
                turn.Pump();
                said.Enqueue("program");
                turn.Exit();
            });

        Assert.AreEqual("called | click | program", order);
    }

    // an event gives its thread to the program's calls for the time it says, however many come: a handler outside the process has calls of its own for it.
    [TestMethod]
    public async Task AnEventThatWaits_HasItsThreadBack_WhileAProgramMakesCallsWithoutAPause()
    {
        using var clicked = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        using var back = new ManualResetEventSlim();

        var order = await SaidAsync("the event's thread makes the program's calls for as long as they come",
            (_, said, raised) =>
            {
                clicked.Set();
                started.Wait();

                // long enough that a loaded machine leaves no such pause between two of the calls.
                raised.Serve(TimeSpan.FromMilliseconds(100));
                said.Enqueue("back");
                back.Set();
            },
            (turn, said, call) =>
            {
                clicked.Wait();
                turn.Enter();
                started.Set();
                while (!back.IsSet)
                {
                    call();
                }

                said.Enqueue("program");
                turn.Exit();
            });

        Assert.AreEqual("back | program", order);
    }

    // a handler is in a call of its own as a program starts: it goes on while the program runs, and the windows' messages are held once it is done.
    [TestMethod]
    public async Task AProgramThatStartsWhileAHandlerWaits_HoldsTheWindowsMessages_OnceTheHandlerIsDone()
    {
        using var waits = new ManualResetEventSlim();
        using var answered = new ManualResetEventSlim();
        using var handled = new ManualResetEventSlim();
        using var dispatched = new ManualResetEventSlim();

        var order = await SaidAsync("the handler cannot go on: its thread holds the windows' messages until the program ends",
            (turn, said, raised) =>
            {
                turn.RunEvent(() =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        said.Enqueue("message");
                        dispatched.Set();
                    });
                    using (turn.Yield())
                    {
                        waits.Set();
                        ServedThread.Current!.WaitFor(answered.WaitHandle);
                    }

                    said.Enqueue("click");
                }, raised.Serve);
                handled.Set();
            },
            (turn, said, call) =>
            {
                waits.Wait();
                turn.Enter();
                call();
                answered.Set();
                using (turn.Yield())
                {
                    handled.Wait();
                }

                // the windows' thread takes the message between two of these calls, unless it holds it.
                for (var calls = 0; calls < 100; calls++)
                {
                    call();
                }

                said.Enqueue("program");
                turn.Exit();
                dispatched.Wait();
            });

        Assert.AreEqual("click | program | message", order);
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
            RemoteAutomationServer.HandlingEvent = (7, true);
            try
            {
                Dispatcher.UIThread.Post(() =>
                {
                    said.Enqueue("message");
                    dispatched.SetResult();
                }, DispatcherPriority.Background);
                ServedThread.Current!.WaitFor(answered.WaitHandle);
                said.Enqueue($"handler of {RemoteAutomationServer.HandlingEvent.Number}");
            }
            finally
            {
                RemoteAutomationServer.HandlingEvent = outer;
            }
        }, DispatcherPriority.Send).GetTask();

        var asked = Task.Run(() =>
        {
            var outer = RemoteAutomationServer.HandlingEvent;
            RemoteAutomationServer.HandlingEvent = (8, true);
            try
            {
                RDFormsUI.Run(new RDCore.Forms.Avalonia.Rendering.RDFormsProgram(), () => said.Enqueue($"call for {RemoteAutomationServer.HandlingEvent.Number}"));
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

    // a window that throws of its own, on the windows' thread, ends the run with a message wherever the program waits: the run is the one a command or a built
    // program makes. What the window throws after that is let go.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Form1.Show", "back", false, DisplayName = "waiting for its forms")]
    [DataRow("Form1.Show vbModal", "", false, DisplayName = "in a modal Show")]
    [DataRow("Form1.Show vbModal", "", true, DisplayName = "in a modal Show, by a window that throws again as it is hidden")]
    public async Task AnExceptionOnTheWindowsThread_EndsTheRun_WithAMessage(string show, string printed, bool throwsAsItIsHidden)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var host = ExternalHosts.InThisProcess(new StandInServer(), UnavailableFormHost.Instance);
            var servers = new RemoteAutomationServer(host);
            var (automation, hosted) = RDFormsHosting.Compose(servers, servers, ProgramCoercion.Of, new FormsOptions { Headless = true });
            using var thrownAgain = new ManualResetEventSlim();
            RDFormsObject? shown = null;
            var forms = new Used(hosted, form =>
            {
                shown = form;
                if (throwsAsItIsHidden)
                {
                    form.Form.Window.PropertyChanged += (_, changed) =>
                    {
                        if (changed.Property == Visual.IsVisibleProperty && changed.NewValue is false)
                        {
                            throw new InvalidOperationException("the window broke as it was hidden");
                        }
                    };
                }

                Dispatcher.UIThread.Post(() => throw new InvalidOperationException("the window broke"), DispatcherPriority.Background);
                // it comes while the run ends, or once it stopped listening: it ends nothing, this process included.
                Dispatcher.UIThread.Post(() =>
                {
                    thrownAgain.Set();
                    throw new InvalidOperationException("and once more");
                }, DispatcherPriority.Background);
            });
            var world = new ExternalWorld(automation, UnavailableNativeLibraryHost.Instance)
            {
                Forms = forms,
                Interaction = RDFormsHosting.DialogsOf(hosted)!,
                InProcessFormsFailure = failed => RDFormsHosting.OnFailure(hosted, failed),
            };
            using var ending = new CancellationTokenSource();
            var output = new StringWriter();
            var error = new StringWriter();
            var exit = -1;

            // the first run only loads the program: the run under test is the one after it.
            var run = ModuleWorkspace.InspectAsync([], Program($"If Command$ <> \"go\" Then Exit Sub: {show}: Debug.Print \"back\""), async (provider, _, _) =>
            {
                var (_, main) = ProgramRunner.EntryPointOf(provider.Session, ["Program"], null, out _)!.Value;
                var errorDetails = Substitute.For<IErrorDetailsRecorder>();
                exit = await ProgramRunner.RunAsync(provider, main, ["go"], errorDetails, output, error, unattended: false, ending.Token);
            }, libraries: new ModuleWorkspace.WorkspaceLibraries(["VB", "VBRUN", "Outside"], Libraries(), Outside: world), language: SupportedLanguages.VB6,
                engine: engine, forms: Forms("", "", ""));
            try
            {
                await run.WaitAsync(WaitBound);
            }
            catch (TimeoutException)
            {
                // the program and the windows' thread are let go of, so that the rows after this one have them.
                await ending.CancelAsync();
                Dispatcher.UIThread.Post(() => shown?.Form.Hide(), DispatcherPriority.Send);
                await run.WaitAsync(WaitBound);
                Assert.Fail($"{engine}: the window's exception did not end the run. {error}");
            }

            Assert.IsTrue(thrownAgain.Wait(WaitBound), $"{engine}: the window did not throw again");
            // nothing listens any more: the run is over, and its process goes on.
            Dispatcher.UIThread.Post(() => throw new InvalidOperationException("and after the run"), DispatcherPriority.Background);
            // the windows' thread takes a job only if the exceptions before it did not end it.
            await RDFormsUI.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).GetTask().WaitAsync(WaitBound);

            Assert.AreEqual((ProgramRunner.Failed, printed), (exit, output.ToString().Trim()), $"{engine}: {error}");
            var said = error.ToString().Trim();
            StringAssert.Contains(said, nameof(InvalidOperationException), engine.ToString());
            StringAssert.EndsWith(said, "the window broke", engine.ToString());
            Assert.HasCount(1, said.Split('\n'), $"{engine}: it says more than why it ended. {said}");
        }
    }
}
