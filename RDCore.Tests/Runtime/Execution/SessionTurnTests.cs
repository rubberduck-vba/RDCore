using RDCore.External.Client;
using RDCore.Runtime.Execution;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Collections.Concurrent;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// Whose turn it is in a session: the program that runs, or an event that something outside the workspace raised. An event is handled when the program can take a call from the
/// server - while it waits for a call of its own, when it yields with <c>DoEvents</c>, when it is over - and never in the middle of a statement.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.8.1.5 DoEvents")]
public sealed class SessionTurnTests
{
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    // a cap on a hang too, for the tests of code that would wait for itself: nothing they wait for takes any time.
    private static readonly TimeSpan Hang = TimeSpan.FromMinutes(1);
    private const int HangCap = 120_000;

    // an event as a server raises it: on a thread of its own, waiting until the session is open to it, and handled then. Waits says when it waits: from then on
    // the session knows of it, which is what a program that pumps needs to have to handle it.
    private static Task Raise(SessionTurn turn, List<string> said, string name, TaskCompletionSource? waits = null)
        => Raise(turn, () => said.Add(name), waits);

    private static Task Raise(SessionTurn turn, Action handle, TaskCompletionSource? waits = null)
        => Task.Run(() =>
        {
            using (turn.Waiting())
            {
                waits?.TrySetResult();

                // as a server's thread waits (ServerEventRouter): it reads the turn until it is open, for no set time, so how long it spins changes nothing
                // but how soon it sees the turn open.
                SpinWait.SpinUntil(() => turn.IsOpenForEvents);
                turn.RunEvent(handle);
            }
        });

    [TestMethod]
    public void Running_IsSaidWhenTheFirstProgramStarts_AndWhenTheLastEnds()
    {
        // what a host of windows holds their messages by: once when a program starts running, once when none runs any more - not for a program run by another.
        var turn = new SessionTurn();
        var said = new List<bool>();
        turn.Running += said.Add;

        turn.Enter();
        Assert.IsTrue(turn.IsRunning);
        using (turn.Yield())
        {
            turn.Enter();
            turn.Exit();
        }

        turn.Exit();

        CollectionAssert.AreEqual(new[] { true, false }, said);
        Assert.IsFalse(turn.IsRunning);
    }

    // a host of windows that stopped between being looked for and being told: what tells it fails, and the turn is given back all the same.
    [TestMethod]
    [DataRow(true, DisplayName = "told the program starts")]
    [DataRow(false, DisplayName = "told the program ended")]
    public async Task WhatIsToldOfRunningFailing_GivesTheTurnBack(bool failing)
    {
        var turn = new SessionTurn();
        void Tell(bool running)
        {
            if (running == failing)
            {
                throw new InvalidOperationException("the host stopped");
            }
        }

        turn.Running += Tell;
        if (failing)
        {
            Assert.ThrowsExactly<InvalidOperationException>(turn.Enter);
        }
        else
        {
            turn.Enter();
            Assert.ThrowsExactly<InvalidOperationException>(turn.Exit);
        }

        turn.Running -= Tell;
        Assert.IsFalse(turn.IsRunning);

        // the next program takes the turn, and gives it back.
        await Task.Run(() =>
        {
            turn.Enter();
            turn.Exit();
        }).WaitAsync(Patience);
    }

    [TestMethod]
    public async Task WhenNothingRuns_AnEventIsHandledAsItArrives()
    {
        var turn = new SessionTurn();
        var said = new List<string>();

        await Raise(turn, said, "click").WaitAsync(Patience);

        CollectionAssert.AreEqual(new[] { "click" }, said);
    }

    [TestMethod]
    public async Task WhileAProgramRuns_AnEventWaits_UntilTheProgramIsOver()
    {
        var turn = new SessionTurn();
        var said = new List<string>();
        turn.Enter();

        var waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var raised = Raise(turn, said, "click", waits);
        await waits.Task.WaitAsync(Patience);
        Assert.IsEmpty(said, "the event waits, and the program is busy: it takes no call");

        turn.Exit();
        await raised.WaitAsync(Patience);

        CollectionAssert.AreEqual(new[] { "click" }, said);
    }

    [TestMethod]
    public async Task WhileAProgramWaitsForACall_AnEventIsHandled_AndTheProgramGoesOnAfter()
    {
        var turn = new SessionTurn();
        var said = new List<string>();
        turn.Enter();

        var raised = Raise(turn, said, "click");
        using (turn.Yield())
        {
            await raised.WaitAsync(Patience);
            said.Add("call returned");
        }

        turn.Exit();

        CollectionAssert.AreEqual(new[] { "click", "call returned" }, said);
    }

    [TestMethod]
    public async Task AProgramThatPumps_HasTheEventsThatWaitedHandled_ThenGoesOn()
    {
        var turn = new SessionTurn();
        var said = new List<string>();
        turn.Enter();

        var waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var raised = Raise(turn, said, "click", waits);

        // the event waits: the program is busy, and takes no call until it says so.
        await waits.Task.WaitAsync(Patience);
        Assert.IsEmpty(said);

        // the test can go on after an await on another thread than the one it entered on.
        turn.RunProgramHere();
        turn.Pump();
        said.Add("pumped");
        turn.Exit();
        await raised.WaitAsync(Patience);

        CollectionAssert.AreEqual(new[] { "click", "pumped" }, said);
    }

    [TestMethod]
    public async Task AnEventsHandlerThatPumps_GoesOn()
        => await Task.Run(async () =>
        {
            var turn = new SessionTurn();
            var said = new List<string>();
            turn.Enter();

            using (turn.Yield())
            {
                await Raise(turn, () =>
                {
                    said.Add("pumps");
                    turn.Pump();
                    said.Add("goes on");
                });
            }

            turn.Exit();

            CollectionAssert.AreEqual(new[] { "pumps", "goes on" }, said);
        }).WaitAsync(Hang);

    // the first to be handled pumps, and the other is handled inside it: its own pump has nothing left to wait for.
    [TestMethod]
    public async Task TwoEventsWhoseHandlersPump_AreBothHandled()
        => await Task.Run(async () =>
        {
            var turn = new SessionTurn();
            var said = new List<string>();
            void Handle()
            {
                said.Add("pumps");
                turn.Pump();
                said.Add("goes on");
            }

            turn.Enter();
            var firstWaits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondWaits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = Raise(turn, Handle, firstWaits);
            var second = Raise(turn, Handle, secondWaits);
            await firstWaits.Task;
            await secondWaits.Task;

            turn.RunProgramHere();
            using (turn.Yield())
            {
                await first;
                await second;
            }

            turn.Exit();

            CollectionAssert.AreEqual(new[] { "pumps", "pumps", "goes on", "goes on" }, said);
        }).WaitAsync(Hang);

    // a handler that waits for a call of its own is not done: the program that pumps goes on after it, and not in the middle of it.
    [TestMethod]
    public async Task AProgramThatPumps_GoesOnOnlyOnceAHandlerThatGaveUpItsTurnIsDone()
        => await Task.Run(async () =>
        {
            var turn = new SessionTurn();
            var said = new List<string>();
            turn.Enter();

            var waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var raised = Raise(turn, () =>
            {
                using (turn.Yield())
                {
                    // the call raises an event of its own, on another thread, and returns once it is handled.
                    var call = new Thread(() => turn.RunEvent(() => said.Add("raised by the handler's call"))) { IsBackground = true };
                    call.Start();
                    call.Join();
                }

                said.Add("done");
            }, waits);
            await waits.Task;

            turn.RunProgramHere();
            turn.Pump();
            said.Add("the program goes on");
            turn.Exit();
            await raised;

            CollectionAssert.AreEqual(new[] { "raised by the handler's call", "done", "the program goes on" }, said);
        }).WaitAsync(Hang);

