using RDCore.Runtime.Execution;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// What a program that is being stopped was asked: the first request stands, except that a break gives way to the end of the program.
/// </summary>
[TestClass]
public sealed class SessionHaltTests
{
    [TestMethod]
    public void EndingAProgramThatNothingStops_EndsIt()
    {
        var halt = new SessionHalt();

        halt.EndTheProgram();

        Assert.AreEqual(RuntimeHaltKind.End, halt.Pending);
        Assert.AreEqual(0, halt.ExitCode);
    }

    [TestMethod]
    public void EndingAProgramThatABreakStops_EndsIt()
    {
        var halt = new SessionHalt();
        halt.Request(RuntimeHaltKind.Break);

        halt.EndTheProgram();

        Assert.AreEqual(RuntimeHaltKind.End, halt.Pending);
        Assert.AreEqual(0, halt.ExitCode);
    }

    [TestMethod]
    public void EndingAProgramThatEndedItself_KeepsItsExitCode()
    {
        var halt = new SessionHalt();
        halt.RequestEnd(exitCode: 3);

        halt.EndTheProgram();

        Assert.AreEqual(RuntimeHaltKind.End, halt.Pending);
        Assert.AreEqual(3, halt.ExitCode);
    }
}
