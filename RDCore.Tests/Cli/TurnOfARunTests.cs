using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.External.Automation;
using RDCore.Parsing;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// However a program starts, and however it ends, a call it makes lets in the event that the call raises on another thread, and waits for: the program's turn is
/// its thread's to give up (<see cref="SessionTurn.RunProgramHere"/>).
/// </summary>
[TestClass]
public sealed class TurnOfARunTests
{
    private static readonly LibraryDescription Rig = new()
    {
        Name = "Rig",
        Classes =
        [
            new ClassDescription
            {
                Name = "Valve",
                ProgId = "Rig.Valve",
                IsCreatable = true,
                Members = [new MemberDescription { Name = "Tap", Kind = MemberKind.Method, Type = "String" }],
            },
        ],
    };

    // a server whose calls, from when it is given the session's turn, each raise an event on a thread of its own and return once it is handled.
    private sealed class RaisingServer : IAutomationServer
    {
        public ISessionTurn? Turn { get; set; }

        /// <summary>
        /// What each object let go of found: whether the event raised meanwhile was handled.
        /// </summary>
        public List<string> LetGo { get; } = [];

        public bool IsAvailable => true;

        // the wait is over as the event is handled. The bound is only for an event that never is: the call returns then, and says so, and the test fails.
#pragma warning disable VSTHRD002
        private string Raised()
            => Turn is not { } turn ? "no event"
                : Task.Factory.StartNew(() => turn.RunEvent(() => { }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                    .Wait(TimeSpan.FromMinutes(1)) ? "handled" : "never handled";
#pragma warning restore VSTHRD002

        public object CreateObject(string progId) => new();

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture) => Raised();

        public string? ClassNameOf(object target) => "Rig.Valve";

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink)
        {
        }

        public void Unadvise(object source)
        {
        }

        public void Release(object handle) => LetGo.Add(Raised());
    }

    private static string[] Lines(IEnumerable<string> output) => [.. output.Select(line => line.Trim())];

    // the program has run once, with no event raised, to its end or to its Stop: the test goes on from there with a server that raises them.
    private static Task WithProgramAsync(
        string[] program, bool debug, Func<EnvironmentSessionProvider, RaisingServer, Func<Task<ExecuteResult>>, Task> test,
        params (string Name, string Source)[] classes)
    {
        var server = new RaisingServer();
        return InspectAsync(classes, StandardModule("Program", program), (provider, first, again) =>
        {
            Assert.AreEqual(program.Contains("Stop") ? ExecutionOutcome.Suspended : ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            server.LetGo.Clear();
            server.Turn = provider.Session.Turn;
            return test(provider, server, again);
        }, debug: debug, libraries: new WorkspaceLibraries(["Rig"], new InMemoryLibrarySource(Rig), server));
    }

    private static readonly string[] Taps = ["Public Sub Main()", "Dim V As Rig.Valve", "Set V = New Rig.Valve", "Debug.Print V.Tap()", "End Sub"];

    [TestMethod]
    [DataRow(false, DisplayName = "run")]
    [DataRow(true, DisplayName = "run under a debugger")]
    public Task ACallOfAProgram_LetsInTheEventItRaises(bool debug)
        => WithProgramAsync(Taps, debug, async (_, _, again) =>
        {
            var ran = await again().WaitAsync(AnswerGuard);

            Assert.AreEqual(ExecutionOutcome.Completed, ran.Outcome, ran.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "handled" }, Lines(ran.Output));
        });