    // code in a call, with a handler above it that has given its own turn up: at a stop, or for a call. Everything a failed test leaves behind is left to the
    // collector, since a thread can still wait for it.
    private sealed class CallWithAHandlerAbove(SessionTurn turn)
    {
        private readonly ManualResetEventSlim _handlerWaits = new();
        private readonly ManualResetEventSlim _callerWaitsOrWentOn = new();
        private readonly ManualResetEventSlim _handlerGoesOn = new();

        public ConcurrentQueue<string> Said { get; } = new();

        public Thread? Handler { get; private set; }

        // on the thread of the code that calls, which has the turn: the call returns once the handler waits.
        public void Call(bool stopped)
        {
            using (turn.Yield())
            {
                Handler = Started(() => turn.RunEvent(() => Handle(stopped)));
                _handlerWaits.Wait();
                turn.WaitStarted += _callerWaitsOrWentOn.Set;
            }

            Said.Enqueue("caller");
            _callerWaitsOrWentOn.Set();
        }

        public void CallFromAProgram(bool stopped)
        {
            turn.Enter();
            Call(stopped);
            turn.Exit();
        }

        private void Handle(bool stopped)
        {
            var stop = stopped ? turn.Stopped() : null;
            using (turn.Yield())
            {
                _handlerWaits.Set();
                _handlerGoesOn.Wait();
                stop?.Dispose();
            }

            Said.Enqueue("handler");
        }

        // the caller's call has returned, and the caller waits for the handler, or went on.
        public void UntilTheCallerWaitsOrWentOn() => _callerWaitsOrWentOn.Wait();

        public void LetTheHandlerGoOn() => _handlerGoesOn.Set();
    }

    // the activations of all of them are on one call stack: code that went on beneath a handler would take the handler's off it.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(false, false, DisplayName = "a program, beneath a handler in a call")]
    [DataRow(false, true, DisplayName = "a program, beneath a handler at a stop")]
    [DataRow(true, false, DisplayName = "a handler, beneath a handler in a call")]
    [DataRow(true, true, DisplayName = "a handler, beneath a handler at a stop")]
    public async Task CodeWhoseCallReturns_GoesOnOnceTheHandlerAboveItIsDone(bool isAHandler, bool stopped)
    {
        var turn = new SessionTurn();
        var call = new CallWithAHandlerAbove(turn);

        await Task.Run(() =>
        {
            var calling = isAHandler ? Started(() => turn.RunEvent(() => call.Call(stopped))) : Started(() => call.CallFromAProgram(stopped));
            call.UntilTheCallerWaitsOrWentOn();
            call.LetTheHandlerGoOn();
            call.Handler!.Join();
            calling.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "handler", "caller" }, call.Said);
    }

    // a handler above, or a debugger that reads a form at its stop, can need a call of the very thread that waits for the handler.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(false, DisplayName = "asked by the handler, of the windows' thread")]
    [DataRow(true, DisplayName = "asked beside the handler's stop, of the windows' thread")]
    public async Task AThreadThatWaitsForAHandlerAboveIt_MakesTheCallsItIsAskedFor(bool besideAStop)
    {
        var turn = new SessionTurn();
        var call = new CallWithAHandlerAbove(turn);

        await Task.Run(() =>
        {
            var asked = new AskedThread();
            var calling = asked.Run(() => call.CallFromAProgram(besideAStop));
            call.UntilTheCallerWaitsOrWentOn();
            if (besideAStop)
            {
                using (turn.Alongside())
                using (turn.Yield())
                {
                    asked.Ask(() => call.Said.Enqueue("asked"));
                }
            }
            else
            {
                asked.Ask(() => call.Said.Enqueue("asked"));
            }

            call.LetTheHandlerGoOn();
            calling.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "asked", "handler", "caller" }, call.Said);
    }

    // the thread of an event is the one its objects are called on: it is served while its handler waits for another above it.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task AHandlerThatWaitsForAnotherAboveIt_ServesItsThread()
    {
        var turn = new SessionTurn();
        var call = new CallWithAHandlerAbove(turn);
        var served = new ManualResetEventSlim();

        await Task.Run(() =>
        {
            var calling = Started(() => turn.RunEvent(() => call.Call(stopped: false), _ =>
            {
                served.Set();
                Thread.Yield();
            }));
            served.Wait();
            call.LetTheHandlerGoOn();
            calling.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "handler", "caller" }, call.Said);
    }

    /// <summary>
    /// What ends a program that waits for a handler.
    /// </summary>
    public enum Ending
    {
        Cancelled,
        FailedHandler,
        EndStatement,
    }

    // the handler can be in a call that never returns, or show a form that the program hides only as it ends: it can't be waited for.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(Ending.Cancelled)]
    [DataRow(Ending.FailedHandler)]
    [DataRow(Ending.EndStatement)]
    public async Task AProgramThatIsEnded_DoesNotWaitForAHandlerInACall(Ending ending)
    {
        var halt = new SessionHalt();
        var turn = new SessionTurn(halt);
        var call = new CallWithAHandlerAbove(turn);
        using var end = new CancellationTokenSource();

        await Task.Run(() =>
        {
            using var running = turn.RunsUntil(end.Token);
            var calling = Started(() => call.CallFromAProgram(stopped: false));
            call.UntilTheCallerWaitsOrWentOn();
            switch (ending)
            {
                case Ending.Cancelled:
                    end.Cancel();
                    break;
                case Ending.FailedHandler:
                    turn.EndTheProgram();
                    break;
                default:
                    Started(() => turn.RunEvent(() => halt.Request(RuntimeHaltKind.End))).Join();
                    break;
            }

            calling.Join();
            call.LetTheHandlerGoOn();
            call.Handler!.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "caller", "handler" }, call.Said);
    }

    // the debugger is told where the program waits, and lets the handler there go first.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task AProgramThatIsEnded_StillWaitsForAHandlerAtAStop()
    {
        var turn = new SessionTurn();
        var call = new CallWithAHandlerAbove(turn);
        using var end = new CancellationTokenSource();

        await Task.Run(() =>
        {
            using var running = turn.RunsUntil(end.Token);
            var calling = Started(() => call.CallFromAProgram(stopped: true));
            call.UntilTheCallerWaitsOrWentOn();
            end.Cancel();
            UntilItWaitsOrIsOver(calling);
            call.LetTheHandlerGoOn();
            call.Handler!.Join();
            calling.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "handler", "caller" }, call.Said);
    }

    // the handler has the turn first once its stop is over, and can be in a call that never returns after that.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(false, DisplayName = "the handler gave its turn up at the stop")]
    [DataRow(true, DisplayName = "the handler kept its turn at the stop")]
    public async Task AProgramThatIsEnded_GoesOnBeneathAHandler_OnceItsStopIsOver(bool keepsTheTurn)
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();
        using var end = new CancellationTokenSource();

