using Microsoft.Extensions.Logging.Abstractions;
using RDCore.CLI.App.Repl;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The shell's program goes on from a stop once the language server has told the host of it as a document, which the listing of a break makes it: the run
/// wrote it in no file, and the document writes it in one, and that is not an edit.
/// </summary>
[TestClass]
[TestCategory("Edit and continue")]
public sealed class ShellGoesOnAfterAStopTests
{
    // a variable of the procedure, and one a line assigns with no Dim, which is the module's.
    private static readonly (int Number, string Statement)[] Program =
        [(5, "Dim X As Long"), (10, "X = 1"), (15, "N = 1"), (20, "STOP"), (30, "PRINT X + N"), (40, "STOP"), (50, "PRINT \"end\"")];

    private static (int Number, string Statement)[] With(int number, string statement)
        => [.. Program.Select(line => line.Number == number ? (number, statement) : line)];

    private static Task<ExecuteResult> ContinueAsync(ShellHost shell)
        => new HostDebugResumeHandler(shell.Provider, NullLogger<HostDebugResumeHandler>.Instance).Handle(new HostDebugResumeParams(), CancellationToken.None);

    private static async Task<ShellHost> StoppedAsync()
    {
        var shell = ShellHost.Compose();
        var stopped = await shell.RunAsync(Program, debug: true);
        Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
        return shell;
    }

    private static string Printed(ExecuteResult result) => string.Join("|", result.Output.Select(line => line.Trim()));

    [TestMethod]
    public async Task AProgramThatWasNotEdited_GoesOnFromEachStop()
    {
        var shell = await StoppedAsync();

        _ = await shell.AnalyzeAsync(Program);
        var second = await ContinueAsync(shell);
        Assert.AreEqual(ExecutionOutcome.Suspended, second.Outcome, second.ErrorMessage);
        Assert.AreEqual("2", Printed(second));

        _ = await shell.AnalyzeAsync(Program);
        var end = await ContinueAsync(shell);
        Assert.AreEqual(ExecutionOutcome.Completed, end.Outcome, end.ErrorMessage);
        Assert.AreEqual("end", Printed(end));
    }

    [TestMethod]
    public async Task ALineEditedBelowTheStop_RunsAsEdited()
    {
        var shell = await StoppedAsync();

        _ = await shell.AnalyzeAsync(With(30, "PRINT X + N + 10"));
        var second = await ContinueAsync(shell);

        Assert.AreEqual(ExecutionOutcome.Suspended, second.Outcome, second.ErrorMessage);
        Assert.AreEqual("12", Printed(second));
    }

    [TestMethod]
    public async Task ALocalGivenAnotherType_IsStillRefused_AndIsTheOnlyEditSaid()
    {
        var shell = await StoppedAsync();

        _ = await shell.AnalyzeAsync(With(5, "Dim X As Integer"));
        var edits = shell.Provider.Execution.EditStatus().Edits;

        Assert.AreEqual(RDCore.Runtime.Support.Resources.Host_Edit_LocalOfAnActiveProcedure, edits.Single().Reason);
        Assert.AreEqual(ExecutionOutcome.Refused, (await ContinueAsync(shell)).Outcome);
    }

    [TestMethod]
    public async Task ALineTypedAtThePrompt_ThatReachesAStop_GoesOn()
    {
        var shell = ShellHost.Compose();
        var stopped = await shell.ImmediateAsync(Program, BasicProgramText.EntryPointName, debug: true);
        Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);

        _ = await shell.AnalyzeAsync(Program);
        var second = await ContinueAsync(shell);

        Assert.AreEqual(ExecutionOutcome.Suspended, second.Outcome, second.ErrorMessage);
        Assert.AreEqual("2", Printed(second));
    }
}
