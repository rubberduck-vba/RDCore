using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.Runtime.Execution;
using System.Globalization;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.External;

/// <summary>
/// The calls of the runs that share an external host, when one of the runs is stopped: its own call is ended with the host, its wait behind another's ends
/// alone, and nothing else changes.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class RunCallsTests
{
    private const int ServerUnavailable = unchecked((int)0x800706BA);
    private const int CallFailed = unchecked((int)0x800706BE);

    private static IAutomationServer ServersOf(HeldExternalHost external) => external.World.Automation;

    private static object? Invoke(HeldExternalHost external, object target, string member)
        => ServersOf(external).Invoke(target, member, AutomationInvocation.Method, [], [], CultureInfo.InvariantCulture);

    // a thread that others ask for calls, as the windows' thread is: says that it was served while it waited.
    private sealed class AskedThread : ServedThread
    {
        public bool Waited { get; private set; }

        public override void Serve()
        {
        }

        public override void WaitFor(WaitHandle done)
        {
            Waited = true;
            _ = done.WaitOne();
        }
    }

    // a call of a run, on a thread of its own as a program's is: completes with what it failed with, or with nothing once it returned.
    private static Task<AutomationException?> CallAsync(RunCalls run, HeldExternalHost external, object target, string member, ServedThread? served = null)
        => Task.Factory.StartNew(() =>
        {
            ServedThread.Current = served;
            using var making = RunCalls.OnThisThread(run);
            try
            {
                _ = Invoke(external, target, member);
                return null;
            }
            catch (AutomationException failure)
            {
                return failure;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // on a thread of the program's, and on one that makes the calls others ask of it while it waits.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ARunThatWaitsBehindAnothersCall_StopsWaitingAlone_AndTheHostStays(bool isServed)
    {
        var served = isServed ? new AskedThread() : null;
        using var external = new HeldExternalHost();
        var target = ServersOf(external).CreateObject("Lab.Thing");
        var host = external.Host.Running;
        external.Holds = true;
        var other = CallAsync(new RunCalls(external.Host), external, target, "Wait");
        await external.Called.Task.WaitAsync(AnswerGuard);
        using var stop = new CancellationTokenSource();
        var stopped = new RunCalls(external.Host);
        using var ends = stopped.EndsWith(stop.Token);
        var waiting = CallAsync(stopped, external, target, "Ping", served);
        await external.PingArrived.Task.WaitAsync(AnswerGuard);

        await stop.CancelAsync();
        external.Clock.PassTheGrace();

        Assert.AreEqual(CallFailed, (await waiting.WaitAsync(AnswerGuard))?.HResult);
        Assert.AreEqual(isServed, served?.Waited ?? false, "the thread makes the calls asked of it while it waits");
        Assert.IsTrue(stopped.IsCut, "the run lost the call to its stop");
        Assert.AreSame(host, external.Host.Running, "the other run's call keeps the host");
        Assert.IsFalse(other.IsCompleted, "the other run's call goes on");
        external.Let.Set();
        Assert.IsNull(await other.WaitAsync(AnswerGuard), "the other run's call returns");
    }

    [TestMethod]
    public async Task ARunWhoseOwnCallIsMade_EndsTheHost_AndTheOtherSessionsLoseTheirObjects()
    {
        using var external = new HeldExternalHost();
        var target = ServersOf(external).CreateObject("Lab.Thing");
        external.Holds = true;
        using var stop = new CancellationTokenSource();
        var stopped = new RunCalls(external.Host);
        using var ends = stopped.EndsWith(stop.Token);
        var held = CallAsync(stopped, external, target, "Wait");
        await external.Called.Task.WaitAsync(AnswerGuard);
        var other = new RunCalls(external.Host);
        var behind = CallAsync(other, external, target, "Ping");
        await external.PingArrived.Task.WaitAsync(AnswerGuard);

        await stop.CancelAsync();
        external.Clock.PassTheGrace();

        Assert.AreEqual(CallFailed, (await held.WaitAsync(AnswerGuard))?.HResult);
        Assert.IsTrue(stopped.IsCut);
        Assert.AreEqual(CallFailed, (await behind.WaitAsync(AnswerGuard))?.HResult, "the other run's call failed as one of a server that stopped does");
        Assert.IsFalse(other.IsCut, "it is an error of the other run's program, which it can handle");
        await external.Stopped.Task.WaitAsync(AnswerGuard);

        external.Holds = false;
        var gone = Assert.ThrowsExactly<AutomationException>(() => Invoke(external, target, "Ping"));
        Assert.AreEqual(ServerUnavailable, gone.HResult, "the other run's object went with the host");
        Assert.AreEqual(1, Invoke(external, ServersOf(external).CreateObject("Lab.Thing"), "Ping"), "its next object is a new host's");
        Assert.AreEqual(2, external.Host.Running?.Number);
    }

    // two calls in a row, and a stop with none in progress: nothing is ended, and the next call is not made.
    [TestMethod]
    public async Task ARunStoppedBetweenTwoCalls_EndsNothing_AndMakesNoOther()
    {
        using var external = new HeldExternalHost();
        var target = ServersOf(external).CreateObject("Lab.Thing");
        var host = external.Host.Running;
        using var stop = new CancellationTokenSource();
        var stopped = new RunCalls(external.Host);
        using var ends = stopped.EndsWith(stop.Token);
        Assert.IsNull(await CallAsync(stopped, external, target, "Wait").WaitAsync(AnswerGuard));

        await stop.CancelAsync();

        Assert.AreEqual(0, external.Clock.Pending, "no call is in progress to be ended");
        Assert.IsFalse(stopped.IsCut);
        Assert.AreEqual(CallFailed, (await CallAsync(stopped, external, target, "Ping").WaitAsync(AnswerGuard))?.HResult);
        Assert.IsTrue(stopped.IsCut);
        Assert.IsFalse(external.PingArrived.Task.IsCompleted, "the call never reached the host");
        Assert.AreSame(host, external.Host.Running);
    }

    // a handler of an event the call raised makes a call that does not return, inside the first: both end with the run.
    [TestMethod]
    public async Task ACallOfAnEventsHandler_InsideTheCallThatRaisedIt_EndsWithTheRun()
    {
        using var external = new HeldExternalHost();
        var target = ServersOf(external).CreateObject("Lab.Thing");
        using var stop = new CancellationTokenSource();
        var stopped = new RunCalls(external.Host);
        using var ends = stopped.EndsWith(stop.Token);
        var nested = new TaskCompletionSource<AutomationException?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ServersOf(external).Advise(target, new Handler(() =>
        {
            using var making = RunCalls.OnThisThread(stopped);
            try
            {
                _ = Invoke(external, target, "Wait");
                nested.SetResult(null);
            }
            catch (AutomationException failure)
            {
                nested.SetResult(failure);
            }
        }));
        external.Holds = true;
        var raising = CallAsync(stopped, external, target, "Raise");
        await external.Called.Task.WaitAsync(AnswerGuard);

        await stop.CancelAsync();
        external.Clock.PassTheGrace();

        Assert.AreEqual(CallFailed, (await nested.Task.WaitAsync(AnswerGuard))?.HResult);
        Assert.AreEqual(CallFailed, (await raising.WaitAsync(AnswerGuard))?.HResult);
        Assert.IsNull(external.Host.Running);
    }

    // a second stop, asked during the grace of the first and once more after it, ends nothing more: the next host is left alone.
    [TestMethod]
    public async Task ARunStoppedTwice_EndsOneHost()
    {
        using var external = new HeldExternalHost();
        var target = ServersOf(external).CreateObject("Lab.Thing");
        external.Holds = true;
        using var stop = new CancellationTokenSource();
        var stopped = new RunCalls(external.Host);
        using var ends = stopped.EndsWith(stop.Token);
        var held = CallAsync(stopped, external, target, "Wait");
        await external.Called.Task.WaitAsync(AnswerGuard);

        await stop.CancelAsync();
        stopped.EndTheCall();
        external.Clock.PassTheGrace();
        _ = await held.WaitAsync(AnswerGuard);
        _ = ServersOf(external).CreateObject("Lab.Thing");
        stopped.EndTheCall();
        external.Clock.PassTheGrace();

        Assert.AreEqual(2, external.Host.Running?.Number);
    }

    // the host goes on its own during the grace: the call it took with it is the stop's, and no error of the program's.
    [TestMethod]
    public async Task AHostThatStopsDuringTheGrace_EndsTheCallAsTheStopDoes()
    {
        using var external = new HeldExternalHost();
        var target = ServersOf(external).CreateObject("Lab.Thing");
        external.Holds = true;
        using var stop = new CancellationTokenSource();
        var stopped = new RunCalls(external.Host);
        using var ends = stopped.EndsWith(stop.Token);
        var held = CallAsync(stopped, external, target, "Wait");
        await external.Called.Task.WaitAsync(AnswerGuard);

        await stop.CancelAsync();
        external.Crash();

        Assert.AreEqual(CallFailed, (await held.WaitAsync(AnswerGuard))?.HResult);
        Assert.IsTrue(stopped.IsCut);
        external.Clock.PassTheGrace();
        _ = ServersOf(external).CreateObject("Lab.Thing");
        Assert.AreEqual(2, external.Host.Running?.Number, "the host that is gone is not ended again");
    }

    // the host the stop ended is gone: what the run's code asks next, which needs one, is refused and starts none.
    [TestMethod]
    public async Task AStoppedRun_WhoseHostIsEnded_StartsNoOther()
    {
        using var external = new HeldExternalHost();
        var target = ServersOf(external).CreateObject("Lab.Thing");
        external.Holds = true;
        using var stop = new CancellationTokenSource();
        var stopped = new RunCalls(external.Host);
        using var ends = stopped.EndsWith(stop.Token);
        var held = CallAsync(stopped, external, target, "Wait");
        await external.Called.Task.WaitAsync(AnswerGuard);
        await stop.CancelAsync();
        external.Clock.PassTheGrace();
        _ = await held.WaitAsync(AnswerGuard);

        using (RunCalls.OnThisThread(stopped))
        {
            _ = ServersOf(external).IsAvailable;
        }

        Assert.IsNull(external.Host.Running);
        _ = ServersOf(external).CreateObject("Lab.Thing");
        Assert.AreEqual(2, external.Host.Running?.Number, "the next call that is not the stopped run's starts the second");
    }

    // the handler is in no call as the run is stopped: the call it makes next is the stopped run's for as long as the handler runs, and the run is not over.
    [TestMethod]
    public async Task AHandlerThatCallsAfterTheStop_IsRefused_AndTheRunWaitsForIt()
    {
        using var external = new HeldExternalHost();
        var target = ServersOf(external).CreateObject("Lab.Thing");
        using var stop = new CancellationTokenSource();
        var stopped = new RunCalls(external.Host);
        var turn = new SessionTurn();

        // left to the collector: a thread that this test leaves behind when it fails can still wait for one.
        var handles = new ManualResetEventSlim();
        var goOn = new ManualResetEventSlim();
        AutomationException? refused = null;
        var (handled, handledFirst) = (false, false);
        void Handle()
        {
            using (turn.Yield())
            {
                handles.Set();
                _ = goOn.Wait(AnswerGuard);
            }

            try
            {
                _ = Invoke(external, target, "Ping");
            }
            catch (AutomationException failure)
            {
                refused = failure;
            }

            Volatile.Write(ref handled, true);
        }

        var raised = Task.CompletedTask;
        await Task.Factory.StartNew(() =>
        {
            turn.Enter();
            using (stopped.EndsWith(stop.Token))
            using (turn.RunsUntil(stop.Token, stopped))
            {
                using (turn.Yield())
                {
                    raised = Task.Factory.StartNew(() => turn.RunEvent(Handle), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    _ = handles.Wait(AnswerGuard);
                    stop.Cancel();
                }

                turn.WaitStarted += goOn.Set;
                turn.WaitForHandlers();
                handledFirst = Volatile.Read(ref handled);
            }

            turn.Exit();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(AnswerGuard);
        goOn.Set();
        await raised.WaitAsync(AnswerGuard);

        Assert.IsTrue(handledFirst, "the run was over before its handler");
        Assert.AreEqual(CallFailed, refused?.HResult);
        Assert.IsFalse(external.PingArrived.Task.IsCompleted, "the call never reached the host");
    }

    // between its calls too, what a handler of a stopped run lets go of is let go of behind the other run's call, which it does not wait for.
    [TestMethod]
    public async Task WhatAHandlerOfAStoppedRunHeld_IsLetGoOf_WithoutWaitingForAnothersCall()
    {
        using var external = new HeldExternalHost();
        var target = ServersOf(external).CreateObject("Lab.Thing");
        var own = ServersOf(external).CreateObject("Lab.Thing");
        external.Holds = true;
        var other = CallAsync(new RunCalls(external.Host), external, target, "Wait");
        await external.Called.Task.WaitAsync(AnswerGuard);

        await Task.Factory.StartNew(() =>
        {
            using var stop = new CancellationTokenSource();
            var stopped = new RunCalls(external.Host);
            var turn = new SessionTurn();
            turn.Enter();
            using (stopped.EndsWith(stop.Token))
            using (turn.RunsUntil(stop.Token, stopped))
            {
                stop.Cancel();
                turn.RunEvent(() => ServersOf(external).Release(own));
            }

            turn.Exit();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(AnswerGuard);

        Assert.IsFalse(other.IsCompleted, "the other run's call goes on");
        external.Let.Set();
        await external.Released.Task.WaitAsync(AnswerGuard);
        Assert.IsNull(await other.WaitAsync(AnswerGuard));
    }

    // what a stopped run held is let go of behind the other run's call, which the stop does not wait for.
    [TestMethod]
    public async Task WhatAStoppedRunHeld_IsLetGoOf_WithoutWaitingForAnothersCall()
    {
        using var external = new HeldExternalHost();
        var target = ServersOf(external).CreateObject("Lab.Thing");
        var own = ServersOf(external).CreateObject("Lab.Thing");
        external.Holds = true;
        var other = CallAsync(new RunCalls(external.Host), external, target, "Wait");
        await external.Called.Task.WaitAsync(AnswerGuard);

        await Task.Run(() =>
        {
            using var lettingGo = RunCalls.LettingGo();
            ServersOf(external).Release(own);
        }).WaitAsync(AnswerGuard);

        Assert.IsFalse(other.IsCompleted);
        Assert.IsFalse(external.Released.Task.IsCompleted, "the host lets go of it in its turn");
        external.Let.Set();
        await external.Released.Task.WaitAsync(AnswerGuard);
        Assert.IsNull(await other.WaitAsync(AnswerGuard));
    }

    private sealed class Handler(Action handle) : IAutomationEventSink
    {
        public void OnEvent(AutomationEvent raised) => handle();
    }
}