        await Task.Run(() =>
        {
            var handlerWaits = new ManualResetEventSlim();
            var handlerStops = new ManualResetEventSlim();
            var programIsOver = new ManualResetEventSlim();
            using var running = turn.RunsUntil(end.Token);
            void Handle()
            {
                using (turn.Yield())
                {
                    handlerWaits.Set();
                    handlerStops.Wait();
                }

                var stop = turn.Stopped();
                using (keepsTheTurn ? null : turn.Yield())
                {
                    end.Cancel();
                    stop.Dispose();
                }

                said.Enqueue("handler");
                using (turn.Yield())
                {
                    programIsOver.Wait();
                }
            }

            Thread? handler = null;
            var asked = new AskedThread();
            var program = asked.Run(() =>
            {
                turn.Enter();
                using (turn.Yield())
                {
                    handler = Started(() => turn.RunEvent(Handle));
                    handlerWaits.Wait();
                }

                said.Enqueue("program");
                turn.Exit();
                programIsOver.Set();
            });
            asked.Waits.Wait();
            handlerStops.Set();
            program.Join();
            handler!.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "handler", "program" }, said);
    }

    // a program can run inside another, with an end of its own: the outer one's, which came meanwhile, is seen once the inner one is over.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task AProgramEndedWhileAnotherRuns_DoesNotWaitForAHandlerInACall_OnceTheOtherIsOver()
    {
        var turn = new SessionTurn();
        var call = new CallWithAHandlerAbove(turn);
        using var end = new CancellationTokenSource();

        await Task.Run(() =>
        {
            using var running = turn.RunsUntil(end.Token);
            var calling = Started(() => call.CallFromAProgram(stopped: false));
            call.UntilTheCallerWaitsOrWentOn();
            using (turn.RunsUntil(CancellationToken.None))
            {
                end.Cancel();
            }

            calling.Join();
            call.LetTheHandlerGoOn();
            call.Handler!.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "caller", "handler" }, call.Said);
    }

    // an error of a handler ended the outer program, and the one that runs inside it is not over for that.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task AProgramInsideOneThatIsOver_WaitsForItsOwnHandler()
    {
        var turn = new SessionTurn();
        var call = new CallWithAHandlerAbove(turn);

        await Task.Run(() =>
        {
            using var outer = turn.RunsUntil(CancellationToken.None);
            turn.EndTheProgram();
            using var inner = turn.RunsUntil(CancellationToken.None);
            var calling = Started(() => call.CallFromAProgram(stopped: false));
            call.UntilTheCallerWaitsOrWentOn();
            call.LetTheHandlerGoOn();
            call.Handler!.Join();
            calling.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "handler", "caller" }, call.Said);
    }

    // between the end of the handler above and the program's turn, another event can take the turn.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task AProgramThatWaitedForAHandler_WaitsForTheOneThatBeganSinceToo()
    {
        var turn = new SessionTurn();
        var call = new CallWithAHandlerAbove(turn);

        await Task.Run(() =>
        {
            var asked = new AskedThread();
            var secondWaits = new ManualResetEventSlim();
            var secondGoesOn = new ManualResetEventSlim();
            var waitsAgainOrWentOn = new ManualResetEventSlim();
            Thread? second = null;
            var calling = asked.Run(() =>
            {
                call.CallFromAProgram(stopped: false);
                waitsAgainOrWentOn.Set();
            });
            call.UntilTheCallerWaitsOrWentOn();
            asked.Woken = () =>
            {
                second = Started(() => turn.RunEvent(() =>
                {
                    using (turn.Yield())
                    {
                        secondWaits.Set();
                        secondGoesOn.Wait();
                    }

                    call.Said.Enqueue("second handler");
                }));
                secondWaits.Wait();
                turn.WaitStarted += waitsAgainOrWentOn.Set;
            };
            call.LetTheHandlerGoOn();
            waitsAgainOrWentOn.Wait();
            secondGoesOn.Set();
            calling.Join();
            second!.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "handler", "second handler", "caller" }, call.Said);
    }

    // whichever is first, nothing is left waiting: a lock-up is what fails this test.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(false, DisplayName = "a handler in a call")]
    [DataRow(true, DisplayName = "a handler at a stop")]
    public async Task AProgramEndedAsItsHandlerGoesOn_IsOver_AndTheTurnIsFree(bool stopped)
        => await Task.Run(() =>
        {
            for (var round = 0; round < 50; round++)
            {
                var halt = new SessionHalt();
                var turn = new SessionTurn(halt);
                var call = new CallWithAHandlerAbove(turn);
                using var end = new CancellationTokenSource();
                using var running = turn.RunsUntil(end.Token);
                using var together = new Barrier(3);
                var calling = Started(() => call.CallFromAProgram(stopped));
                call.UntilTheCallerWaitsOrWentOn();
                Thread[] all =
                [
                    Started(() => { together.SignalAndWait(); end.Cancel(); }),
                    Started(() => { together.SignalAndWait(); halt.Request(RuntimeHaltKind.End); turn.EndTheProgram(); }),
                    Started(() => { together.SignalAndWait(); call.LetTheHandlerGoOn(); }),
                ];
                foreach (var thread in all)
                {
                    thread.Join();
                }

                calling.Join();
                call.Handler!.Join();
                Assert.HasCount(2, call.Said);
                Assert.IsTrue(turn.IsOpenForEvents);
                turn.Enter();
                turn.Exit();
            }
        }).WaitAsync(Hang);

    // code whose program is stopped goes on beneath a handler in a call, but only to the program's end: the session is the handler's until it is done.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(true, DisplayName = "the program was stopped")]
    [DataRow(false, DisplayName = "the program ended itself")]
    public async Task TheEndOfAProgram_WaitsForAHandlerInACall(bool stopped)
    {
        var halt = new SessionHalt();
        var turn = new SessionTurn(halt);
        var said = new ConcurrentQueue<string>();
        using var end = new CancellationTokenSource();
        var interrupted = false;

        await Task.Run(() =>
        {
            // left to the collector: a thread that this test leaves behind when it fails can still wait for one.
            var inCall = new ManualResetEventSlim();
            var returns = new ManualResetEventSlim();
            Thread? handler = null;
            var program = Started(() =>
            {
                using var running = turn.RunsUntil(end.Token);
                turn.Enter();
                using (turn.Yield())
                {
                    handler = Started(() => turn.RunEvent(() =>
                    {
                        using (turn.Yield())
                        {
                            inCall.Set();
                            returns.Wait();
                        }

                        said.Enqueue("handler");
                    }));
                    inCall.Wait();
                    if (stopped)
                    {
                        end.Cancel();
                    }
                    else
                    {
                        halt.Request(RuntimeHaltKind.End);
                    }
                }

                turn.WaitStarted += returns.Set;
                turn.WaitForHandlers();
                said.Enqueue("over");
                interrupted = turn.StoppedAHandler;
                turn.Exit();
            });
            program.Join();
            returns.Set();
            handler!.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "handler", "over" }, said);
        Assert.AreEqual(stopped, interrupted, "only a stop interrupts a handler");
    }

    // an event that comes as the program goes to its end is the program's, and waits for the turn that the program has.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task TheEndOfAProgram_WaitsForAnEventThatWaitsForItsTurn()
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            var asked = new AskedThread();
            turn.Enter();
            var raising = asked.Run(() => turn.RunEvent(() => said.Enqueue("handler")));
            asked.Waits.Wait();
            turn.WaitForHandlers();
            said.Enqueue("over");
            turn.Exit();
            raising.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "handler", "over" }, said);
    }

    /// <summary>
    /// When a program is stopped, for one of its handlers.
    /// </summary>
    public enum StopComes
    {
        BeforeTheEvent,
        DuringTheHandler,
        AfterTheHandler,
    }

    // hiding the forms of a program that is stopped raises events too: none of them is what the stop interrupted.
    [TestMethod]
    [DataRow(StopComes.BeforeTheEvent, false)]
    [DataRow(StopComes.DuringTheHandler, true)]
    [DataRow(StopComes.AfterTheHandler, false)]
    public void AStop_InterruptsAHandler_OnlyWhenItIsInProgress(StopComes when, bool interrupts)
    {
        var turn = new SessionTurn();
        using var end = new CancellationTokenSource();
        void StopWhen(StopComes now)
        {
            if (now == when)
            {
                end.Cancel();
            }
        }

        bool interrupted;
        turn.Enter();
        using (turn.RunsUntil(end.Token))
        {
            StopWhen(StopComes.BeforeTheEvent);
            turn.RunEvent(() => StopWhen(StopComes.DuringTheHandler));
            StopWhen(StopComes.AfterTheHandler);
            interrupted = turn.StoppedAHandler;
        }

        Assert.AreEqual(interrupts, interrupted);
        Assert.IsFalse(turn.StoppedAHandler, "the next program was not stopped");
        turn.Exit();
    }

    // a click handler shows a modal form, and a statement typed meanwhile calls DoEvents: the handler is not the statement's to wait for.
    [TestMethod]
    public async Task AProgramThatPumps_DoesNotWaitForAHandlerOfBeforeItStarted()
        => await Task.Run(async () =>
        {
            var turn = new SessionTurn();
            var said = new List<string>();
            using var inCall = new ManualResetEventSlim();
            using var returns = new ManualResetEventSlim();
            var raised = Raise(turn, () =>
            {
                using (turn.Yield())
                {
                    inCall.Set();
                    returns.Wait();
                }

                said.Add("done");
            });
            inCall.Wait();

            turn.Enter();
            turn.Pump();
            said.Add("the program goes on");
            turn.Exit();
            returns.Set();
            await raised;

            CollectionAssert.AreEqual(new[] { "the program goes on", "done" }, said);
        }).WaitAsync(Hang);

    // the handler of before the program is done during a call of the program: the event that waits next is not taken for it.
    [TestMethod]
    public async Task AProgramThatPumps_HandlesAnEvent_AfterAHandlerOfBeforeItStartedIsDone()
    {
        var turn = new SessionTurn();
        var said = new List<string>();

        await Task.Run(() =>
        {
            using var inCall = new ManualResetEventSlim();
            using var returns = new ManualResetEventSlim();
            using var waits = new ManualResetEventSlim();
            var before = Started(() =>
            {
                using (turn.Waiting())
                {
                    turn.RunEvent(() =>
                    {
                        using (turn.Yield())
                        {
                            inCall.Set();
                            returns.Wait();
                        }

                        said.Add("done");
                    });
                }
            });
            inCall.Wait();

            turn.Enter();
            using (turn.Yield())
            {
                returns.Set();
                before.Join();
            }

            var second = Started(() =>
            {
                using (turn.Waiting())
                {
                    waits.Set();
                    turn.RunEvent(() => said.Add("second"));
                }
            });
            waits.Wait();
            turn.Pump();
            said.Add("the program goes on");
            turn.Exit();
            second.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "done", "second", "the program goes on" }, said);
    }

    [TestMethod]
    public void AProgramThatIsNotInItsTurn_HasNothingToYield_AndNothingToPump()
    {
        var turn = new SessionTurn();

        using (turn.Yield())
        {
            turn.Pump();
        }

        Assert.IsTrue(turn.IsOpenForEvents);
    }

    [TestMethod]
    public void AnEventHandledWhenNothingRuns_PrintsWhereTheHostSays()
    {
        var turn = new SessionTurn();
        var scopes = new List<string>();
        turn.EventScope = () =>
        {
            scopes.Add("opened");
            return new Closing(() => scopes.Add("closed"));
        };

        turn.RunEvent(() => scopes.Add("handled"));
        turn.Enter();
        using (turn.Yield())
        {
            turn.RunEvent(() => scopes.Add("handled while a program runs"));
        }

        turn.Exit();

        CollectionAssert.AreEqual(new[] { "opened", "handled", "closed", "handled while a program runs" }, scopes, "a program prints where it prints");
    }

    // what runs on a thread of its own, which a test that hangs leaves behind.
    private static Thread Started(Action run)
    {
        var thread = new Thread(() => run()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    // an event raised on another thread either waits for the turn, which blocks the thread, or was handled, and the thread is over.
    private static void UntilItWaitsOrIsOver(Thread raising)
        => SpinWait.SpinUntil(() => !raising.IsAlive || (raising.ThreadState & ThreadState.WaitSleepJoin) != 0);

    // a handler calls a native function that dispatches its thread's messages, and one of them raises an event: the turn is the thread's own.
    [TestMethod]
    [DataRow(true, false, "program", DisplayName = "while a program runs, a synchronous event")]
    [DataRow(true, true, "program", DisplayName = "while a program runs, an event no call raised")]
    [DataRow(false, false, "session", DisplayName = "with no program running, a synchronous event")]
    [DataRow(false, true, "session", DisplayName = "with no program running, an event no call raised")]
    public async Task AnEventRaisedByTheThreadThatHandlesAnother_IsHandledInsideIt(bool programRuns, bool asynchronous, string whose)
    {
        var turn = new SessionTurn();
        var said = new List<string>();
        string Whose() => turn.RunsAnEventOfTheProgram ? "program" : turn.RunsAnEventOfTheSession ? "session" : "nobody";
        void Nested()
        {
            if (!asynchronous)
            {
                turn.RunEvent(() => said.Add($"second: {Whose()}"));
                return;
            }

            using (turn.Waiting())
            {
                SpinWait.SpinUntil(() => turn.IsOpenForEvents);
                turn.RunEvent(() => said.Add($"second: {Whose()}"));
            }
        }

        void Handle() => turn.RunEvent(() =>
        {
            said.Add($"first: {Whose()}");
            Nested();
            said.Add($"back: {Whose()}");
        });

        await Task.Run(() =>
        {
            if (!programRuns)
            {
                Handle();
                return;
            }

            turn.Enter();
            using (turn.Yield())
            {
                Handle();
            }

            turn.Exit();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { $"first: {whose}", $"second: {whose}", $"back: {whose}" }, said);
    }

    [TestMethod]
    public async Task ANestedHandlerThatGivesUpTheTurn_LeavesItToTheHandlerItIsIn()
    {
        var turn = new SessionTurn();
        var said = new List<string>();

        await Task.Run(() =>
        {
            Thread? later = null;
            turn.RunEvent(() =>
            {
                turn.RunEvent(() =>
                {
                    using (turn.Yield())
                    {
                        Started(() => turn.RunEvent(() => said.Add("meanwhile"))).Join();
                    }

                    said.Add("nested");
                });

                later = Started(() => turn.RunEvent(() => said.Add("later")));
                UntilItWaitsOrIsOver(later);
                said.Add("outer");
            });
            later!.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "meanwhile", "nested", "outer", "later" }, said);
    }

    // two handlers: one waits at a stop with its turn given up, and the other waited for that turn as the stop began. It begins once the first is done, and raises
    // an event inside itself. "settled" is set either way, by the handler if it runs and by the serve of its event if that waits for the stop,
    // so the order is forced.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task AnEventThatWaitedForTheTurnAsAStopBegan_WaitsForTheStop()
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            ManualResetEventSlim settled = new();
            Thread? other = null;
            turn.RunEvent(() =>
            {
                var asked = new AskedThread();
                other = asked.Run(() => turn.RunEvent(() =>
                {
                    turn.RunEvent(() => said.Enqueue("nested"));
                    said.Enqueue("outer");
                    settled.Set();
                }, _ => settled.Set()));
                asked.Waits.Wait();
                var stop = turn.Stopped();
                using (turn.Yield())
                {
                    settled.Wait();
                    stop.Dispose();
                }

                said.Enqueue("resumed");
            });
            other!.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "resumed", "nested", "outer" }, said);
    }

    // the call of a watch raised an event, and returned while the handler of that was in a call of its own. The program is resumed, and then that call raises an
    // event: the stopped handler is beneath, and can't go on before both are done.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task AHandlerThatIsResumed_WaitsForTheOneThatBeganBesideItsStop_WhoseCallRaisesAnEvent()
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            ManualResetEventSlim calls = new(), isResumed = new(), returns = new();
            var program = Started(() =>
            {
                turn.Enter();
                using (turn.Yield())
                {
                    returns.Wait();
                }

                turn.Exit();
            });
            SpinWait.SpinUntil(() => turn.IsRunning && turn.IsOpenForEvents);

            Thread? above = null;
            var stopped = Started(() => turn.RunEvent(() =>
            {
                var stop = turn.Stopped();
                using (turn.Yield())
                {
                    Started(() =>
                    {
                        using (turn.Alongside())
                        using (turn.Yield())
                        {
                            above = Started(() => turn.RunEvent(() =>
                            {
                                using (turn.Yield())
                                {
                                    calls.Set();
                                    isResumed.Wait();
                                    Started(() => turn.RunEvent(() => said.Enqueue("raised"))).Join();
                                }

                                said.Enqueue("above");
                            }));
                            calls.Wait();
                        }
                    }).Join();
                    stop.Dispose();
                    isResumed.Set();
                }

                said.Enqueue("stopped");
            }));
            stopped.Join();
            above!.Join();
            returns.Set();
            program.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "raised", "above", "stopped" }, said);
    }

    // an event is handled on the thread of a stopped handler as it is resumed, and its call returns with no handler above it: the stopped handler still goes on
    // before the event that waited. "settled" is set either way, by that event if it runs and by its serve if it waits: the second look after "asks" is a new one.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task AnEventOnTheThreadOfAHandlerThatIsResumed_WhoseCallReturns_LetsNoneGoBeforeTheHandler()
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            ManualResetEventSlim arrived = new(), asks = new(), settled = new();
            var looks = 0;
            Thread? waiting = null;
            turn.RunEvent(() =>
            {
                var stop = turn.Stopped();
                using (turn.Yield())
                {
                    waiting = Started(() => turn.RunEvent(() =>
                    {
                        said.Enqueue("waited");
                        settled.Set();
                    }, _ =>
                    {
                        arrived.Set();
                        if (asks.IsSet && ++looks == 2)
                        {
                            settled.Set();
                        }
                    }));
                    arrived.Wait();
                    stop.Dispose();
                    turn.RunEvent(() =>
                    {
                        using (turn.Yield())
                        {
                        }

                        asks.Set();
                        using (turn.Yield())
                        {
                            settled.Wait();
                        }

                        said.Enqueue("on its thread");
                    });
                }

                said.Enqueue("resumed");
            });
            waiting!.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "on its thread", "resumed", "waited" }, said);
    }

    // the program stopped while an event waited for the turn, which code beside the stop gives up for a call. That call raises an event of its own, which is
    // handled before the call returns.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(false, DisplayName = "the event came before the stop")]
    [DataRow(true, DisplayName = "the event waited for an earlier stop too")]
    public async Task CodeBesideAStop_WhoseCallRaisesAnEvent_GoesOn_WhileAnEventWaits(bool waitedBefore)
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            ManualResetEventSlim settled = new(), evaluated = new();
            var asked = new AskedThread();
            Thread queued;
            turn.Enter();
            using (waitedBefore ? turn.Stopped() : null)
            {
                queued = asked.Run(() => turn.RunEvent(() =>
                {
                    using (turn.Yield())
                    {
                        settled.Set();
                        evaluated.Wait();
                    }

                    said.Enqueue("queued");
                }, _ => settled.Set()));
                if (waitedBefore)
                {
                    settled.Wait();
                }
            }

            // the event waits for the turn, and for no stop any more.
            asked.Waits.Wait();
            settled.Reset();
            using (turn.Stopped())
            {
                Started(() =>
                {
                    using (turn.Alongside())
                    {
                        using (turn.Yield())
                        {
                            settled.Wait();
                            Started(() => turn.RunEvent(() => said.Enqueue("raised"))).Join();
                        }

                        said.Enqueue("beside the stop");
                    }
                }).Join();
            }

            evaluated.Set();
            using (turn.Yield())
            {
                queued.Join();
            }

            turn.Exit();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "raised", "beside the stop", "queued" }, said);
    }

    // a handler of the session is in a call as a program starts, and the call returns while the program waits at a stop: nothing began above the handler, and it is
    // the stop that it waits for.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task AHandlerOfBeforeTheProgram_WhoseCallReturnsAtAStop_WaitsForTheStop()
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            ManualResetEventSlim calls = new(), returns = new(), waitsOrWentOn = new();
            var handler = Started(() => turn.RunEvent(() =>
            {
                using (turn.Yield())
                {
                    calls.Set();
                    returns.Wait();
                }

                said.Enqueue("handler");
                waitsOrWentOn.Set();
            }));
            calls.Wait();
            turn.Enter();
            turn.WaitStarted += waitsOrWentOn.Set;
            using (turn.Stopped())
            {
                returns.Set();
                Started(() =>
                {
                    using (turn.Alongside())
                    {
                        using (turn.Yield())
                        {
                            waitsOrWentOn.Wait();
                        }

                        said.Enqueue("beside the stop");
                    }
                }).Join();
            }

            said.Enqueue("program");
            using (turn.Yield())
            {
                handler.Join();
            }

            turn.Exit();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "beside the stop", "program", "handler" }, said);
    }

    // DoEvents beside a stop: an event that no call raised waits until the stop is over, so there is nothing to wait for.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(false, DisplayName = "the code itself")]
    [DataRow(true, DisplayName = "the handler of an event its call raises")]
    public async Task CodeBesideAStop_ThatPumps_GoesOn_WhileAnEventWaits(bool inAHandler)
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            ManualResetEventSlim waits = new();
            turn.Enter();
            var raised = Started(() =>
            {
                using (turn.Waiting())
                {
                    waits.Set();
                    SpinWait.SpinUntil(() => turn.IsOpenForEvents);
                    turn.RunEvent(() => said.Enqueue("event"));
                }
            });
            waits.Wait();
            using (turn.Stopped())
            {
                Started(() =>
                {
                    using (turn.Alongside())
                    {
                        if (inAHandler)
                        {
                            using (turn.Yield())
                            {
                                Started(() => turn.RunEvent(turn.Pump)).Join();
                            }
                        }
                        else
                        {
                            turn.Pump();
                        }

                        said.Enqueue("beside the stop");
                    }
                }).Join();
            }

            turn.Pump();
            said.Enqueue("program");
            turn.Exit();
            raised.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "beside the stop", "event", "program" }, said);
    }

    // the call of a watch raised an event whose handler is in a call that doesn't return, and the handler of another event ran an End.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task CodeBesideAStop_ThatEndsTheProgram_DoesNotWaitForAHandlerInACall()
    {
        var halt = new SessionHalt();
        var turn = new SessionTurn(halt);
        var call = new CallWithAHandlerAbove(turn);

        await Task.Run(() =>
        {
            turn.Enter();
            using (turn.Stopped())
            {
                var calling = Started(() =>
                {
                    using (turn.Alongside())
                    {
                        call.Call(stopped: false);
                    }
                });
                call.UntilTheCallerWaitsOrWentOn();
                Started(() => turn.RunEvent(() => halt.Request(RuntimeHaltKind.End))).Join();
                calling.Join();
            }

            using (turn.Yield())
            {
                call.LetTheHandlerGoOn();
                call.Handler!.Join();
            }

            turn.Exit();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "caller", "handler" }, call.Said);
    }

    // a thread that serves its calls while its event waits for the stop can be given another event there, which is handled first.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task TwoEventsOfOneThread_ThatWaitForAStop_AreBothHandled()
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            ManualResetEventSlim bothWait = new();
            Thread? raised = null;
            turn.RunEvent(() =>
            {
                var stop = turn.Stopped();
                using (turn.Yield())
                {
                    var isFirst = true;
                    raised = Started(() => turn.RunEvent(() => said.Enqueue("first"), _ =>
                    {
                        if (isFirst)
                        {
                            isFirst = false;
                            turn.RunEvent(() => said.Enqueue("second, inside the wait of the first"), _ => bothWait.Set());
                        }
                    }));
                    bothWait.Wait();
                    stop.Dispose();
                }

                said.Enqueue("stopped");
            });
            raised!.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "stopped", "second, inside the wait of the first", "first" }, said);
    }

    // the stop is over, and two events that waited for it haven't begun yet when a third is raised on the thread of the second. It waited for nothing, so it is
    // handled at once, and the first two still begin in the order they came.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task AnEventRaisedAfterAStop_OnTheThreadOfOneThatWaitedForIt_LeavesItItsPlace()
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            ManualResetEventSlim firstWaits = new(), firstLooksAgain = new(), secondWaits = new(), stopIsOver = new(), thirdIsDone = new();
            Thread first, second;
            turn.Enter();
            using (turn.Stopped())
            {
                first = Started(() => turn.RunEvent(() => said.Enqueue("first"), _ =>
                {
                    firstWaits.Set();
                    firstLooksAgain.Wait();
                }));
                firstWaits.Wait();
                second = Started(() => turn.RunEvent(() => said.Enqueue("second"), _ =>
                {
                    secondWaits.Set();
                    if (stopIsOver.IsSet && !thirdIsDone.IsSet)
                    {
                        turn.RunEvent(() => said.Enqueue("third"));
                        thirdIsDone.Set();
                    }

                    Thread.Yield();
                }));
                secondWaits.Wait();
            }

            stopIsOver.Set();
            using (turn.Yield())
            {
                thirdIsDone.Wait();
                firstLooksAgain.Set();
                first.Join();
                second.Join();
            }

            turn.Exit();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "third", "first", "second" }, said);
    }

    // only code beside the stop does: a program whose call returns meanwhile still waits for the handlers above it, one in a call and one at the stop.
    [TestMethod]
    [Timeout(HangCap)]
    public async Task AProgramBeneathAHandlerInACall_StillWaits_WhileAnEventWaitsForAStop()
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            ManualResetEventSlim calls = new(), stops = new(), held = new(), waitsOrWentOn = new(), resumes = new(), returns = new();
            Thread? handler = null, stopped = null, raised = null;
            var program = Started(() =>
            {
                turn.Enter();
                using (turn.Yield())
                {
                    handler = Started(() => turn.RunEvent(() =>
                    {
                        using (turn.Yield())
                        {
                            calls.Set();
                            returns.Wait();
                        }

                        said.Enqueue("handler");
                    }));
                    calls.Wait();
                    stopped = Started(() => turn.RunEvent(() =>
                    {
                        var stop = turn.Stopped();
                        using (turn.Yield())
                        {
                            stops.Set();
                            resumes.Wait();
                            stop.Dispose();
                        }

                        said.Enqueue("stopped");
                    }));
                    stops.Wait();

                    // an event serves its thread once it waits for the stop.
                    raised = Started(() => turn.RunEvent(() => said.Enqueue("raised"), _ => held.Set()));
                    held.Wait();
                    turn.WaitStarted += waitsOrWentOn.Set;
                }

                said.Enqueue("program");
                waitsOrWentOn.Set();
                turn.Exit();
            });
            waitsOrWentOn.Wait();
            resumes.Set();
            stopped!.Join();
            raised!.Join();
            returns.Set();
            handler!.Join();
            program.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "stopped", "raised", "handler", "program" }, said);
    }

    // the event waited for a first stop, and its handler is in a call, or its call returned, as another handler stops: what a call above it raises waits for that
    // stop, and for no more.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(false, DisplayName = "its own call raises it")]
    [DataRow(true, DisplayName = "its call returned, and the call of a handler above it raises it")]
    public async Task AnEventThatWaitedForAStop_IsDone_ThoughACallAboveItRaisesOneThatWaitsForAnother(bool aboveAHandler)
    {
        var turn = new SessionTurn();
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            ManualResetEventSlim returns = new();
            var program = Started(() =>
            {
                turn.Enter();
                using (turn.Yield())
                {
                    returns.Wait();
                }

                turn.Exit();
            });
            SpinWait.SpinUntil(() => turn.IsRunning && turn.IsOpenForEvents);

            // an event serves its thread once it waits for the stop, which is then over.
            Thread StopUntilOneWaits(string name, Action raise)
            {
                ManualResetEventSlim held = new();
                Thread? raised = null;
                turn.RunEvent(() =>
                {
                    var stop = turn.Stopped();
                    using (turn.Yield())
                    {
                        raised = Started(() => turn.RunEvent(raise, _ => held.Set()));
                        held.Wait();
                        stop.Dispose();
                    }

                    said.Enqueue(name);
                });
                return raised!;
            }

            var waited = StopUntilOneWaits("first stop", () =>
            {
                void Calls() => StopUntilOneWaits("second stop", () => said.Enqueue("raised by a call")).Join();
                using (turn.Yield())
                {
                    if (aboveAHandler)
                    {
                        ManualResetEventSlim calls = new(), waits = new();
                        _ = Started(() => turn.RunEvent(() =>
                        {
                            using (turn.Yield())
                            {
                                calls.Set();
                                waits.Wait();
                                Calls();
                            }
                        }));
                        calls.Wait();
                        turn.WaitStarted += waits.Set;
                    }
                    else
                    {
                        Calls();
                    }
                }

                said.Enqueue("waited");
            });
            waited.Join();
            returns.Set();
            program.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "first stop", "second stop", "raised by a call", "waited" }, said);
    }

    public enum FirstHandler
    {
        Ends,
        Fails,
        EndsTheProgram,
        FailsBeforeItsHandler,
        Calls,
    }

    // each begins once the one before it began, whatever becomes of that one, and has the turn to itself. One that waits for a later stop is let go as well, so
    // each let the next go once, and no more.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(FirstHandler.Ends)]
    [DataRow(FirstHandler.Fails)]
    [DataRow(FirstHandler.EndsTheProgram)]
    [DataRow(FirstHandler.FailsBeforeItsHandler)]
    [DataRow(FirstHandler.Calls)]
    public async Task TheEventsThatWaitedForAStop_BeginInTheOrderTheyCame(FirstHandler first)
    {
        var halt = new SessionHalt();
        var turn = new SessionTurn(halt);
        var said = new ConcurrentQueue<string>();

        await Task.Run(() =>
        {
            ManualResetEventSlim returns = new(), lastIsDone = new();
            var running = 0;
            var together = 0;
            void Runs(string what)
            {
                _ = Interlocked.Exchange(ref together, Math.Max(together, Interlocked.Increment(ref running)));
                said.Enqueue(what);
                Thread.SpinWait(20_000);
                _ = Interlocked.Decrement(ref running);
            }

            // only an event of the session has a scope, which can fail before the handler begins.
            var programRuns = first is not FirstHandler.FailsBeforeItsHandler;
            var program = Started(() =>
            {
                if (programRuns)
                {
                    turn.Enter();
                    using (turn.Yield())
                    {
                        returns.Wait();
                    }

                    turn.Exit();
                }
            });
            SpinWait.SpinUntil(() => turn.IsRunning == programRuns && turn.IsOpenForEvents);

            void HandleTheFirst()
            {
                Runs("1");
                switch (first)
                {
                    case FirstHandler.Fails:
                        throw new InvalidOperationException();
                    case FirstHandler.EndsTheProgram:
                        halt.Request(RuntimeHaltKind.End);
                        break;
                    case FirstHandler.Calls:
                        using (turn.Yield())
                        {
                            lastIsDone.Wait();
                        }

                        Runs("1 goes on");
                        break;
                }
            }

            var fails = first is FirstHandler.FailsBeforeItsHandler;
            turn.EventScope = () => new Closing(() => { });
            Thread[] StopWhileTheyCome(params Action[] handlers)
            {
                var raised = new Thread[handlers.Length];
                turn.RunEvent(() =>
                {
                    var stop = turn.Stopped();
                    using (turn.Yield())
                    {
                        for (var i = 0; i < handlers.Length; i++)
                        {
                            var handle = handlers[i];
                            ManualResetEventSlim held = new();
                            raised[i] = Started(() =>
                            {
                                try
                                {
                                    turn.RunEvent(handle, _ => held.Set());
                                }
                                catch (InvalidOperationException)
                                {
                                    // the first one's, of a row where it fails.
                                }
                            });
                            held.Wait();
                        }

                        turn.EventScope = () => Interlocked.Exchange(ref fails, false) ? throw new InvalidOperationException() : new Closing(() => { });
                        stop.Dispose();
                    }

                    Runs("stop");
                });
                return raised;
            }

            foreach (var raised in StopWhileTheyCome(HandleTheFirst, () => Runs("2"), () => { Runs("3"); lastIsDone.Set(); }))
            {
                raised.Join();
            }

            StopWhileTheyCome(() => Runs("4"))[0].Join();
            returns.Set();
            program.Join();
            Assert.AreEqual(1, together, "handlers that ran at the same moment");
        }).WaitAsync(Hang);

        string[] begun = first is FirstHandler.FailsBeforeItsHandler ? ["2", "3"] : first is FirstHandler.Calls ? ["1", "2", "3", "1 goes on"] : ["1", "2", "3"];
        CollectionAssert.AreEqual(new[] { "stop" }.Concat(begun).Concat(["stop", "4"]).ToArray(), said);
    }

    // a debugger reads an object while a handler waits at a stop with the turn kept: the handler's thread has the turn again once the stop is over.
    [TestMethod]
    public async Task AHandlerThatStopped_StillHasItsTurn_AfterCodeBesideTheStopGaveItUp()
    {
        var turn = new SessionTurn();
        var said = new List<string>();

        await Task.Run(() => turn.RunEvent(() =>
        {
            using (turn.Stopped())
            {
                Started(() =>
                {
                    using (turn.Alongside())
                    using (turn.Yield())
                    {
                        said.Add("beside the stop");
                    }
                }).Join();
            }

            turn.RunEvent(() => said.Add("nested"));
            said.Add("outer");
        })).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "beside the stop", "nested", "outer" }, said);
    }

    // the thread of the request that started a program can let go of something while the program runs: the program gives its turn up, and that thread doesn't.
    [TestMethod]
    public async Task AProgramThatRunsOnAnotherThread_GivesUpItsTurnThere_AndNotWhereItStarted()
    {
        var turn = new SessionTurn();
        var (whereItStarted, whereItRuns) = (true, false);

        await Task.Run(() =>
        {
            var entered = new ManualResetEventSlim();
            var runs = new ManualResetEventSlim();
            var starting = Started(() =>
            {
                turn.Enter();
                entered.Set();
                runs.Wait();
                using (turn.Yield())
                {
                    whereItStarted = turn.IsOpenForEvents;
                }
            });
            entered.Wait();
            turn.RunProgramHere();
            runs.Set();
            starting.Join();

            using (turn.Yield())
            {
                whereItRuns = turn.IsOpenForEvents;
            }

            turn.Exit();
        }).WaitAsync(Hang);

        Assert.IsFalse(whereItStarted, "the thread that started the program gave its turn up");
        Assert.IsTrue(whereItRuns, "the program did not give its turn up");
    }

    // an event's thread calls a server once its handlers are done - it hides the forms of a program that ends - while the program has its turn back.
    [TestMethod]
    public async Task AThreadWhoseEventIsDone_DoesNotGiveUpTheTurnOfTheProgram()
    {
        var turn = new SessionTurn();
        var open = true;

        await Task.Run(() =>
        {
            // left to the collector: a thread that this test leaves behind when it fails can still wait for one.
            var handled = new ManualResetEventSlim();
            var goesOn = new ManualResetEventSlim();
            var calls = new ManualResetEventSlim();
            var over = new ManualResetEventSlim();
            Thread raising;
            turn.Enter();
            using (turn.Yield())
            {
                raising = Started(() =>
                {
                    turn.RunEvent(() => { });
                    handled.Set();
                    goesOn.Wait();
                    using (turn.Yield())
                    {
                        calls.Set();
                        over.Wait();
                    }
                });
                handled.Wait();
            }

            goesOn.Set();
            calls.Wait();
            open = turn.IsOpenForEvents;
            turn.Exit();
            over.Set();
            raising.Join();

            // the turn was given back once: the next program has it, and gives it back.
            turn.Enter();
            turn.Exit();
        }).WaitAsync(Hang);

        Assert.IsFalse(open, "the turn was open to events while the program had it");
    }

    // never run by the thread that waits for it, as a task of the pool can be; what it throws is thrown there.
    private static Task OnItsOwnThread(Action run)
        => Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // two requests read the program that waits at a stop, and an event that the call of one raises is being handled as the other makes its own call.
    [TestMethod]
    [DataRow(false, DisplayName = "handled on another thread")]
    [DataRow(true, DisplayName = "handled on the thread of the call")]
    public async Task CodeBesideAStop_DoesNotGiveUpTheTurnOfAnEventThatOtherCodeBesideItRaised(bool onTheCallsThread)
    {
        var turn = new SessionTurn();
        var said = new List<string>();

        await Task.Run(() =>
        {
            var handling = new ManualResetEventSlim();
            var calls = new ManualResetEventSlim();
            var over = new ManualResetEventSlim();
            Thread? later = null;
            void Handle()
            {
                handling.Set();
                calls.Wait();
                later = Started(() => turn.RunEvent(() => said.Add("later")));
                UntilItWaitsOrIsOver(later);
                said.Add("handled");
            }

            turn.Enter();
            Task other;
            using (turn.Stopped())
            {
                other = OnItsOwnThread(() =>
                {
                    handling.Wait();
                    using (turn.Alongside())
                    using (turn.Yield())
                    {
                        calls.Set();
                        over.Wait();
                    }
                });
                OnItsOwnThread(() =>
                {
                    using (turn.Alongside())
                    using (turn.Yield())
                    {
                        if (onTheCallsThread)
                        {
                            turn.RunEvent(Handle);
                        }
                        else
                        {
                            OnItsOwnThread(() => turn.RunEvent(Handle)).GetAwaiter().GetResult();
                        }

                        later!.Join();
                    }
                }).GetAwaiter().GetResult();
                over.Set();
                other.GetAwaiter().GetResult();
            }

            // the program that stopped has its turn still.
            turn.RunEvent(() => said.Add("inside the program"));
            turn.Exit();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "handled", "later", "inside the program" }, said);
    }

    // the external host's thread that raised a synchronous event makes only the calls that say they are made for it, until its handler is done: code beside a stop
    // of that handler makes its calls for that event. The thread of an asynchronous one makes any call, and code beside a stop of its handler names no event.
    [TestMethod]
    [DataRow(7L, true, 7L, DisplayName = "in the handler of a synchronous event")]
    [DataRow(7L, false, 0L, DisplayName = "in the handler of an asynchronous event")]
    [DataRow(0L, false, 0L, DisplayName = "where no event is handled")]
    public async Task CodeBesideAStop_HasTheSynchronousEventOfTheThreadThatWaitsThere_AndItsThreadHasItsOwnAgainAfter(long handled, bool isSynchronous, long lent)
    {
        var turn = new SessionTurn();
        var (beside, after, onceOver) = (-1L, -1L, -1L);

        await OnItsOwnThread(() =>
        {
            RemoteAutomationServer.HandlingEvent = (handled, isSynchronous);
            turn.Enter();
            using (turn.Stopped())
            {
                Started(() =>
                {
                    RemoteAutomationServer.HandlingEvent = (3, true);
                    using (turn.Alongside())
                    {
                        beside = RemoteAutomationServer.HandlingEvent.Number;
                    }

                    after = RemoteAutomationServer.HandlingEvent.Number;
                }).Join();
            }

            Started(() =>
            {
                using (turn.Alongside())
                {
                    onceOver = RemoteAutomationServer.HandlingEvent.Number;
                }
            }).Join();
            turn.Exit();
        }).WaitAsync(Hang);

        Assert.AreEqual(lent, beside, "beside the stop");
        Assert.AreEqual(3L, after, "the thread's own, after");
        Assert.AreEqual(0L, onceOver, "once the stop is over");
    }

    // a handler that gave its turn up to wait at a stop serves its thread, and an event that code beside the stop raised is handled there: other code beside the
    // stop has nothing of the handler's to give up.
    [TestMethod]
    public async Task CodeBesideAStop_DoesNotGiveUpTheTurnOfAnEventHandledOnTheThreadThatWaitsThere()
    {
        var turn = new SessionTurn();
        var said = new List<string>();

        await Task.Run(() => turn.RunEvent(() =>
        {
            var calls = new ManualResetEventSlim();
            var over = new ManualResetEventSlim();
            Thread? later = null;
            var stop = turn.Stopped();
            using (turn.Yield())
            {
                var calling = OnItsOwnThread(() =>
                {
                    using (turn.Alongside())
                    using (turn.Yield())
                    {
                        calls.Set();
                        over.Wait();
                    }
                });
                calls.Wait();
                turn.RunEvent(() =>
                {
                    OnItsOwnThread(() =>
                    {
                        using (turn.Alongside())
                        using (turn.Yield())
                        {
                            later = Started(() => turn.RunEvent(() => said.Add("later")));
                            UntilItWaitsOrIsOver(later);
                        }
                    }).GetAwaiter().GetResult();
                    said.Add("handled");
                });
                later!.Join();
                over.Set();
                calling.GetAwaiter().GetResult();
                stop.Dispose();
            }
        })).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "handled", "later" }, said);
    }

    // a program is started by the thread of a request and runs on another: the thread that started it has no turn to run an event in.
    [TestMethod]
    public async Task AnEventRaisedByTheThreadThatStartedTheProgram_Waits()
    {
        var turn = new SessionTurn();
        var said = new List<string>();

        await Task.Run(() =>
        {
            using var entered = new ManualResetEventSlim();
            using var runs = new ManualResetEventSlim();
            var starting = Started(() =>
            {
                turn.Enter();
                entered.Set();
                runs.Wait();
                turn.RunEvent(() => said.Add("event"));
            });

            entered.Wait();
            turn.RunProgramHere();
            runs.Set();
            UntilItWaitsOrIsOver(starting);
            said.Add("program");
            turn.Exit();
            starting.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "program", "event" }, said);
    }

    // a thread that others ask for calls only it can make, as the windows' thread is.
    internal sealed class AskedThread : ServedThread
    {
        private readonly ConcurrentQueue<Action> _calls = new();
        private readonly AutoResetEvent _asked = new(false);

        private Action? _woken;

        // done once, on the thread, as its next wait is over.
        public Action? Woken
        {
            set => _woken = value;
        }

        // set once the thread waits for something.
        public ManualResetEventSlim Waits { get; } = new();

        public Thread Run(Action run) => Started(() =>
        {
            Current = this;
            run();
        });

        // on another thread: has the call made, and waits for it.
        public void Ask(Action call)
        {
            using var made = new ManualResetEventSlim();
            _calls.Enqueue(() =>
            {
                call();
                made.Set();
            });
            _ = _asked.Set();
            made.Wait();
        }

        public override void Serve()
        {
            while (_calls.TryDequeue(out var call))
            {
                call();
            }
        }

        public override void WaitFor(WaitHandle done)
        {
            Waits.Set();
            while (!done.WaitOne(0))
            {
                Serve();
                _ = WaitHandle.WaitAny([done, _asked]);
            }

            Interlocked.Exchange(ref _woken, null)?.Invoke();
        }
    }

    // a program calls a control without giving its turn up, while an event of the windows waits for that turn.
    [TestMethod]
    public async Task AThreadThatWaitsForTheTurn_MakesTheCallsItIsAskedFor()
    {
        var turn = new SessionTurn();
        var said = new List<string>();

        await Task.Run(() =>
        {
            var asked = new AskedThread();
            turn.Enter();
            var raising = asked.Run(() => turn.RunEvent(() => said.Add("event")));
            asked.Ask(() => said.Add("call"));
            said.Add("program");
            turn.Exit();
            raising.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "call", "program", "event" }, said);
    }

    // a handler of the windows calls DoEvents, and the handler of the event that waited reads a control.
    [TestMethod]
    public async Task AThreadThatPumps_MakesTheCallsItIsAskedFor()
    {
        var turn = new SessionTurn();
        var said = new List<string>();

        await Task.Run(() =>
        {
            var asked = new AskedThread();
            using var waits = new ManualResetEventSlim();
            Thread? other = null;
            asked.Run(() => turn.RunEvent(() =>
            {
                other = Started(() =>
                {
                    using (turn.Waiting())
                    {
                        waits.Set();
                        turn.RunEvent(() =>
                        {
                            using (turn.Yield())
                            {
                                asked.Ask(() => said.Add("call"));
                            }

                            said.Add("other");
                        });
                    }
                });
                waits.Wait();
                turn.Pump();
                said.Add("goes on");
            })).Join();
            other!.Join();
        }).WaitAsync(Hang);

        CollectionAssert.AreEqual(new[] { "call", "other", "goes on" }, said);
    }

    private sealed class Closing(Action close) : IDisposable
    {
        public void Dispose() => close();
    }
}
