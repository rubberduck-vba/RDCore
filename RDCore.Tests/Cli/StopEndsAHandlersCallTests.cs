using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.External.Native;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.External;
using System.Globalization;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A program that is stopped while a handler of a server's event, and not its own code, is in a call that does not return is over once that call is ended
/// or returns: however it is stopped, its session is free, and its next run calls the server again.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class StopEndsAHandlersCallTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(1);

    // a class that handles the events of a server it holds: what the handlers do is said by the test.
    private static (string, string)[] Listener(string told, string raise = "Source.Raise") =>
    [
        ("Listener", ClassModule("Listener",
        [
            "Option Explicit",
            "Private WithEvents Source As Outside.Server",
            "Public Answered As Boolean",
            "Public Sub Listen()",
            "Set Source = New Outside.Server",
            raise,
            "End Sub",
            "Public Sub Telling()",
            "Source_Told",
            "End Sub",
            "Public Sub Meet()",
            "Source.Meet",
            "End Sub",
            "Private Sub Source_Told()",
            "Debug.Print \"told\"",
            told,
            "Answered = True",
            "Debug.Print \"answered\"",
            "End Sub",
            "Private Sub Source_Asked()",
            "Debug.Print \"asked\"",
            "Stop",
            "End Sub",
        ])),
    ];

    // Main goes on once the handler's call is held, and runs until the handler is done: Meet gives the turn up for it.
    private static string Program() => StandardModule("Program",
    [
        "Option Explicit",
        "Public Heard As Listener",
        "Public Sub Main()",
        "If Not Heard Is Nothing Then Debug.Print \"kept \" & Heard.Answered",
        "Set Heard = New Listener",
        "Heard.Listen",
        "Heard.Meet",
        "Do Until Heard.Answered",
        "Heard.Meet",
        "Loop",
        "Debug.Print \"done\"",
        "End Sub",
    ]);

    private static WorkspaceLibraries LibrariesOf(ExternalHost host)
        => new(["Outside"], EventfulServer.Libraries, Outside: ExternalHosts.WorldOf(host));

    private static ExternalHost HostOf(EventfulServer lab, HeldExternalHost.ArmedClock clock)
        => new(lab.NewProcess, NullLogger<ExternalHost>.Instance, clock);

    private static Task<DebugAck> EndAsync(EnvironmentSessionProvider provider, bool wipe)
        => new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams { Wipe = wipe }, CancellationToken.None);

    private static void AssertRan(ExecuteResult result, ExecutionOutcome outcome, string printed)
    {
        Assert.AreEqual(outcome, result.Outcome, result.ErrorMessage);
        Assert.AreEqual(printed, EventfulServer.OutputOf(result));
    }

    [TestMethod]
    [DataRow("Source.Raise", DisplayName = "a handler of an event")]
    [DataRow("Source.CallBack Me", DisplayName = "a member of the program's object that the server calls")]
    public async Task ARunWhoseRequestIsCancelled_IsOverOnceItsHandlersCallIsEnded(string raise)
    {
        using var lab = new EventfulServer { Holds = true };
        var clock = new HeldExternalHost.ArmedClock();
        using var host = HostOf(lab, clock);
        var passed = clock.Armed.Task.ContinueWith(_ => clock.PassTheGrace(), TaskScheduler.Default);
        var running = InspectAsync(Listener("Source.Wait", raise), Program(), async (_, first, runAgain) =>
        {
            await passed.WaitAsync(Bound);
            AssertRan(first, ExecutionOutcome.Halted, "told");
            Assert.IsNull(host.Running, "the host that made the call is ended");

            lab.Holds = false;
            AssertRan(await runAgain().WaitAsync(Bound), ExecutionOutcome.Completed, "told|answered|done");
            Assert.AreEqual(2, host.Running?.Number);
        }, cancelWhen: _ => lab.Called.Task, libraries: LibrariesOf(host), engine: VBExecutionEngine.Interpreter);

        await EndsAsync(running, lab);
    }

    // the external host ends while it is told whether a program runs, as the program starts to wait for its forms, or no longer does.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AHostThatEndsWhileItIsToldToHoldMessages_IsNoErrorOfTheProgram(bool holds)
    {
        using var external = new HeldExternalHost();
        IFormHost forms = new RemoteAutomationServer(external.Host);
        _ = forms.IsAvailable;
        Assert.IsNotNull(external.Host.Running, "the host is started");
        external.Holds = true;
        var telling = Task.Factory.StartNew(() => forms.Hold(holds), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await external.Called.Task.WaitAsync(Bound);

        external.Crash();

        await telling.WaitAsync(Bound);
        Assert.IsNull(external.Host.Running, "the host ended");
    }

    [TestMethod]
    public void AHostThatRunsAndFailsToHoldMessages_IsAnError()
    {
        var failing = Substitute.For<IFormHost>();
        failing.When(each => each.Hold(Arg.Any<bool>())).Do(_ => throw new AutomationException(unchecked((int)0x80004005), "no"));
        using var host = ExternalHosts.InThisProcess(Substitute.For<IAutomationServer>(), failing);
        IFormHost forms = new RemoteAutomationServer(host);
        _ = forms.IsAvailable;
        Assert.IsNotNull(host.Running, "the host is started");

        _ = Assert.ThrowsExactly<AutomationException>(() => forms.Hold(true));
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AProgramThatRunsUnderADebugger_IsOverOnceItsHandlersCallIsEnded(VBExecutionEngine engine)
    {
        using var lab = new EventfulServer();
        var clock = new HeldExternalHost.ArmedClock();
        using var host = HostOf(lab, clock);
        var inspecting = InspectAsync(Listener("Source.Wait"), Program(), async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            lab.Holds = true;
            var running = runAgain();
            await lab.Called.Task.WaitAsync(Bound);
            var ending = EndAsync(provider, wipe: true);
            await clock.Armed.Task.WaitAsync(Bound);
            Assert.IsFalse(running.IsCompleted, "the handler's call has its grace to return");
            clock.PassTheGrace();

            Assert.AreEqual(ExecutionOutcome.Halted, (await running.WaitAsync(Bound)).Outcome);
            Assert.IsTrue((await ending.WaitAsync(Bound)).Acted);
            Assert.IsNull(host.Running, "the host that made the call is ended");

            lab.Holds = false;
            AssertRan(await runAgain().WaitAsync(Bound), ExecutionOutcome.Completed, "told|answered|done");
        }, debug: true, libraries: LibrariesOf(host), engine: engine);

        await EndsAsync(inspecting, lab);
    }

    // the handler that waits at the Stop is of an event raised by a call of another handler, which does not return once it is handled: the call is ended, or
    // returns during the grace and leaves the host as it is.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AProgramAtAStopOfAHandler_IsOverOnceTheCallBeneathItIs(bool returns)
    {
        using var lab = new EventfulServer { Holds = true };
        var clock = new HeldExternalHost.ArmedClock();
        using var host = HostOf(lab, clock);
        var inspecting = InspectAsync(Listener("Source.AskThenWait"), Program(), async (provider, first, runAgain) =>
        {
            AssertRan(first, ExecutionOutcome.Suspended, "told|asked");
            var ending = EndAsync(provider, wipe: true);
            await lab.Called.Task.WaitAsync(Bound);
            await clock.Armed.Task.WaitAsync(Bound);
            Assert.IsFalse(ending.IsCompleted, "the handler's call has its grace to return");
            if (returns)
            {
                lab.Let.Set();
            }
            else
            {
                clock.PassTheGrace();
            }

            Assert.IsTrue((await ending.WaitAsync(Bound)).Acted);
            Assert.AreEqual(returns ? 1 : null, host.Running?.Number);

            lab.Holds = false;
            AssertRan(await runAgain().WaitAsync(Bound), ExecutionOutcome.Suspended, "told|asked");
            _ = await EndAsync(provider, wipe: true).WaitAsync(Bound);
        }, debug: true, libraries: LibrariesOf(host));

        await EndsAsync(inspecting, lab);
    }

    // the pause is at the handler's next line, once its call returns.
    [TestMethod]
    public async Task APause_EndsNoCallOfAHandler()
    {
        using var lab = new EventfulServer();
        var clock = new HeldExternalHost.ArmedClock();
        using var host = HostOf(lab, clock);
        var inspecting = InspectAsync(Listener("Source.Wait"), Program(), async (provider, _, runAgain) =>
        {
            lab.Holds = true;
            var running = runAgain();
            await lab.Called.Task.WaitAsync(Bound);
            var paused = await new HostDebugPauseHandler(provider).Handle(new HostDebugPauseParams(), CancellationToken.None).WaitAsync(Bound);

            Assert.IsTrue(paused.Acted);
            Assert.AreEqual(0, clock.Pending, "nothing is to end the call");
            Assert.IsFalse(running.IsCompleted, "the handler is in its call");
            lab.Let.Set();
            var stopped = await running.WaitAsync(Bound);
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            StringAssert.EndsWith(EventfulServer.OutputOf(stopped), "told");
            Assert.AreEqual(1, host.Running?.Number);
            Assert.IsTrue((await EndAsync(provider, wipe: true).WaitAsync(Bound)).Acted);
        }, debug: true, libraries: LibrariesOf(host));

        await EndsAsync(inspecting, lab);
    }

    // a run that hangs fails the test at its bound, and goes on once its calls return: nothing is left waiting.
    internal static async Task EndsAsync(Task running, EventfulServer lab)
    {
        try
        {
            await running.WaitAsync(Bound * 3);
        }
        finally
        {
            lab.Dispose();
        }
    }

    /// <summary>
    /// The same for a program whose own code is over, which waits for its Visual Basic 6.0 forms: RDForms', headless, in the program's process or in the
    /// external host with the server.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    [TestCategory("External host")]
    public sealed class WithAFormLoaded
    {
        private static readonly string Form = string.Join("\r\n",
            "VERSION 5.00",
            "Begin VB.Form Form1 ",
            "   Caption         =   \"Form1\"",
            "   ClientHeight    =   3195",
            "End",
            "Attribute VB_Name = \"Form1\"",
            "Attribute VB_GlobalNameSpace = False",
            "Attribute VB_Creatable = False",
            "Attribute VB_PredeclaredId = True",
            "Attribute VB_Exposed = False",
            "Option Explicit",
            string.Empty);

        private static readonly string Waiting = StandardModule("Program",
            "Option Explicit",
            "Public Heard As Listener",
            "Public Sub Main()",
            "Load Form1",
            "Set Heard = New Listener",
            "Heard.Listen",
            "End Sub");

        private static WorkspaceLibraries LibrariesOf(ExternalHost host, bool inProcess)
        {
            var world = ExternalHosts.WorldOf(host);
            if (inProcess)
            {
                var (automation, forms) = RDFormsHosting.Compose(world.Automation, world.Forms, new FormsOptions { Headless = true });
                world = new ExternalWorld(automation, UnavailableNativeLibraryHost.Instance) { Forms = forms, Host = host };
            }

            return new(["VB", "VBRUN", "Outside"], EventfulServer.Libraries, Outside: world);
        }

        private static async Task RunAsync(
            EventfulServer lab, ExternalHost host, bool inProcess, string told,
            Func<EnvironmentSessionProvider, ExecuteResult, Func<Task<ExecuteResult>>, Task> inspect,
            Func<EnvironmentSessionProvider, Task>? cancelWhen = null, VBExecutionEngine? engine = null)
            => await EndsAsync(
                InspectAsync(Listener(told, "Source.RaiseOnceItWaits"), Waiting, inspect, cancelWhen,
                    debug: cancelWhen is null, libraries: LibrariesOf(host, inProcess),
                    language: SupportedLanguages.VB6, forms: [("Form1", Form, FormDesigner.Read(Form)!)], engine: engine),
                lab);

        [TestMethod]
        [TestCategory(TestCategories.Slow)]
        [DataRow(false, VBExecutionEngine.Compiled)]
        [DataRow(false, VBExecutionEngine.Interpreter)]
        [DataRow(true, VBExecutionEngine.Compiled)]
        public async Task ARunWhoseRequestIsCancelled_IsOverOnceItsHandlersCallIsEnded(bool inProcess, VBExecutionEngine engine)
        {
            using var lab = new EventfulServer { Holds = true, HostsForms = !inProcess };
            var clock = new HeldExternalHost.ArmedClock();
            using var host = HostOf(lab, clock);
            var passed = clock.Armed.Task.ContinueWith(_ => clock.PassTheGrace(), TaskScheduler.Default);
            await RunAsync(lab, host, inProcess, "Source.Wait\r\nUnload Form1", async (_, first, runAgain) =>
            {
                await passed.WaitAsync(Bound);
                AssertRan(first, ExecutionOutcome.Halted, "told");
                lab.Holds = false;
                Assert.AreEqual(ExecutionOutcome.Completed, (await runAgain().WaitAsync(Bound)).Outcome);
                Assert.AreEqual(2, host.Running?.Number);
            }, cancelWhen: _ => lab.Called.Task, engine: engine);
        }

        // the program has an object, which the host can let go of only after another session's call: the handler's call returned, and the host stays.
        [TestMethod]
        [TestCategory(TestCategories.Slow)]
        public async Task ACancelledRun_IsWiped_WithoutWaitingForAnotherSessionsCall()
        {
            using var lab = new EventfulServer { Holds = true, HostsForms = true };
            var clock = new HeldExternalHost.ArmedClock();
            using var host = HostOf(lab, clock);
            var servers = ExternalHosts.WorldOf(host).Automation;
            var target = servers.CreateObject("Outside.Server");
            Task? other = null;

            async Task ReachedAsync()
            {
                await lab.Called.Task;
                other = Task.Factory.StartNew(
                    () => servers.Invoke(target, "Linger", AutomationInvocation.Method, [], [], CultureInfo.InvariantCulture),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                await lab.OtherArrived.Task;
            }

            var returned = clock.Armed.Task.ContinueWith(_ => lab.Let.Set(), TaskScheduler.Default);
            await RunAsync(lab, host, inProcess: false, "Source.Wait", (_, first, _) =>
            {
                AssertRan(first, ExecutionOutcome.Halted, "told");
                Assert.IsFalse(other!.IsCompleted, "the other session's call goes on");
                Assert.AreEqual(1, host.Running?.Number);
                return Task.CompletedTask;
            }, cancelWhen: _ => ReachedAsync());

            await returned.WaitAsync(Bound);
            await other!.WaitAsync(Bound);
        }

        [TestMethod]
        [TestCategory(TestCategories.Slow)]
        [DataRow(false)]
        [DataRow(true)]
        public async Task AProgramThatRunsUnderADebugger_IsOverOnceItsHandlersCallIsEnded(bool inProcess)
        {
            using var lab = new EventfulServer { HostsForms = !inProcess };
            var clock = new HeldExternalHost.ArmedClock();
            using var host = HostOf(lab, clock);
            await RunAsync(lab, host, inProcess, "Source.Wait\r\nUnload Form1", async (provider, first, runAgain) =>
            {
                Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
                lab.Holds = true;
                var running = runAgain();
                await lab.Called.Task.WaitAsync(Bound);
                var ending = EndAsync(provider, wipe: true);
                await clock.Armed.Task.WaitAsync(Bound);
                Assert.IsFalse(running.IsCompleted, "the handler's call has its grace to return");
                clock.PassTheGrace();

                Assert.AreEqual(ExecutionOutcome.Halted, (await running.WaitAsync(Bound)).Outcome);
                Assert.IsTrue((await ending.WaitAsync(Bound)).Acted);

                lab.Holds = false;
                Assert.AreEqual(ExecutionOutcome.Completed, (await runAgain().WaitAsync(Bound)).Outcome);
                Assert.AreEqual(2, host.Running?.Number);
            });
        }

        [TestMethod]
        [TestCategory(TestCategories.Slow)]
        [DataRow(false)]
        [DataRow(true)]
        public async Task AProgramAtAStopOfAHandler_IsOverOnceTheCallBeneathItIsEnded(bool inProcess)
        {
            using var lab = new EventfulServer { Holds = true, HostsForms = !inProcess };
            var clock = new HeldExternalHost.ArmedClock();
            using var host = HostOf(lab, clock);
            await RunAsync(lab, host, inProcess, "Source.AskThenWait", async (provider, first, runAgain) =>
            {
                AssertRan(first, ExecutionOutcome.Suspended, "told|asked");
                var ending = EndAsync(provider, wipe: true);
                await lab.Called.Task.WaitAsync(Bound);
                await clock.Armed.Task.WaitAsync(Bound);
                Assert.IsFalse(ending.IsCompleted, "the handler's call has its grace to return");
                clock.PassTheGrace();
                Assert.IsTrue((await ending.WaitAsync(Bound)).Acted);

                lab.Holds = false;
                AssertRan(await runAgain().WaitAsync(Bound), ExecutionOutcome.Suspended, "told|asked");
                _ = await EndAsync(provider, wipe: true).WaitAsync(Bound);
            });
        }

        // the handler unloaded the last form before its call: the program is over then, or waits for the handler and is stopped. Its run is over either way.
        [TestMethod]
        [TestCategory(TestCategories.Slow)]
        public async Task AStop_OnceAHandlerInACallHasUnloadedTheLastForm_LeavesNoRunWaiting()
        {
            using var lab = new EventfulServer { HostsForms = true };
            var clock = new HeldExternalHost.ArmedClock();
            using var host = HostOf(lab, clock);
            _ = clock.Armed.Task.ContinueWith(_ => clock.PassTheGrace(), TaskScheduler.Default);
            await RunAsync(lab, host, inProcess: false, "Unload Form1\r\nSource.Wait", async (provider, first, runAgain) =>
            {
                Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
                lab.Holds = true;
                var running = runAgain();
                await lab.Called.Task.WaitAsync(Bound);
                try
                {
                    _ = await EndAsync(provider, wipe: false).WaitAsync(Bound);
                    _ = await running.WaitAsync(Bound);
                }
                finally
                {
                    lab.Let.Set();
                }
            });
        }
    }
}
