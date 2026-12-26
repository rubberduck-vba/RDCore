using Microsoft.Extensions.Logging;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Workspace;
using System.Text.Json.Nodes;

namespace RDCore.Tests.Cli;

/// <summary>
/// A machine that owns its session lets go of what the program holds when it is disposed: the objects of its module variables run their
/// <c>Class_Terminate</c> while the session can still run code, as a reset runs it, before the session's own resources go. A host disposes an idle
/// machine, and the machines a run left behind, and an object that holds a file, or a connection, is let go of only by that Terminate.
/// </summary>
[TestClass]
public sealed class ProgramMachineDisposeTests
{
    // a cap on a hang, not a budget: each wait is on the invocation itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    // each Terminate appends its Tag to the file of its Path: what a program that held a file, or a connection, would give back.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Marker", ModuleWorkspace.ClassModule("Marker",
            "Public Path As String",
            "Public Tag As String",
            "Private Sub Class_Terminate()",
            "Dim F As Long",
            "F = FreeFile",
            "Open Path For Append As #F",
            "Print #F, Tag",
            "Close #F",
            "End Sub")),
        ("Faulty", ModuleWorkspace.ClassModule("Faulty",
            "Public Path As String",
            "Public Tag As String",
            "Private Sub Class_Terminate()",
            "On Error Resume Next",
            "Err.Raise 5",
            "Dim F As Long",
            "F = FreeFile",
            "Open Path For Append As #F",
            "Print #F, Tag",
            "Close #F",
            "End Sub")),
        ("Raising", ModuleWorkspace.ClassModule("Raising",
            "Private Sub Class_Terminate()",
            "Err.Raise 5",
            "End Sub")),
    ];

    private static readonly string Program = string.Join("\r\n",
        "Private First As Marker",
        "Private Second As Marker",
        "Private Odd As Faulty",
        "Private Bad As Raising",
        "Public Sub Main()",
        "End Sub",
        "Public Sub Hold(ByVal Path As String)",
        "Set First = New Marker",
        "First.Path = Path",
        "First.Tag = \"first\"",
        "End Sub",
        "Public Sub HoldTwo(ByVal Path As String)",
        "Hold Path",
        "Set Second = New Marker",
        "Second.Path = Path",
        "Second.Tag = \"second\"",
        "End Sub",
        "Public Sub HoldRecovering(ByVal Path As String)",
        "Hold Path",
        "Set Odd = New Faulty",
        "Odd.Path = Path",
        "Odd.Tag = \"odd\"",
        "End Sub",
        "Public Sub HoldRaising()",
        "Set Bad = New Raising",
        "End Sub",
        "Public Sub Finish()",
        "End",
        "End Sub",
        "");

    private static string NewMarks() => Path.Combine(Path.GetTempPath(), $"rdcore-dispose-{Guid.NewGuid():N}.txt");

    private static string[] Marks(string path)
        => File.Exists(path) ? [.. File.ReadAllLines(path).Select(line => line.Trim()).Order(StringComparer.Ordinal)] : [];

    private static Task<ProgramInvocationResult> Invoke(IProgramMachine machine, string procedure, string? path = null)
    {
        var arguments = new Dictionary<string, JsonNode?>();
        if (path is not null)
        {
            arguments["Path"] = JsonValue.Create(path);
        }

        return machine.InvokeAsync(new ProgramInvocation("Program", procedure, arguments), CancellationToken.None).WaitAsync(Patience);
    }

    // the machine of a session it owns, which a host disposes; the test inspects the session once it is disposed, and the engine runs the program.
    private static Task InspectAsync(VBExecutionEngine engine, Func<EnvironmentSessionProvider, ProgramMachine, Task> act)
        => ModuleWorkspace.InspectAsync(Classes, Program, async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            var machine = new ProgramMachine(provider, NSubstitute.Substitute.For<IErrorDetailsRecorder>(), ownsSession: true);
            await act(provider, machine);
        }, engine: engine);

    private static async Task Held(ProgramMachine machine, string procedure, string? path = null)
    {
        var held = await Invoke(machine, procedure, path);
        Assert.AreEqual(ExecutionOutcome.Completed, held.Outcome, held.ErrorMessage);
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ADisposedMachine_RunsTheTerminateOfTheObjectsItsProgramHolds(VBExecutionEngine engine)
        => InspectAsync(engine, async (_, machine) =>
        {
            var marks = NewMarks();
            try
            {
                await Held(machine, "HoldTwo", marks);
                CollectionAssert.AreEqual(Array.Empty<string>(), Marks(marks), "nothing is let go of while the machine lives");

                await machine.DisposeAsync();

                CollectionAssert.AreEqual(new[] { "first", "second" }, Marks(marks));
            }
            finally
            {
                File.Delete(marks);
            }
        });

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ADisposedMachine_RunsTheTerminateBeforeItLetsGoOfItsSession(VBExecutionEngine engine)
        => InspectAsync(engine, async (provider, machine) =>
        {
            var marks = NewMarks();
            try
            {
                await Held(machine, "Hold", marks);
                var session = provider.Session;

                await machine.DisposeAsync();

                // a Terminate that opens a file runs while the session can still open one, and the file is closed again once the session is let go of.
                CollectionAssert.AreEqual(new[] { "first" }, Marks(marks));
                Assert.IsFalse(session.Files.Open.Any(), "the files of the session are closed when it is let go of");
            }
            finally
            {
                File.Delete(marks);
            }
        });

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ATerminateThatRaisesUnhandled_WhileTheMachineIsDisposed_LeavesTheDisposeComplete(VBExecutionEngine engine)
        => InspectAsync(engine, async (provider, machine) =>
        {
            await Held(machine, "HoldRaising");

            await machine.DisposeAsync();

            await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => Invoke(machine, "Main"));
            Assert.IsFalse(provider.Session.Files.Open.Any());
        });

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ATerminateThatHandlesItsError_WhileTheMachineIsDisposed_LeavesTheOtherObjectsTerminated(VBExecutionEngine engine)
        => InspectAsync(engine, async (_, machine) =>
        {
            var marks = NewMarks();
            try
            {
                await Held(machine, "HoldRecovering", marks);

                await machine.DisposeAsync();

                CollectionAssert.AreEqual(new[] { "first", "odd" }, Marks(marks));
            }
            finally
            {
                File.Delete(marks);
            }
        });

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ADisposedMachine_DisposedAgain_RunsNoTerminateTwice(VBExecutionEngine engine)
        => InspectAsync(engine, async (_, machine) =>
        {
            var marks = NewMarks();
            try
            {
                await Held(machine, "Hold", marks);

                await machine.DisposeAsync();
                await machine.DisposeAsync();

                CollectionAssert.AreEqual(new[] { "first" }, Marks(marks));
            }
            finally
            {
                File.Delete(marks);
            }
        });

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task ADisposedMachine_WhoseProgramEnded_RunsNoTerminate(VBExecutionEngine engine)
        => InspectAsync(engine, async (_, machine) =>
        {
            var marks = NewMarks();
            try
            {
                await Held(machine, "Hold", marks);
                var ended = await Invoke(machine, "Finish");
                Assert.AreEqual(ExecutionOutcome.Halted, ended.Outcome, ended.ErrorMessage);
                CollectionAssert.AreEqual(Array.Empty<string>(), Marks(marks), "an End runs no Terminate");

                await machine.DisposeAsync();

                CollectionAssert.AreEqual(Array.Empty<string>(), Marks(marks), "what the End let go of is not let go of again");
            }
            finally
            {
                File.Delete(marks);
            }
        });
}

