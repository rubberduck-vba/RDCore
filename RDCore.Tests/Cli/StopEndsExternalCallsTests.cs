using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Workspace;
using RDCore.Tests.External;
using RDCore.Tests.Runtime.Libraries;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A program that is ended while it waits for a call to the external host that does not return, an automation server's or a <c>Declare</c>d procedure's, is
/// ended with the call: it says no error, none of its code runs, and its next run has an external host of its own.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class StopEndsExternalCallsTests
{
    private const string Member = "s.Wait";
    private const string Creation = "Set s = CreateObject(\"Lab.Held\")";
    private const string Declared = "Hang";

    private static WorkspaceLibraries LibrariesOf(HeldExternalHost external)
        => new([], new InMemoryLibrarySource(), Outside: external.World);

    private static string Program(string call, string onError = "") => StandardModule("Program",
        "Option Explicit",
        "Private Declare PtrSafe Sub Hang Lib \"held\" ()",
        "Public Runs As Long",
        "Public Sub Main()",
        "Dim s As Object",
        onError,
        "Runs = Runs + 1",
        "Set s = CreateObject(\"Lab.Thing\")",
        "Debug.Print \"before \" & Runs",
        call,
        "Debug.Print \"after\"",
        "Exit Sub",
        "Failed:",
        "Debug.Print \"handled\"",
        "End Sub");

    private static string OutputOf(ExecuteResult result) => string.Join("|", result.Output.Select(line => line.Trim()));

    private static Task<DebugAck> EndAsync(EnvironmentSessionProvider provider, bool wipe = false)
        => new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams { Wipe = wipe }, CancellationToken.None);

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, Member, "")]
    [DataRow(VBExecutionEngine.Interpreter, Member, "On Error Resume Next")]
    [DataRow(VBExecutionEngine.Interpreter, Member, "On Error GoTo Failed")]
    [DataRow(VBExecutionEngine.Interpreter, Creation, "On Error Resume Next")]
    [DataRow(VBExecutionEngine.Interpreter, Declared, "")]
    [DataRow(VBExecutionEngine.Interpreter, Declared, "On Error Resume Next")]
    [DataRow(VBExecutionEngine.Interpreter, Declared, "On Error GoTo Failed")]
    [DataRow(VBExecutionEngine.Compiled, Member, "")]
    [DataRow(VBExecutionEngine.Compiled, Member, "On Error Resume Next")]
    [DataRow(VBExecutionEngine.Compiled, Member, "On Error GoTo Failed")]
    [DataRow(VBExecutionEngine.Compiled, Creation, "On Error Resume Next")]
    [DataRow(VBExecutionEngine.Compiled, Declared, "")]
    [DataRow(VBExecutionEngine.Compiled, Declared, "On Error Resume Next")]
    [DataRow(VBExecutionEngine.Compiled, Declared, "On Error GoTo Failed")]
    public async Task ACallThatDoesNotReturn_EndsWithTheProgram_WhichSaysNoError_AndRunsNothingMore(VBExecutionEngine engine, string call, string onError)
    {
        using var external = new HeldExternalHost();
        await InspectAsync([], Program(call, onError), async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            external.Holds = true;
            var running = runAgain();
            await external.Called.Task.WaitAsync(AnswerGuard);
            var ending = EndAsync(provider);
            await external.Clock.Armed.Task.WaitAsync(AnswerGuard);
            Assert.IsFalse(running.IsCompleted, "the call has its grace to return");
            external.Clock.PassTheGrace();

            var result = await running.WaitAsync(AnswerGuard);
            Assert.IsTrue((await ending.WaitAsync(AnswerGuard)).Acted);
            Assert.AreEqual(ExecutionOutcome.Halted, result.Outcome, result.ErrorMessage);
            Assert.AreEqual(0, result.ErrorNumber);
            Assert.AreEqual("before 2", OutputOf(result));
            await external.Stopped.Task.WaitAsync(AnswerGuard);

            external.Holds = false;
            var next = await runAgain().WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Completed, next.Outcome, next.ErrorMessage);
            Assert.AreEqual("before 3|after", OutputOf(next));
            Assert.AreEqual(2, external.Host.Running?.Number, "the next run's calls are made by another host");
        }, debug: true, libraries: LibrariesOf(external), engine: engine);
    }

    [TestMethod]
    [DataRow(Member)]
    [DataRow(Declared)]
    public async Task ACallThatDoesNotReturn_EndsWithTheProgram_AndTheSessionIsWipedWhenTheEndAsksForIt(string call)
    {
        using var external = new HeldExternalHost();
        await InspectAsync([], Program(call), async (provider, _, runAgain) =>
        {
            external.Holds = true;
            var running = runAgain();
            await external.Called.Task.WaitAsync(AnswerGuard);
            var ending = EndAsync(provider, wipe: true);
            await external.Clock.Armed.Task.WaitAsync(AnswerGuard);
            external.Clock.PassTheGrace();
            Assert.AreEqual(ExecutionOutcome.Halted, (await running.WaitAsync(AnswerGuard)).Outcome);
            _ = await ending.WaitAsync(AnswerGuard);

            external.Holds = false;
            Assert.AreEqual("before 1|after", OutputOf(await runAgain().WaitAsync(AnswerGuard)));
        }, debug: true, libraries: LibrariesOf(external));
    }

    // a call that returns during the grace: the program stops before its next instruction, and the host stays with what it holds.
    [TestMethod]
    [DataRow(Member)]
    [DataRow(Declared)]
    public async Task ACallThatReturnsDuringTheGrace_LeavesTheHostRunning(string call)
    {
        using var external = new HeldExternalHost();
        await InspectAsync([], Program(call), async (provider, _, runAgain) =>
        {
            external.Holds = true;
            var running = runAgain();
            await external.Called.Task.WaitAsync(AnswerGuard);
            var ending = EndAsync(provider);
            await external.Clock.Armed.Task.WaitAsync(AnswerGuard);
            external.Let.Set();

            var result = await running.WaitAsync(AnswerGuard);
            _ = await ending.WaitAsync(AnswerGuard);
            external.Clock.PassTheGrace();
            Assert.AreEqual(ExecutionOutcome.Halted, result.Outcome, result.ErrorMessage);
            Assert.AreEqual("before 2", OutputOf(result));
            Assert.AreEqual(1, external.Host.Running?.Number);
        }, debug: true, libraries: LibrariesOf(external), engine: VBExecutionEngine.Interpreter);
    }

    [TestMethod]
    [DataRow(Member)]
    [DataRow(Declared)]
    public async Task ACallThatDoesNotReturn_IsNotEndedByAPause(string call)
    {
        using var external = new HeldExternalHost();
        await InspectAsync([], Program(call), async (provider, _, runAgain) =>
        {
            external.Holds = true;
            var running = runAgain();
            await external.Called.Task.WaitAsync(AnswerGuard);
            var paused = await new HostDebugPauseHandler(provider).Handle(new HostDebugPauseParams(), CancellationToken.None).WaitAsync(AnswerGuard);

            Assert.IsTrue(paused.Acted);
            Assert.AreEqual(0, external.Clock.Pending, "nothing is to end the call");
            external.Let.Set();
            Assert.AreEqual(ExecutionOutcome.Suspended, (await running.WaitAsync(AnswerGuard)).Outcome);
            Assert.AreEqual(1, external.Host.Running?.Number);
            _ = await EndAsync(provider).WaitAsync(AnswerGuard);
        }, debug: true, libraries: LibrariesOf(external), engine: VBExecutionEngine.Interpreter);
    }

    // a run that is not under a debugger is ended by its request, as Ctrl+C ends rdc run: it is interrupted, whatever handler it has.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, Member)]
    [DataRow(VBExecutionEngine.Interpreter, Declared)]
    [DataRow(VBExecutionEngine.Compiled, Member)]
    [DataRow(VBExecutionEngine.Compiled, Declared)]
    public async Task ACallThatDoesNotReturn_EndsWithARunWhoseRequestIsCancelled(VBExecutionEngine engine, string call)
    {
        using var external = new HeldExternalHost { Holds = true };
        var passed = external.Clock.Armed.Task.ContinueWith(_ => external.Clock.PassTheGrace(), TaskScheduler.Default);
        await InspectAsync([], Program(call, "On Error Resume Next"), async (_, first, runAgain) =>
        {
            await passed.WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Interrupted, first.Outcome, first.ErrorMessage);
            Assert.AreEqual("before 1", OutputOf(first));

            external.Holds = false;
            Assert.AreEqual(ExecutionOutcome.Completed, (await runAgain().WaitAsync(AnswerGuard)).Outcome);
            Assert.AreEqual(2, external.Host.Running?.Number);
        }, cancelWhen: _ => external.Called.Task, libraries: LibrariesOf(external), engine: engine);
    }

    // the runs of a host that serves the program's procedures (a test run, a composed program's requests) share the external host with one another: a
    // cancelled one waits for its call, and takes nothing from the others.
    [TestMethod]
    public async Task ACallThatDoesNotReturn_IsNotEndedByTheCancellationOfAnInvocation()
    {
        using var external = new HeldExternalHost();
        await InspectAsync([], Program(Member), async (provider, _, _) =>
        {
            var entry = ProgramRunner.EntryPointOf(provider.Session, ["Program"], new ProjectBuild { EntryPoint = "Program.Main" }, out var refusal);
            Assert.IsNotNull(entry, refusal);
            using var request = new CancellationTokenSource();
            var pipeline = RuntimeExecutionPipeline.Create(
                provider.Session, provider.Image, Substitute.For<IErrorDetailsRecorder>(), request.Token, outside: provider.Outside);
            external.Holds = true;
            var running = provider.Execution.InvokeAsync(pipeline, entry.Value.Procedure, (session, calls) =>
            {
                _ = calls.TryCall(session, entry.Value.Procedure, [], out _);
                return null;
            }, request.Token);
            await external.Called.Task.WaitAsync(AnswerGuard);

            await request.CancelAsync();

            Assert.AreEqual(0, external.Clock.Pending, "nothing is to end the call");
            Assert.IsFalse(running.IsCompleted);
            external.Let.Set();
            _ = await running.WaitAsync(AnswerGuard);
            Assert.AreEqual(1, external.Host.Running?.Number);
        }, libraries: LibrariesOf(external));
    }

    // the real external host, in a function of Windows that never returns: it signals the test's event as it starts to wait on one that nobody signals.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [OSCondition(OperatingSystems.Windows)]
    public async Task AFunctionThatNeverReturns_EndsWithTheProgram_AndSoDoesTheProcessThatCalledIt()
    {
        var name = $"RDCore.Tests.{Guid.NewGuid():N}";
        using var waiting = new EventWaitHandle(initialState: false, EventResetMode.ManualReset, name);
        using var host = ExternalHosts.New();
        var program = StandardModule("Program",
            "Option Explicit",
            "Private Declare PtrSafe Function OpenEventA Lib \"kernel32\" (ByVal access As Long, ByVal inherit As Long, ByVal name As String) As LongPtr",
            "Private Declare PtrSafe Function CreateEventA Lib \"kernel32\" (ByVal attributes As LongPtr, ByVal manual As Long, ByVal initial As Long, ByVal name As LongPtr) As LongPtr",
            "Private Declare PtrSafe Function SignalObjectAndWait Lib \"kernel32\" (ByVal signalled As LongPtr, ByVal waited As LongPtr, ByVal milliseconds As Long, ByVal alertable As Long) As Long",
            "Private Declare PtrSafe Function GetCurrentProcessId Lib \"kernel32\" () As Long",
            "Public Runs As Long",
            "Public Sub Main()",
            "Runs = Runs + 1",
            "Debug.Print GetCurrentProcessId()",
            $"If Runs = 2 Then SignalObjectAndWait OpenEventA(2, 0, \"{name}\"), CreateEventA(0, 1, 0, 0), -1, 0",
            "End Sub");
        await InspectAsync([], program, async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            using var process = System.Diagnostics.Process.GetProcessById(int.Parse(OutputOf(first), System.Globalization.CultureInfo.InvariantCulture));
            var running = runAgain();
            Assert.IsTrue(await Task.Run(() => waiting.WaitOne(AnswerGuard)), "the function was not called");

            Assert.IsTrue((await EndAsync(provider).WaitAsync(AnswerGuard)).Acted);
            var result = await running.WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Halted, result.Outcome, result.ErrorMessage);
            await process.WaitForExitAsync().WaitAsync(AnswerGuard);

            var next = await runAgain().WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Completed, next.Outcome, next.ErrorMessage);
            Assert.AreNotEqual(OutputOf(first), OutputOf(next), "the next run's calls are made by another process");
        }, debug: true, libraries: new WorkspaceLibraries([], new InMemoryLibrarySource(), Outside: ExternalHosts.WorldOf(host)));
    }
}