    // a host that serves the program's procedures, as a test runner or a site does.
    [TestMethod]
    public Task ACallOfAProcedureAHostInvokes_LetsInTheEventItRaises()
        => WithProgramAsync(Taps, debug: false, async (provider, _, _) =>
        {
            var entry = ProgramRunner.EntryPointOf(provider.Session, ["Program"], new ProjectBuild { EntryPoint = "Program.Main" }, out var refusal);
            Assert.IsNotNull(entry, refusal);
            var pipeline = RuntimeExecutionPipeline.Create(
                provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>(), CancellationToken.None, outside: provider.Outside);

            var ran = await provider.Execution.InvokeAsync(pipeline, entry.Value.Procedure, (session, calls) =>
            {
                _ = calls.TryCall(session, entry.Value.Procedure, [], out _);
                return null;
            }, CancellationToken.None).WaitAsync(AnswerGuard);

            Assert.AreEqual(ExecutionOutcome.Completed, ran.Outcome, ran.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "handled" }, Lines(ran.Output));
        });

    [TestMethod]
    public Task ACallOfAStatementTypedAtAStop_AndOneOfTheProgramResumed_LetInTheEventsTheyRaise()
        => WithProgramAsync(
            ["Private Held As Rig.Valve", "Public Sub Main()", "Set Held = New Rig.Valve", "Stop", "Debug.Print Held.Tap()", "End Sub"], debug: true,
            async (provider, _, _) =>
            {
                // the statement the language server makes of a line of the Immediate window: the one statement of a procedure written for the purpose.
                var statement = new ModuleParser().Parse(new Uri("file:///c:/ws/Execute.bas"), "Public Sub E()\r\nDebug.Print Held.Tap()\r\nEnd Sub\r\n")
                    .SyntaxTree!.Children.SelectMany(member => member.Children).OfType<StatementNode>().Single();
                var typed = await new HostDebugExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>())
                    .Handle(new HostDebugExecuteParams { FrameId = 0, Json = PlatformJson.Serialize<SyntaxNode>(statement) }, CancellationToken.None).WaitAsync(AnswerGuard);
                var resumed = await new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
                    .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(AnswerGuard);

                Assert.IsTrue(typed.Success, typed.Error);
                CollectionAssert.AreEqual(new[] { "handled" }, Lines(typed.Output));
                Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
                CollectionAssert.AreEqual(new[] { "handled" }, Lines(resumed.Output));
            });

    [TestMethod]
    public Task ACallOfATerminateThatAResetRuns_LetsInTheEventItRaises()
        => WithProgramAsync(
            ["Private Held As Holder", "Public Sub Main()", "Set Held = New Holder", "End Sub"], debug: false,
            async (provider, _, _) =>
            {
                var reset = await provider.ReleaseAsync(Substitute.For<IErrorDetailsRecorder>(), CancellationToken.None).WaitAsync(AnswerGuard);

                Assert.AreEqual(ExecutionOutcome.Completed, reset.Outcome, reset.ErrorMessage);
                CollectionAssert.AreEqual(new[] { "handled" }, Lines(reset.Output));
            },
            ("Holder", ClassModule("Holder",
                "Private V As Rig.Valve",
                "Private Sub Class_Initialize()",
                "Set V = New Rig.Valve",
                "End Sub",
                "Private Sub Class_Terminate()",
                "Debug.Print V.Tap()",
                "End Sub")));

    // the objects of a program that is over are let go of on the thread of the request that ends it, or that waited for its end.
    [TestMethod]
    [DataRow(false, DisplayName = "the program runs End")]
    [DataRow(true, DisplayName = "the debugger ends the program at its stop")]
    public Task LettingGoOfAnObject_AsAProgramEnds_LetsInTheEventItRaises(bool byTheDebugger)
        => WithProgramAsync(
            ["Private Held As Rig.Valve", "Public Sub Main()", "Set Held = New Rig.Valve", "Stop", "End", "End Sub"], debug: true,
            async (provider, server, _) =>
            {
                if (byTheDebugger)
                {
                    var ended = await Task.Run(() => new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams { Wipe = true }, CancellationToken.None))
                        .WaitAsync(AnswerGuard);
                    Assert.IsTrue(ended.Acted);
                }
                else
                {
                    var resumed = await new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
                        .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(AnswerGuard);
                    Assert.AreEqual(ExecutionOutcome.Halted, resumed.Outcome, resumed.ErrorMessage);
                }

                CollectionAssert.AreEqual(new[] { "handled" }, server.LetGo);
            });
}
