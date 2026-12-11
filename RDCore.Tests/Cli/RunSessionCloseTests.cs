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

    // the Terminate appends its Tag to the file of its Path: what an object that held a file, or a connection, would give back.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Marker", ClassModule("Marker",
            "Public Path As String",
            "Private Sub Class_Terminate()",
            "Dim F As Long",
            "F = FreeFile",
            "Open Path For Append As #F",
            "Print #F, \"terminated\"",
            "Close #F",
            "End Sub")),
    ];

    private static readonly (string Name, string Source)[] Modules =
    [
        ("Tests", StandardModule("Tests",
            "Private Kept As Marker",
            "Public Sub Keep(ByVal Path As String)",
            "    Set Kept = New Marker",
            "    Kept.Path = Path",
            "End Sub",
            "Public Sub Hold()",
            "    Probe.Hold",
            "End Sub")),
    ];

    private static readonly string Program = StandardModule("Program", "Public Sub Main()", "End Sub");

    private static string NewMarks() => Path.Combine(Path.GetTempPath(), $"rdcore-close-{Guid.NewGuid():N}.txt");

    private static string[] Marks(string path) => File.Exists(path) ? [.. File.ReadAllLines(path).Select(line => line.Trim())] : [];

    private static HostRunSessionExecuteParams Run(string session, string procedure, params RunValue[] arguments)
        => new() { SessionId = session, ModuleName = "Tests", EntryPoint = procedure, Arguments = arguments };

    private static Task WithRunSessionsAsync(VBExecutionEngine engine, ProbeLibrary probe, Func<RunSessions, Task> inspect)
        => RunCoreForEngineAsync(engine, probe, inspect);

    private static async Task RunCoreForEngineAsync(VBExecutionEngine engine, ProbeLibrary probe, Func<RunSessions, Task> inspect)
    {
        using var pinned = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
        await ModuleWorkspace.WithRunSessionsAsync(Modules, Program, (_, runs) => inspect(runs), probe.Libraries, Classes);
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ARunSession_ClosedWithAnObjectAlive_RunsItsTerminate(VBExecutionEngine engine)
    {
        var marks = NewMarks();
        try
        {
            await WithRunSessionsAsync(engine, new ProbeLibrary(), async runs =>
            {
                var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);
                var kept = await runs.ExecuteAsync(Run(session, "Keep", new RunValue("String", marks)), CancellationToken.None).WaitAsync(Patience);
                Assert.AreEqual(ExecutionOutcome.Completed, kept.Outcome, kept.ErrorMessage);
                CollectionAssert.AreEqual(Array.Empty<string>(), Marks(marks), "nothing is let go of while the session is open");

                Assert.IsTrue(await runs.CloseAsync(session));

                CollectionAssert.AreEqual(new[] { "terminated" }, Marks(marks));
            });
        }
        finally
        {
            File.Delete(marks);
        }
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ARunSession_OfAShellThatWasComposedAgain_RunsItsTerminate_WhenTheHostNextHearsOfRunSessions(VBExecutionEngine engine)
    {
        var marks = NewMarks();
        try
        {
            await ModuleWorkspace.WithRunSessionsAsync(Modules, Program, async (shell, runs) =>
            {
                using var pinned = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
                var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);
                var kept = await runs.ExecuteAsync(Run(session, "Keep", new RunValue("String", marks)), CancellationToken.None).WaitAsync(Patience);
                Assert.AreEqual(ExecutionOutcome.Completed, kept.Outcome, kept.ErrorMessage);

                shell.Compose(shell.Composed!.Project, shell.Composed.WorkspaceRoot);
                _ = await runs.CloseAsync("none");

                CollectionAssert.AreEqual(new[] { "terminated" }, Marks(marks));
            }, new ProbeLibrary().Libraries, Classes);
        }
        finally
        {
            File.Delete(marks);
        }
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ARunSession_ClosedWhileAProgramRunsInIt_RunsNoTerminate(VBExecutionEngine engine)
    {
        var marks = NewMarks();
        var probe = new ProbeLibrary();
        try
        {
            await WithRunSessionsAsync(engine, probe, async runs =>
            {
                var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);
                var kept = await runs.ExecuteAsync(Run(session, "Keep", new RunValue("String", marks)), CancellationToken.None).WaitAsync(Patience);
                Assert.AreEqual(ExecutionOutcome.Completed, kept.Outcome, kept.ErrorMessage);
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
                CollectionAssert.AreEqual(Array.Empty<string>(), Marks(marks));
            });
        }
        finally
        {
            File.Delete(marks);
        }
    }
}
