using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// Closing a run session (<see cref="RunSessions.CloseAsync"/>) lets go of what the program of the session holds: the objects of its module variables run
/// their <c>Class_Terminate</c> while the session can still run code. A run session keeps its module-level state from one run to the next, so only its
/// close ends the program; a session closed while a program runs in it runs no <c>Terminate</c>.
/// </summary>
[TestClass]
public sealed class RunSessionCloseTests
{
    // a cap on a hang, not a budget: each wait is on the run itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    // the Terminate calls the probe library, which counts its calls: what an object that held a file, or a connection, would give back. A run session's
    // files are the workspace's, which a test cannot read, so the library is the witness.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Marker", ClassModule("Marker",
            "Private Sub Class_Terminate()",
            "Probe.Mark \"terminated\"",
            "End Sub")),
    ];

    private static readonly (string Name, string Source)[] Modules =
    [
        ("Tests", StandardModule("Tests",
            "Private Kept As Marker",
            "Public Sub Keep()",
            "    Set Kept = New Marker",
            "End Sub",
            "Public Sub Hold()",
            "    Probe.Hold",
            "End Sub")),
    ];

    private static readonly string Program = StandardModule("Program", "Public Sub Main()", "End Sub");

    private static HostRunSessionExecuteParams Run(string session, string procedure)
        => new() { SessionId = session, ModuleName = "Tests", EntryPoint = procedure, Arguments = [] };

    private static async Task<string> KeptAsync(RunSessions runs)
    {
        var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);
        var kept = await runs.ExecuteAsync(Run(session, "Keep"), CancellationToken.None).WaitAsync(Patience);
        Assert.AreEqual(ExecutionOutcome.Completed, kept.Outcome, kept.ErrorMessage);
        return session;
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ARunSession_ClosedWithAnObjectAlive_RunsItsTerminate(VBExecutionEngine engine)
    {
        var probe = new ProbeLibrary();
        using var pinned = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
        await WithRunSessionsAsync(probe, async (_, runs) =>
        {
            var session = await KeptAsync(runs);
            Assert.AreEqual(0, probe.AllocatedAtMarks.Count, "nothing is let go of while the session is open");

            Assert.IsTrue(await runs.CloseAsync(session));

            Assert.AreEqual(1, probe.AllocatedAtMarks.Count);
        });
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ARunSession_OfAShellComposedAgain_RunsItsTerminate_WhenTheHostNextClosesASession(VBExecutionEngine engine)
    {
        var probe = new ProbeLibrary();
        using var pinned = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
        await WithRunSessionsAsync(probe, async (shell, runs) =>
        {
            _ = await KeptAsync(runs);

            shell.Compose(shell.Composed!.Project, shell.Composed.WorkspaceRoot);
            _ = await runs.CloseAsync("none");

            Assert.AreEqual(1, probe.AllocatedAtMarks.Count);
        });
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ARunSession_ClosedWhileAProgramRunsInIt_RunsNoTerminate(VBExecutionEngine engine)
    {
        var probe = new ProbeLibrary();
        using var pinned = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
        await WithRunSessionsAsync(probe, async (_, runs) =>
        {
            var session = await KeptAsync(runs);
            var held = Task.Run(() => runs.ExecuteAsync(Run(session, "Hold"), CancellationToken.None));
            try
            {
                await probe.Held.Task.WaitAsync(Patience);

                Assert.IsTrue(await runs.CloseAsync(session));
            }
            finally
            {
                probe.Release.Set();
            }

            _ = await held.WaitAsync(Patience);
            Assert.AreEqual(0, probe.AllocatedAtMarks.Count);
        });
    }

    private static Task WithRunSessionsAsync(ProbeLibrary probe, Func<EnvironmentSessionProvider, RunSessions, Task> inspect)
        => ModuleWorkspace.WithRunSessionsAsync(Modules, Program, inspect, probe.Libraries, Classes);
}
