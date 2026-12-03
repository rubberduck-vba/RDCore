using Microsoft.Extensions.Logging.Abstractions;
using RDCore.Runtime.Support.Host;
using RDCore.CLI.Host.Handlers;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Platform.Components;

namespace RDCore.Tests.Cli;

/// <summary>
/// A statement typed at the prompt while a program waits is run in the activation the program waits in, and the program can be gone on with afterwards - the
/// shell sends the statement alone, which is not a change to the program.
/// </summary>
[TestClass]
public sealed class ShellImmediateAtAStopTests
{
    private static readonly (int Number, string Statement)[] Program = [(10, "X = 1"), (20, "STOP"), (30, "X = X + 1"), (40, "PRINT X")];

    [TestMethod]
    public async Task AStatement_TypedAtAStop_ChangesTheVariables_AndTheProgramGoesOnWithThem()
    {
        var shell = ShellHost.Compose();
        var stopped = await shell.RunAsync(Program, debug: true);
        Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);

        var typed = await shell.AtAStopAsync("X = 5");
        Assert.IsTrue(typed.Success, typed.Error);

        var resumed = await new HostDebugResumeHandler(shell.Provider, NullLogger<HostDebugResumeHandler>.Instance).Handle(new HostDebugResumeParams(), CancellationToken.None);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "6" }, resumed.Output.Select(line => line.Trim()).ToArray());
    }

    [TestMethod]
    public async Task AnExpression_PrintedAtAStop_ReadsTheVariablesOfTheProgram_WithNoCommandToAskForThem()
    {
        var shell = ShellHost.Compose();
        var stopped = await shell.RunAsync(Program, debug: true);
        Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);

        var typed = await shell.AtAStopAsync("PRINT X * 2");

        Assert.IsTrue(typed.Success, typed.Error);
        CollectionAssert.AreEqual(new[] { "2" }, typed.Output.Select(line => line.Trim()).ToArray());
    }
}
