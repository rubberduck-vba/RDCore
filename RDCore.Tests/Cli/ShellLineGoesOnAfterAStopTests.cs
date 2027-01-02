using Microsoft.Extensions.Logging.Abstractions;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A line typed at the shell's prompt that reaches a stop goes on with the edits made there: the line is no part of the program that is edited.
/// </summary>
[TestClass]
[TestCategory("Edit and continue")]
public sealed class ShellLineGoesOnAfterAStopTests
{
    private static readonly (int Number, string Statement)[] Program =
        [(5, "Dim X As Long"), (10, "X = 1"), (20, "STOP"), (30, "PRINT X"), (40, "STOP"), (50, "PRINT \"end\"")];

    private static (int Number, string Statement)[] With(int number, string statement)
        => [.. Program.Select(line => line.Number == number ? (number, statement) : line)];

    private static Task<ExecuteResult> ContinueAsync(EnvironmentSessionProvider provider)
        => new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance).Handle(new HostDebugResumeParams(), CancellationToken.None);

    private static string Printed(ExecuteResult result) => string.Join("|", result.Output.Select(line => line.Trim()));

    [TestMethod]
    public async Task EachEditBelowAStop_Runs_AndTheRestOfTheLine_AndTheNextLine()
    {
        var shell = ShellHost.Compose();
        var stopped = await shell.ImmediateAsync(Program, "Call Main: PRINT \"line\"", debug: true);
        Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);

        _ = await shell.AnalyzeAsync(With(30, "PRINT X + 10"));
        var second = await ContinueAsync(shell.Provider);
        Assert.AreEqual(ExecutionOutcome.Suspended, second.Outcome, second.ErrorMessage);
        Assert.AreEqual("11", Printed(second));

        _ = await shell.AnalyzeAsync(With(50, "PRINT \"edited\""));
        var end = await ContinueAsync(shell.Provider);
        Assert.AreEqual(ExecutionOutcome.Completed, end.Outcome, end.ErrorMessage);
        Assert.AreEqual("edited|line", Printed(end));

        var next = await shell.ImmediateAsync(Program, "PRINT 2", debug: true);
        Assert.AreEqual(ExecutionOutcome.Completed, next.Outcome, next.ErrorMessage);
        Assert.AreEqual("2", Printed(next));
    }

    [TestMethod]
    public async Task AnEditTheProgramCannotGoOnWith_IsStillRefused_AndIsTheOnlyOneSaid()
    {
        var shell = ShellHost.Compose();
        var stopped = await shell.ImmediateAsync(Program, BasicProgramText.EntryPointName, debug: true);
        Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);

        _ = await shell.AnalyzeAsync(With(5, "Dim X As Integer"));
        var edit = shell.Provider.Execution.EditStatus().Edits.Single();

        Assert.AreEqual(("Program.Main", RDCore.Runtime.Support.Resources.Host_Edit_LocalOfAnActiveProcedure), (edit.Name, edit.Reason));
        Assert.AreEqual(ExecutionOutcome.Refused, (await ContinueAsync(shell.Provider)).Outcome);
    }
}
