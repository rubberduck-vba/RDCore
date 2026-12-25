using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Collections.Concurrent;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// The order a stop is told in: whoever is told acts on the session at once, so the session is by then as it stays while the program waits. Each request that
/// starts or resumes the program is answered once, with the next stop or with the program's end, which comes after its handlers.
/// </summary>
[TestClass]
public sealed class SuspendableExecutionTests
{
    // a cap on a hang, not a budget: each wait is on the event itself.
    private static readonly TimeSpan Hang = TimeSpan.FromMinutes(1);
    private const int HangCap = 180_000;

    [TestMethod]
    public async Task AStopInTheHandlerOfAnEvent_IsToldOnceTheTurnIsGivenUp()
    {
        Task<ExecutionStop>? first = null;
        bool? toldBefore = null;
        var turn = Substitute.For<ISessionTurn>();
        turn.RunsAnEventOfTheProgram.Returns(true);
        Action<TimeSpan> serve = _ => Thread.Yield();
        turn.ServeOfTheCallingThread.Returns(serve);
        var givenUp = Substitute.For<IDisposable>();
        turn.Yield().Returns(_ =>
        {
            toldBefore = first!.IsCompleted;
            return givenUp;
        });
        var session = Substitute.For<IRuntimeSession>();
        session.Turn.Returns(turn);

        // the program waits in a call, whose event has a handler that stops.
        var handled = new ManualResetEventSlim();
        var execution = new SuspendableExecution(session);
        first = execution.StartAsync(() =>
        {
            handled.Wait();
            return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        });
        var handler = Task.Run(() => ((IExecutionGate)execution).Suspend(RuntimeHaltKind.Break, null));

        Assert.IsTrue((await first.WaitAsync(Hang)).IsSuspended);
        var over = execution.ResumeAsync();
        Assert.AreEqual(SuspensionDecision.Resume, await handler.WaitAsync(Hang));
        handled.Set();
        _ = await over.WaitAsync(Hang);

        Assert.IsNotNull(toldBefore, "the thread of the event gives its turn up while it waits");
        Assert.IsFalse(toldBefore, "the stop was told before the turn was given up");
    }

    /// <summary>
    /// How the program's own code ends.
    /// </summary>
    public enum Ending
    {
        Success,
        Failure,
        Exception,
    }

    /// <summary>
    /// What the debugger does at the stop.
    /// </summary>
    public enum Decision
    {
        Resume,
        Step,
        Abandon,
    }

