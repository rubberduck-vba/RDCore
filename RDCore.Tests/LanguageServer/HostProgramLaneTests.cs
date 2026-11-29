using RDCore.LanguageServer.Runtime;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The one lane of the programs the environment host runs: the shell's program goes in at once, and an extension's run waits, in the order it came, for
/// the shell's program and for the extension run before it to end. A run waits until it is given the lane or cancelled, and is refused at once when the
/// lane has as many runs waiting as it holds.
/// </summary>
[TestClass]
public sealed class HostProgramLaneTests
{
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AnExtensionRun_EntersAFreeLane_AtOnce()
    {
        var lane = new HostProgramLane();

        var entry = lane.EnterAsync(CancellationToken.None);

        Assert.IsTrue(entry.IsCompletedSuccessfully, "nothing runs: the run is not made to wait");
        Assert.IsNotNull(await entry);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AnExtensionRun_WaitsForTheShellsProgram_ToEnd()
    {
        var lane = new HostProgramLane();
        var shell = lane.ShellRun();

        var entry = lane.EnterAsync(CancellationToken.None);
        Assert.IsFalse(entry.IsCompleted, "the shell's program runs");

        shell.Dispose();
        Assert.IsNotNull(await entry);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task TheShellsProgram_GoesInAtOnce_AndTheNextExtensionRunWaitsForBoth()
    {
        var lane = new HostProgramLane();
        var first = (await lane.EnterAsync(CancellationToken.None))!;

        var shell = lane.ShellRun();
        var second = lane.EnterAsync(CancellationToken.None);

        first.Dispose();
        Assert.IsFalse(second.IsCompleted, "the shell's program still runs");
        shell.Dispose();
        Assert.IsNotNull(await second);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ExtensionRuns_EnterInTheOrderTheyCame_OneAtATime()
    {
        var lane = new HostProgramLane();
        var first = (await lane.EnterAsync(CancellationToken.None))!;
        var second = lane.EnterAsync(CancellationToken.None);
        var third = lane.EnterAsync(CancellationToken.None);

        first.Dispose();
        var secondEntered = (await second)!;
        Assert.IsFalse(third.IsCompleted, "the second run has the lane");

        // a handle given back twice gives the lane back once.
        first.Dispose();
        Assert.IsFalse(third.IsCompleted, "the second run still has the lane");

        secondEntered.Dispose();
        Assert.IsNotNull(await third);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ARunPastTheCapacity_IsRefusedAtOnce_AndTheRunsWaitingKeepTheirPlace()
    {
        var lane = new HostProgramLane(capacity: 2);
        var shell = lane.ShellRun();
        var first = lane.EnterAsync(CancellationToken.None);
        var second = lane.EnterAsync(CancellationToken.None);

        var third = lane.EnterAsync(CancellationToken.None);

        Assert.IsTrue(third.IsCompletedSuccessfully, "a refusal is not a wait");
        Assert.IsNull(await third);
        shell.Dispose();
        (await first)!.Dispose();
        Assert.IsNotNull(await second);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ACancelledRun_LeavesItsPlace_ToTheRunAfterIt()
    {
        var lane = new HostProgramLane(capacity: 2);
        var shell = lane.ShellRun();
        using var cancellation = new CancellationTokenSource();
        var cancelled = lane.EnterAsync(cancellation.Token);
        var next = lane.EnterAsync(CancellationToken.None);

        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled);

        // its place is free: one more run waits, and the one after it is given the lane.
        var another = lane.EnterAsync(CancellationToken.None);
        Assert.IsFalse(another.IsCompleted, "the lane has room for it to wait");
        shell.Dispose();
        (await next)!.Dispose();
        Assert.IsNotNull(await another);
    }
}
