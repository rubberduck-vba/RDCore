using NSubstitute;
using RDCore.External;
using RDCore.External.Interaction;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Abstract.StdLib;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.External;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A program that <c>rdc run</c> or a built program runs (<see cref="ProgramRunner"/>), stopped while it is in a call that the stop does not end: its process is
/// not kept for ever.
/// </summary>
[TestClass]
public sealed class ProgramRunnerStopTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(1);

    [TestMethod]
    [DataRow(false, DisplayName = "the call goes on")]
    [DataRow(true, DisplayName = "the call returns in time")]
    public async Task AStoppedProgram_IsWaitedForUntilTheBound_AndTheRunSaysThatACallWentOn(bool returns)
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var let = new ManualResetEventSlim();
        var dialogs = Substitute.For<IUserInteraction>();
        dialogs.ShowMessage(default!, default).ReturnsForAnyArgs(_ =>
        {
            // a dialog that is not closed by the cancellation it is given.
            shown.TrySetResult();
            let.Wait();
            return VBMsgBoxResult.VBOK;
        });

        // the first run only loads the program: the run under test is the one after it.
        await InspectAsync([], StandardModule("Program",
            "Public Sub Main()",
            "If Command$ <> \"go\" Then Exit Sub",
            "MsgBox \"wait\"",
            "Debug.Print \"back\"",
            "End Sub"), async (provider, _, _) =>
        {
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.Execution.StateChanged += state =>
            {
                if (state is ProgramState.Idle)
                {
                    idle.TrySetResult();
                }
            };
            var main = ProgramRunner.EntryPointOf(provider.Session, ["Program"], null, out var refusal);
            Assert.IsNotNull(main, refusal);
            var clock = new HeldExternalHost.ArmedClock();
            var (output, error) = (new StringWriter(), new StringWriter());
            using var stop = new CancellationTokenSource();
            try
            {
                var running = ProgramRunner.RunAsync(provider, main.Value.Procedure, ["go"], Substitute.For<IErrorDetailsRecorder>(), output, error,
                    unattended: false, stop.Token, clock);
                await shown.Task.WaitAsync(Bound);
                Assert.AreEqual(0, clock.Pending, "a program that was not stopped is waited for as long as it takes");

                await stop.CancelAsync();
                await clock.Armed.Task.WaitAsync(Bound);
                Assert.IsFalse(running.IsCompleted, "the call has the time of the bound to return");
                if (returns)
                {
                    let.Set();
                }
                else
                {
                    clock.Pass(ProgramExecution.StopWait);
                }

                Assert.AreEqual(ProgramRunner.Failed, await running.WaitAsync(Bound), "a program that was stopped did not complete");
                Assert.AreEqual(string.Empty, output.ToString());
                Assert.AreEqual(
                    returns
                        ? $"{ExecutionOutcome.Interrupted} {RDCore.Runtime.Support.Resources.Host_TheProgramWasInterrupted}"
                        : string.Format(RDCore.Runtime.Support.Resources.Run_CallNotStopped, ProgramExecution.StopWait.TotalSeconds),
                    error.ToString().Trim());
            }
            finally
            {
                // the program that was left behind is over before its session is.
                let.Set();
                await idle.Task.WaitAsync(Bound);
            }
        }, libraries: new WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: ExternalWorld.None with { Interaction = dialogs }));
    }
}