    private static RuntimeSemanticsEvaluationResult End(Ending ending) => ending switch
    {
        Ending.Success => RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void),
        Ending.Failure => RuntimeSemanticsEvaluationResult.InternalError(),
        _ => throw new InvalidOperationException("the program's code threw"),
    };

    private static async Task AssertIsTheEndAsync(Ending ending, Task<ExecutionStop> answer)
    {
        if (ending is Ending.Exception)
        {
            _ = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => answer.WaitAsync(Hang));
            return;
        }

        var stop = await answer.WaitAsync(Hang);
        Assert.IsFalse(stop.IsSuspended, "the program is over");
        Assert.AreEqual(End(ending), stop.Result!.Value);
    }

    // a program whose code is in a call, which returns when the test lets it. What it uses is left to the collector: a thread that a failed test leaves behind
    // can still wait for it.
    private sealed class ProgramInACall
    {
        private readonly SessionHalt _halt = new();
        private readonly SessionTurn _turn;
        private readonly ManualResetEventSlim _callReturns = new();
        private readonly ManualResetEventSlim _callReturned = new();
        private volatile Thread? _thread;

        public ProgramInACall()
        {
            _turn = new SessionTurn(_halt);
            var session = Substitute.For<IRuntimeSession>();
            session.Halt.Returns(_halt);
            session.Turn.Returns(_turn);
            Execution = new SuspendableExecution(session);
        }

        public SuspendableExecution Execution { get; }

        public ConcurrentQueue<string> Said { get; } = new();

        public Task<ExecutionStop> StartAsync(Ending ending) => Execution.StartAsync(() =>
        {
            _thread = Thread.CurrentThread;
            _turn.Enter();
            using (_turn.Yield())
            {
                _callReturns.Wait();
                _callReturned.Set();
            }

            Said.Enqueue("program");
            _turn.Exit();
            return End(ending);
        });

        // a handler of an event of the program, on a thread that serves its calls.
        public Task Handle(Action<IExecutionGate> handler) => Task.Factory.StartNew(() =>
        {
            SpinWait.SpinUntil(() => _turn.IsRunning && _turn.IsOpenForEvents);
            _turn.RunEvent(() => handler(Execution), _ => Thread.Yield());
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        public void LetTheCallReturn() => _callReturns.Set();

        // the call returned, and the program waits, or went on and is over.
        public Task UntilItWaitsOrIsOverAsync() => Task.Run(() =>
        {
            LetTheCallReturn();
            _callReturned.Wait();
            SpinWait.SpinUntil(() => !_thread!.IsAlive || (_thread.ThreadState & ThreadState.WaitSleepJoin) != 0);
        });
    }

    // the call returns between the telling of the stop and what the debugger does about it.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(Ending.Success, Decision.Resume)]
    [DataRow(Ending.Failure, Decision.Resume)]
    [DataRow(Ending.Exception, Decision.Resume)]
    [DataRow(Ending.Success, Decision.Step)]
    [DataRow(Ending.Success, Decision.Abandon)]
    [DataRow(Ending.Exception, Decision.Abandon)]
    public async Task AProgramWhoseCallReturnsWhileAHandlerIsStopped_IsOverAfterTheHandler_AndEachRequestIsAnsweredOnce(Ending ending, Decision decision)
    {
        var program = new ProgramInACall();
        var started = program.StartAsync(ending);
        var handled = program.Handle(gate => program.Said.Enqueue($"{gate.Suspend(RuntimeHaltKind.Break, null)}"));
        Assert.IsTrue((await started.WaitAsync(Hang)).IsSuspended, "the start is answered by the stop");

        await program.UntilItWaitsOrIsOverAsync().WaitAsync(Hang);
        Assert.IsTrue(program.Execution.IsSuspended, "the handler is still stopped");
        Assert.IsEmpty(program.Said, "the program went on beneath the handler that is stopped");

        if (decision is Decision.Abandon)
        {
            await Task.Run(program.Execution.Abandon).WaitAsync(Hang);
        }
        else
        {
            await AssertIsTheEndAsync(ending, decision is Decision.Step ? program.Execution.StepAsync(StepKind.Out) : program.Execution.ResumeAsync());
        }

        await handled.WaitAsync(Hang);
        CollectionAssert.AreEqual(new[] { decision is Decision.Abandon ? "Abandon" : "Resume", "program" }, program.Said);
        Assert.IsFalse(program.Execution.IsSuspended);
    }

    // the handler had the gate before the program was over, and stops at it after.
    [TestMethod]
    [Timeout(HangCap)]
    [DataRow(Ending.Success)]
    [DataRow(Ending.Failure)]
    [DataRow(Ending.Exception)]
    public async Task AHandlerThatStopsOnceTheProgramIsOver_IsAbandoned(Ending ending)
    {
        var turn = Substitute.For<ISessionTurn>();
        turn.RunsAnEventOfTheProgram.Returns(true);
        var session = Substitute.For<IRuntimeSession>();
        session.Turn.Returns(turn);
        var execution = new SuspendableExecution(session);
        await AssertIsTheEndAsync(ending, execution.StartAsync(() => End(ending)));

        var decision = await Task.Run(() => ((IExecutionGate)execution).Suspend(RuntimeHaltKind.Break, null)).WaitAsync(Hang);

        Assert.AreEqual(SuspensionDecision.Abandon, decision);
        Assert.IsFalse(execution.IsSuspended, "nothing waits in a program that is over");
    }
}
