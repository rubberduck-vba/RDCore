using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// The order a stop is told in: whoever is told acts on the session at once, so the session is by then as it stays while the program waits.
/// </summary>
[TestClass]
public sealed class SuspendableExecutionTests
{
    // a cap on a hang, not a budget: each wait is on the event itself.
    private static readonly TimeSpan Hang = TimeSpan.FromMinutes(1);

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
}
