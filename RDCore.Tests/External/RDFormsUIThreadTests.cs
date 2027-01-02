using Avalonia.Threading;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.Forms.Avalonia.Controls;
using RDCore.SDK.Platform;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;
using P = RDCore.Forms.Model.Properties;

namespace RDCore.Tests.External;

/// <summary>
/// The thread the RDForms windows run their loop on: the process's main thread for a macOS desktop, whose windows run there only, and a thread of their own
/// everywhere else. A test thread plays the part of the process's main thread, and the loop is a stand-in for Avalonia's, which a process sets up once. How
/// a loop is started on either thread, a failed setup included, is <c>ProcessMainThread</c>'s, and pinned with it in the SDK. What the thread draws while it
/// waits for a program that runs is pinned on the real loop, headless, with a clock the test moves.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class RDFormsUIThreadTests
{
    // what a setup makes: the thread it ran on.
    private sealed record SetUp(Thread Thread);

    [TestMethod]
    [DataRow(RDFormsPlatform.Desktop, true, true, DisplayName = "a macOS desktop runs on the main thread")]
    [DataRow(RDFormsPlatform.Headless, true, false, DisplayName = "headless windows on macOS run on a thread of their own")]
    [DataRow(RDFormsPlatform.Desktop, false, false, DisplayName = "a Windows or Linux desktop runs on a thread of its own")]
    [DataRow(RDFormsPlatform.Headless, false, false, DisplayName = "headless windows elsewhere run on a thread of their own")]
    public void TheWindowsLoop_RunsWhereTheSystemRunsWindows(RDFormsPlatform platform, bool macOS, bool onTheMainThread)
        => Assert.AreEqual(onTheMainThread ? RDFormsUIThreadPlacement.MainThread : RDFormsUIThreadPlacement.OwnThread, RDFormsUIThread.PlacementOf(platform, macOS));

    // runs a main thread on a thread of the test's own, which plays the part of the process's, and answers what it returned and the thread it was.
    private static (int Result, Thread Main) Serve(Func<ProcessMainThread, Task<int>> program)
    {
        var main = new ProcessMainThread();
        var result = -1;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = main.Run(() => program(main));
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });

        thread.Start();
        thread.Join();
        return failure is null ? (result, thread) : throw failure;
    }

    // the loop runs on the main thread for as long as the program does, and the main thread returns the program's exit code once it ends.
    [TestMethod]
    public void OnTheMainThread_TheLoopIsSetUpAndRunThere_AndEndsWithTheProgram()
    {
        SetUp? started = null;
        Thread? looped = null;

        var (result, main) = Serve(served =>
        {
            started = RDFormsUIThread.Start(RDFormsUIThreadPlacement.MainThread, served, () => new SetUp(Thread.CurrentThread), (_, token) =>
            {
                looped = Thread.CurrentThread;
                token.WaitHandle.WaitOne();
            });

            return Task.FromResult(0);
        });

        Assert.AreEqual(0, result);
        Assert.AreSame(main, started?.Thread);
        Assert.AreSame(main, looped);
    }

    // a process whose entry point serves no main thread cannot have windows that run there only: the start fails before anything is set up.
    [TestMethod]
    public void OnTheMainThread_WithNoMainThreadServed_FailsBeforeTheSetup()
    {
        var setUp = false;

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => RDFormsUIThread.Start(RDFormsUIThreadPlacement.MainThread, main: null, () =>
        {
            setUp = true;
            return new SetUp(Thread.CurrentThread);
        }, (_, _) => { }));

        StringAssert.Contains(failure.Message, "main thread is not served");
        Assert.IsFalse(setUp);
    }

    [TestMethod]
    public void OnAThreadOfItsOwn_TheLoopIsSetUpAndRunThere()
    {
        Thread? looped = null;
        (string? Name, bool IsBackground) thread = default;
        using var looping = new ManualResetEventSlim();

        // the thread is read as it runs: once the loop returns, it ends.
        var started = RDFormsUIThread.Start(RDFormsUIThreadPlacement.OwnThread, main: null, () =>
        {
            thread = (Thread.CurrentThread.Name, Thread.CurrentThread.IsBackground);
            return new SetUp(Thread.CurrentThread);
        }, (_, _) =>
        {
            looped = Thread.CurrentThread;
            looping.Set();
        });

        looping.Wait();
        Assert.AreNotSame(Thread.CurrentThread, started.Thread);
        Assert.AreSame(started.Thread, looped);
        Assert.AreEqual(("RDForms UI", true), thread);
    }

    // an event waits for its handlers for the time it has to give, whether or not a ProgressBar waits to be drawn. The bound on the wait is what a failure
    // takes.
    [TestMethod]
    [DoNotParallelize]
    public async Task TheHeldThreadsWaitForAnEvent_EndsAtItsTime_WithNothingToDraw()
    {
        RDFormsUI.StartUnattended("RDCore.Tests");
        RDFormsUI.Hold(true);
        try
        {
            var served = RDFormsUI.Dispatcher.InvokeAsync(() => RDFormsUI.Serve(TimeSpan.FromMilliseconds(20)), DispatcherPriority.Send);
            // wakes the held thread, which runs the two in their order.
            RDFormsUI.Run(RDCore.Forms.Avalonia.Rendering.RDFormsProgram.Default, () => { });

            await served.GetTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            RDFormsUI.Hold(false);
        }
    }

    private static FormDefinition EmptyForm() => new("Form1", ReadOnlyMemory<byte>.Empty)
    {
        Kind = FormDesignerKind.RDForms,
        Caption = "Form1",
        DesignerText = "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" />",
    };

    // what waits to be drawn holds the controls of the windows that closed since, and so do the end of a window on Windows, posted at the default priority, and
    // what Avalonia tells a window of its drawing, at the input's: a program that opens and unloads forms, and never lets its windows' messages through, would
    // pile them up. A Paint or a timer, which wait below, are no part of it.
    [TestMethod]
    [DoNotParallelize]
    public void AFormDestroyedWhileItsProgramRuns_LeavesNothingThatHoldsIt_AndPaintsNothing()
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        host.Hold(true);
        try
        {
            var form = host.Create(EmptyForm());
            var (ended, painted) = (false, false);
            RDFormsUI.Run(host.Server.Program, () =>
            {
                RDFormsUI.Dispatcher.Post(() => ended = true, DispatcherPriority.Input);
                RDFormsUI.Dispatcher.Post(() => painted = true, DispatcherPriority.Background);
            });

            host.Destroy(form);

            Assert.IsTrue(ended, "the end of the window still waits");
            Assert.IsFalse(painted, "what waits below the input was done");
        }
        finally
        {
            host.Hold(false);
        }
    }

    // what the last form's window posted waits for a DoEvents, and holds the window until then. A program that made no form has nothing that waits, and leaves
    // what waits for another program's forms alone.
    [TestMethod]
    [DoNotParallelize]
    public void DoEvents_HandlesWhatADestroyedFormLeft_AndNothingForAProgramThatMadeNone()
    {
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var other = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        host.Hold(true);
        try
        {
            host.Destroy(host.Create(EmptyForm()));
            var handled = false;
            RDFormsUI.Run(host.Server.Program, () => RDFormsUI.Dispatcher.Post(() => handled = true, DispatcherPriority.Input));

            other.DoEvents();
            Assert.IsFalse(handled, "a program with no form handled another's input");

            host.DoEvents();
            Assert.IsTrue(handled, "what the destroyed form left still waits");
        }
        finally
        {
            host.Hold(false);
        }
    }

    public enum Waits
    {
        WhileHeld,
        ForAThreadOfTheProgram,
        ForAnEventsHandlers,
    }

    // a program that computes handles no input, and the last Value it set can be one set too soon to be drawn: each wait of the held thread draws it once it
    // is due. The draw is heard by the layout pass it makes; the bound on the wait for it is what a failure takes, not what a pass does.
    [TestMethod]
    [DoNotParallelize]
    [DataRow(Waits.WhileHeld)]
    [DataRow(Waits.ForAThreadOfTheProgram)]
    [DataRow(Waits.ForAnEventsHandlers)]
    public void TheLastValueOfAProgressBar_IsDrawnByTheWaitOfTheHeldThread_WhichHandlesNoInput(Waits waits)
    {
        const string document = "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\">\n" +
            "  <ProgressBar Name=\"Bar1\" Left=\"8\" Top=\"8\" Width=\"200\" Height=\"20\" />\n" +
            "</Form>\n";
        var host = new RDFormsFormHost(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));
        var form = host.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty)
        {
            Kind = FormDesignerKind.RDForms,
            Caption = "Form1",
            DesignerText = document,
        });
        var clock = new ManualClock();
        using var drawn = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var done = new ManualResetEvent(false);
        Task? waiter = null;
        try
        {
            host.Show(form, modal: false);
            host.DoEvents();
            var bar = host.Server.Invoke(form, "Bar1", AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture)!;
            var window = RDFormsAutomationServer.HandleOf(form).Form.Window;
            var program = host.Server.Program;
            RDFormsUI.Run(program, () =>
            {
                RDFormsControl.SetTimeProvider(window, clock);
                window.View.LayoutUpdated += (_, _) => drawn.Set();
            });
            host.Hold(true);

            var handled = false;
            var owed = RDFormsUI.Run(program, () =>
            {
                // the first is drawn as it is set; the second is too soon after it.
                RDFormsAutomationServer.HandleOf(bar).Component.Set(P.ProgressBarValue, 10d);
                RDFormsAutomationServer.HandleOf(bar).Component.Set(P.ProgressBarValue, 90d);
                RDFormsUI.Dispatcher.Post(() => handled = true, DispatcherPriority.Input);
                var due = RDCore.Forms.Avalonia.Rendering.RDFormsFormWindow.DrawProgress();
                drawn.Reset();
                return due;
            });
            Assert.IsNotNull(owed, "a Value waits to be drawn");

            switch (waits)
            {
                case Waits.ForAThreadOfTheProgram:
                    waiter = Task.Run(() => RDFormsUI.Run(program, () =>
                    {
                        entered.Set();
                        ServedThread.Current!.WaitFor(done);
                    }));
                    entered.Wait();
                    break;
                case Waits.ForAnEventsHandlers:
                    _ = RDFormsUI.Dispatcher.InvokeAsync(() => RDFormsUI.Serve(TimeSpan.FromMinutes(1)), DispatcherPriority.Send);
                    // made by the event's wait, so that the thread is in it once this returns.
                    RDFormsUI.Run(program, () => { });
                    break;
            }

            clock.Advance(TimeSpan.FromMilliseconds(100));

            Assert.IsTrue(drawn.Wait(TimeSpan.FromSeconds(30)), "the last Value is not drawn");
            Assert.IsFalse(handled, "input was handled");
        }
        finally
        {
            _ = done.Set();
            host.Hold(false);
            waiter?.Wait();
            host.Destroy(form);
        }
    }
}