/// <summary>
/// A program that ends normally, as <c>rdc run</c> and a built program end one (<see cref="ProgramRunner"/>): the objects its
/// module variables hold run their <c>Class_Terminate</c> before the process is over, and what they print is the program's output.
/// </summary>
[TestClass]
public sealed class ProgramRunnerTerminateTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Announcer", ModuleWorkspace.ClassModule("Announcer",
            "Private Sub Class_Terminate()",
            "Debug.Print \"terminated\"",
            "End Sub")),
    ];

    private static readonly string Program = string.Join("\r\n",
        "Private Kept As Announcer",
        "Public Sub Main()",
        "If Kept Is Nothing Then Set Kept = New Announcer",
        "Debug.Print \"main\"",
        "End Sub",
        "");

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AProgramThatEndsNormally_RunsTheTerminateOfItsModuleVariables_AfterMain(VBExecutionEngine engine)
        => ModuleWorkspace.InspectAsync(Classes, Program, async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            var entry = ProgramRunner.EntryPointOf(provider.Session, ["Program"], null, out var refusal);
            Assert.IsNotNull(entry, refusal);
            var output = new StringWriter();

            var exit = await ProgramRunner.RunAsync(provider, entry.Value.Procedure, [], NSubstitute.Substitute.For<IErrorDetailsRecorder>(),
                output, new StringWriter(), false, CancellationToken.None);

            Assert.AreEqual(ProgramRunner.Completed, exit);
            var lines = output.ToString().Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim());
            CollectionAssert.AreEqual(new[] { "main", "terminated" }, lines.ToArray());
        }, engine: engine);

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AProgramThatAnUnhandledErrorEnds_RunsNoTerminate(VBExecutionEngine engine)
        => ModuleWorkspace.InspectAsync(Classes, string.Join("\r\n",
            "Private Kept As Announcer",
            "Public Sub Main()",
            "If Kept Is Nothing Then Set Kept = New Announcer",
            "Debug.Print \"main\"",
            "Err.Raise 5",
            "End Sub",
            ""), async (provider, first, _) =>
        {
            var entry = ProgramRunner.EntryPointOf(provider.Session, ["Program"], null, out var refusal);
            Assert.IsNotNull(entry, refusal);
            var output = new StringWriter();

            var exit = await ProgramRunner.RunAsync(provider, entry.Value.Procedure, [], NSubstitute.Substitute.For<IErrorDetailsRecorder>(),
                output, new StringWriter(), false, CancellationToken.None);

            Assert.AreEqual(ProgramRunner.Failed, exit);
            var lines = output.ToString().Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim());
            CollectionAssert.AreEqual(new[] { "main" }, lines.ToArray());
        }, engine: engine);
}

/// <summary>
/// What a session logs as it closes (<see cref="EnvironmentSessionProvider.DisposeAsync(IErrorDetailsRecorder, Action{IRuntimeSession})"/>): the number and
/// the place of an error a <c>Class_Terminate</c> leaves unhandled, and how many lines the objects printed; not their text or the error's description.
/// </summary>
[TestClass]
public sealed class SessionCloseLogTests
{
    private const string Text = "text-of-the-program";

    private static readonly string Program = ModuleWorkspace.StandardModule("Program",
        "Private Kept As Held",
        "Public Sub Main()",
        "Set Kept = New Held",
        "End Sub");

    // the lines the session logs while it is disposed, holding an object of the class whose source is given.
    private static async Task<List<(LogLevel Level, string Message)>> LoggedAsync(VBExecutionEngine engine, string source)
    {
        var logger = new RecordingLogger();
        await ModuleWorkspace.InspectAsync([("Held", source)], Program, async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            logger.Entries.Clear();

            await provider.DisposeAsync(NSubstitute.Substitute.For<IErrorDetailsRecorder>());
        }, engine: engine, logger: logger);
        return logger.Entries;
    }

    private static string Terminate(params string[] body)
        => ModuleWorkspace.ClassModule("Held", ["Private Sub Class_Terminate()", .. body, "End Sub"]);

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheLineLoggedAsASessionCloses_ForAnUnhandledError_SaysTheNumberAndThePlace(VBExecutionEngine engine)
    {
        var source = Terminate($"Err.Raise 1001, , \"{Text}\"");
        var line = Array.FindIndex(source.Split("\r\n"), each => each.StartsWith("Err.Raise", StringComparison.Ordinal)) + 1;

        var logged = await LoggedAsync(engine, source);

        var warning = logged.Single(entry => entry.Level == LogLevel.Warning).Message;
        StringAssert.Contains(warning, "error 1001 ");
        StringAssert.Contains(warning, $"in Held, line {line},");
        Assert.IsFalse(logged.Any(entry => entry.Message.Contains(Text)), warning);
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheLineLoggedAsASessionCloses_ForPrintedOutput_SaysHowManyLines(VBExecutionEngine engine)
    {
        var logged = await LoggedAsync(engine, Terminate($"Debug.Print \"{Text}\"", $"Debug.Print \"{Text}\""));

        var information = logged.Single(entry => entry.Level == LogLevel.Information).Message;
        StringAssert.Contains(information, "printed 2 line(s)");
        Assert.IsFalse(logged.Any(entry => entry.Message.Contains(Text)), information);
    }

    private sealed class RecordingLogger : ILogger<EnvironmentSessionProvider>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
