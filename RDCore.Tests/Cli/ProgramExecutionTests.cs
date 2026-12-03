using Microsoft.Extensions.Logging.Abstractions;
using RDCore.Runtime.Support.Host;
using RDCore.CLI.Host.Handlers;
using RDCore.Parsing;
using RDCore.Runtime.Execution;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Platform.Components;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;

namespace RDCore.Tests.Cli;

/// <summary>
/// The host owns the program that runs in its session: under a debugger a <c>Stop</c> suspends it and the request that ran it answers so, a resume goes on from
/// there, and nothing that would wreck a program that waits is let through.
/// </summary>
[TestClass]
public sealed class ProgramExecutionTests
{
    private static readonly (string Name, string Source)[] NoClasses = [];

    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private static string Program(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static Task<ExecuteResult> Resume(EnvironmentSessionProvider provider, StepKind? step = null)
        => new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
            .Handle(new HostDebugResumeParams { Step = step }, CancellationToken.None).WaitAsync(Patience);

    private static Task<DebugAck> Pause(EnvironmentSessionProvider provider)
        => new HostDebugPauseHandler(provider).Handle(new HostDebugPauseParams(), CancellationToken.None).WaitAsync(Patience);

    private static Task<DebugAck> Terminate(EnvironmentSessionProvider provider, bool wipe = false)
        => new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams { Wipe = wipe }, CancellationToken.None).WaitAsync(Patience);

    private static Task<DiscardResult> Discard(EnvironmentSessionProvider provider, bool endProgram)
        => new HostDiscardHandler(provider, NSubstitute.Substitute.For<IProjectAnalysisSessions>(),
            NullLogger<HostDiscardHandler>.Instance).Handle(new HostDiscardParams
        {
            ModuleUri = new Uri(provider.Image.Fingerprints().Keys.Single(), UriKind.Absolute),
            ModuleName = "Program",
            EndProgram = endProgram,
        }, CancellationToken.None).WaitAsync(Patience);

    private static string[] Lines(ExecuteResult result) => [.. result.Output.Select(line => line.Trim())];

    // what came of a run of Main, whatever it was.
    private static async Task<ExecuteResult> RanAsync(params string[] body)
    {
        ExecuteResult? ran = null;
        await ModuleWorkspace.InspectAsync(NoClasses, Program(["Public Sub Main()", .. body, "End Sub"]), (_, result, _) =>
        {
            ran = result;
            return Task.CompletedTask;
        });
        return ran!;
    }

    // what a run-time error says beyond its description is the result's ErrorVerbose, and the description stays Err.Description's: a For Each over an
    // array that was never given bounds says why there is nothing to enumerate.
    [TestMethod]
    public async Task ARunTimeErrorThatSaysMoreThanItsDescription_SaysItInErrorVerbose()
    {
        var result = await RanAsync("    Dim items() As Long, item As Variant", "    For Each item In items", "    Next");

        Assert.AreEqual((ExecutionOutcome.RuntimeError, 92), (result.Outcome, result.ErrorNumber), result.ErrorMessage);
        Assert.AreEqual(RDCore.Runtime.Exceptions.VBForEach_ArrayNotInitialized_Verbose, result.ErrorVerbose);
        Assert.AreNotEqual(result.ErrorVerbose, result.ErrorMessage, "the description is not the verbose text");
    }

    // a run that ends with no run-time error says why in its message, and has no verbose text: a Stop that no debugger waits at ends it.
    [TestMethod]
    public async Task ARunThatEndsWithNoRunTimeError_HasNoErrorVerbose()
    {
        var result = await RanAsync("    Stop");

        Assert.AreEqual((ExecutionOutcome.Interrupted, 0), (result.Outcome, result.ErrorNumber), result.ErrorMessage);
        Assert.AreNotEqual(string.Empty, result.ErrorMessage, "the run says why it ended");
        Assert.IsNull(result.ErrorVerbose, result.ErrorVerbose);
    }

    // a program's own Err.Raise says its description and nothing more: that the program raised it is what its code says (VBA), not a line under it.
    [TestMethod]
    public async Task AProgramsOwnErrRaise_SaysItsDescription_AndNothingUnderIt()
        => await AProgramsOwnError_SaysItsDescription_AndNothingUnderIt("    Err.Raise 5");

    // and so does its Error statement, which raises the same error.
    [TestMethod]
    public async Task AProgramsOwnErrorStatement_SaysItsDescription_AndNothingUnderIt()
        => await AProgramsOwnError_SaysItsDescription_AndNothingUnderIt("    Error 5");

    private static async Task AProgramsOwnError_SaysItsDescription_AndNothingUnderIt(string raise)
    {
        var result = await RanAsync(raise);

        Assert.AreEqual((ExecutionOutcome.RuntimeError, 5, "VBA00005"), (result.Outcome, result.ErrorNumber, result.ErrorCode), result.ErrorMessage);
        Assert.AreEqual(VBRuntimeErrorInfo.GetErrorString(VBRuntimeErrorId.InvalidProcedureCallOrArgument), result.ErrorMessage, "the usual description");
        Assert.IsNull(result.ErrorVerbose, result.ErrorVerbose);
    }

    // the program goes on, as the session's execution says when its state changes.
    private static Task GoesOnAsync(EnvironmentSessionProvider provider) => ModuleWorkspace.WhenRunning(provider).WaitAsync(Patience);

    private static Task DebugAsync(string program, Func<EnvironmentSessionProvider, ExecuteResult, Func<Task<ExecuteResult>>, Task> test,
        Func<EnvironmentSessionProvider, Task>? cancelWhen = null)
        => ModuleWorkspace.InspectAsync(NoClasses, program, test, cancelWhen, debug: true);

    // the program has started: a cancellation of its request is a break of a program that runs.
    private static Task Running(EnvironmentSessionProvider provider) => ModuleWorkspace.WhenRunning(provider);

    private static readonly string Stopping = Program(
        "Public Total As Long",
        "Public Sub Main()",
        "    Debug.Print \"start\"",
        "    Total = Total + 1",
        "    Stop",
        "    Total = Total + 10",
        "    Debug.Print \"end\"",
        "End Sub");

    private static readonly string Looping = Program(
        "Public Total As Long",
        "Public Sub Main()",
        "    Do While True",
        "        Total = Total + 1",
        "    Loop",
        "End Sub");

    // ---- suspending and resuming ----

    [TestMethod]
    public async Task AStop_UnderADebugger_SuspendsTheProgram_AndTheRequestSaysWhere()
        => await DebugAsync(Stopping, (provider, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);
            Assert.AreEqual(4, result.ErrorLine, "the Stop");
            CollectionAssert.AreEqual(new[] { "start" }, Lines(result));
            Assert.AreEqual(ProgramState.Suspended, provider.Execution.State);
            Assert.AreEqual(1, provider.Session.CallStack.Depth);
            return Task.CompletedTask;
        });

    [TestMethod]
    public async Task AResume_GoesOnFromTheStop_AndAnswersWhatTheProgramPrintedSince()
        => await DebugAsync(Stopping, async (provider, _, _) =>
        {
            var resumed = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "end" }, Lines(resumed));
            Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
            Assert.AreEqual(0, provider.Session.CallStack.Depth);
        });

    [TestMethod]
    public async Task AStep_AnswersWhereTheProgramWaitsNext()
        => await DebugAsync(Stopping, async (provider, _, _) =>
        {
            var next = await Resume(provider, StepKind.Over);

            Assert.AreEqual(ExecutionOutcome.Suspended, next.Outcome, next.ErrorMessage);
            Assert.AreEqual(5, next.ErrorLine, "before Total = Total + 10");
            Assert.AreEqual(ProgramState.Suspended, provider.Execution.State);
        });

    [TestMethod]
    public async Task AResume_WithNoProgramThatWaits_IsRefused()
        => await DebugAsync(Program("Public Sub Main()", "End Sub"), async (provider, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome);

            var resumed = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Refused, resumed.Outcome);
        });

    [TestMethod]
    public async Task AStop_NotUnderADebugger_StillEndsTheRun()
        => await ModuleWorkspace.InspectAsync(NoClasses, Stopping, (provider, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Interrupted, result.Outcome, result.ErrorMessage);
            Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
            return Task.CompletedTask;
        });

    // ---- running again ----

    [TestMethod]
    public async Task ARun_WhileTheProgramWaits_StartsItOverFromTheTop()
        => await DebugAsync(Stopping, async (provider, _, runAgain) =>
        {
            var again = await runAgain().WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.Suspended, again.Outcome, again.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "start" }, Lines(again), "from the top, and not from the Stop");
            Assert.AreEqual(1, provider.Session.CallStack.Depth, "the activations of the program that waited are gone");
            Assert.AreEqual(ProgramState.Suspended, provider.Execution.State);
        });

    [TestMethod]
    public async Task ARun_WhileAProgramRuns_IsRefused()
        => await DebugAsync(Looping, async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, first.Outcome, "the cancellation of the request is a break");

            var running = Resume(provider);
            await GoesOnAsync(provider);

            var refused = await runAgain().WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.Refused, refused.Outcome);
            Assert.IsTrue((await Terminate(provider)).Acted);
            Assert.AreEqual(ExecutionOutcome.Halted, (await running).Outcome);
        }, cancelWhen: Running);

    // ---- pausing ----

    [TestMethod]
    public async Task APause_StopsTheProgramThatRuns_AndTheRequestThatRanItAnswersSuspended()
        => await DebugAsync(Looping, async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, first.Outcome);
            var running = Resume(provider);
            await GoesOnAsync(provider);

            var ack = await Pause(provider);
            var paused = await running;

            Assert.IsTrue(ack.Acted);
            Assert.AreEqual(ExecutionOutcome.Suspended, paused.Outcome, paused.ErrorMessage);
            Assert.AreEqual(ProgramState.Suspended, provider.Execution.State);
            Assert.IsTrue((await Terminate(provider)).Acted);
        }, cancelWhen: Running);

    [TestMethod]
    public async Task APause_WithNoProgram_ActsOnNothing()
        => await DebugAsync(Program("Public Sub Main()", "End Sub"), async (provider, _, _) => Assert.IsFalse((await Pause(provider)).Acted));

    // ---- terminating ----

    [TestMethod]
    public async Task ATerminate_EndsTheProgramThatWaits_AndKeepsWhatItMade()
        => await DebugAsync(Stopping, async (provider, _, _) =>
        {
            var ack = await Terminate(provider);

            Assert.IsTrue(ack.Acted);
            Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
            Assert.AreEqual(0, provider.Session.CallStack.Depth);
            Assert.IsNull(provider.Session.Halt.Gate);
        });

    [TestMethod]
    public async Task ATerminate_ThatWipes_LeavesNothingOfTheProgram()
        => await DebugAsync(Stopping, async (provider, _, runAgain) =>
        {
            Assert.IsTrue((await Terminate(provider, wipe: true)).Acted);

            var again = await runAgain().WaitAsync(Patience);

            CollectionAssert.AreEqual(new[] { "start" }, Lines(again));
            Assert.IsTrue((await Terminate(provider)).Acted);
        });

    [TestMethod]
    public async Task ATerminate_WithNoProgram_ActsOnNothing()
        => await DebugAsync(Program("Public Sub Main()", "End Sub"), async (provider, _, _) => Assert.IsFalse((await Terminate(provider)).Acted));

    // ---- what would wreck a program that waits ----

    [TestMethod]
    public async Task ADiscard_OfAModule_WhileTheProgramWaits_KeepsTheModule()
        => await DebugAsync(Stopping, async (provider, _, _) =>
        {
            var discarded = await Discard(provider, endProgram: false);

            Assert.AreEqual(0, discarded.Discarded);
            Assert.AreEqual(ProgramState.Suspended, provider.Execution.State);
            Assert.AreEqual(ExecutionOutcome.Completed, (await Resume(provider)).Outcome, "the code it runs is still there");
        });

    [TestMethod]
    public async Task ADiscard_ThatEndsTheProgram_EndsItAndWipesTheSession()
        => await DebugAsync(Stopping, async (provider, _, _) =>
        {
            var discarded = await Discard(provider, endProgram: true);

            Assert.IsGreaterThan(0, discarded.Discarded);
            Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
            Assert.AreEqual(0, provider.Session.CallStack.Depth);
        });

    // ---- source changed while the program waited ----

    [TestMethod]
    public async Task AResume_AfterTheCodeChanged_IsRefused_AndTheProgramStillWaits()
        => await DebugAsync(Stopping, async (provider, _, _) =>
        {
            var module = new Uri(provider.Image.Fingerprints().Keys.Single());
            var original = provider.Image.ToArray();

            // what the analysis pass does when the document is edited: the module is loaded again, as something else.
            provider.Image.Load(module, original.Take(0));
            var refused = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Refused, refused.Outcome);
            StringAssert.Contains(refused.ErrorMessage, "changed");
            Assert.AreEqual(ProgramState.Suspended, provider.Execution.State);

            // and undone: the code is the code it was suspended with, and the program goes on.
            provider.Image.Load(module, original);
            var resumed = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
        });

    [TestMethod]
    public async Task AResume_AfterAnotherModuleWasLoaded_GoesOn()
        => await DebugAsync(Stopping, async (provider, _, _) =>
        {
            provider.Image.Load(new Uri("file:///c:/ws/Other.bas#Other"), []);

            Assert.AreEqual(ExecutionOutcome.Completed, (await Resume(provider)).Outcome);
        });

    // what the analysis pass does with an edit of the document: the module is parsed again and its code loaded again.
    private static void Reload(EnvironmentSessionProvider provider, string source)
    {
        var parse = new RDCore.Parsing.ModuleParser().Parse(new Uri(Path.Combine(ModuleWorkspace.Root, "Program.bas")), source);
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", RDCore.SDK.Model.Symbols.GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsEmpty(new ModuleLoader(provider.Session, provider.Image, NSubstitute.Substitute.For<RDCore.Runtime.Semantics.IErrorDetailsRecorder>()).Load(module!, parse));
    }

    [TestMethod]
    public async Task AResume_AfterABlankLineWasInsertedAboveTheCode_GoesOn()
        => await DebugAsync(Stopping, async (provider, _, _) =>
        {
            Reload(provider, "\r\n" + Stopping);

            Assert.AreEqual(ExecutionOutcome.Completed, (await Resume(provider)).Outcome);
        });

    [TestMethod]
    public async Task AResume_AfterAStatementWasEdited_GoesOnInTheEditedCode()
        => await DebugAsync(Stopping, async (provider, _, _) =>
        {
            Reload(provider, Stopping.Replace("\"end\"", "\"edited\""));

            var resumed = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "edited" }, Lines(resumed));
        });

    [TestMethod]
    public async Task AResume_AfterACommentWasEdited_GoesOn()
        => await DebugAsync(Stopping.Replace("    Stop", "    ' look here\r\n    Stop"), async (provider, _, _) =>
        {
            Reload(provider, Stopping.Replace("    Stop", "    ' look over there, instead\r\n    Stop"));

            Assert.AreEqual(ExecutionOutcome.Completed, (await Resume(provider)).Outcome);
        });

    [TestMethod]
    public void TheFingerprintsOfNoCode_AreNone()
        => Assert.AreEqual(0, new ProgramImage().Fingerprints().Count);

    // ---- moving the point the program goes on from ----

    private static Task<DebugGotoResult> Goto(EnvironmentSessionProvider provider, int line = 0, string? label = null, string? moduleName = null, bool peek = false)
        => new HostDebugGotoHandler(provider)
            .Handle(new HostDebugGotoParams { Line = line, Label = label, ModuleName = moduleName, Peek = peek }, CancellationToken.None)
            .WaitAsync(Patience);

    private static readonly string Skippable = Program(
        "Public Total As Long",
        "Public Sub Main()",
        "    Total = 1",
        "    Stop",
        "    Total = Total + 10",
        "    Total = Total + 100",
        "    Debug.Print Total",
        "End Sub");

    [TestMethod]
    public async Task AGoto_ForwardsOverAStatement_GoesOnFromThere()
        => await DebugAsync(Skippable, async (provider, _, _) =>
        {
            var moved = await Goto(provider, line: 5);

            Assert.IsTrue(moved.Moved, moved.Reason);
            Assert.AreEqual(5, moved.Line);

            var resumed = await Resume(provider);

            CollectionAssert.AreEqual(new[] { "101" }, Lines(resumed), "Total + 10 was not run");
        });

    [TestMethod]
    public async Task AGoto_BackwardsToAStatement_RunsItAgain()
        => await DebugAsync(Skippable, async (provider, _, _) =>
        {
            Assert.IsTrue((await Goto(provider, line: 2)).Moved);

            var again = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Suspended, again.Outcome, "the Stop is run again");
            Assert.AreEqual(3, again.ErrorLine);
            Assert.AreEqual(ExecutionOutcome.Completed, (await Resume(provider)).Outcome);
        });

    [TestMethod]
    public async Task AGoto_ToTheStopItself_RunsTheStopAgain()
        => await DebugAsync(Skippable, async (provider, _, _) =>
        {
            Assert.IsTrue((await Goto(provider, line: 3)).Moved);

            var again = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Suspended, again.Outcome);
            Assert.AreEqual(3, again.ErrorLine);
        });

    [TestMethod]
    public async Task AGoto_ToALineWithNoStatement_GoesToTheNextOne()
        => await DebugAsync(Program(
            "Public Total As Long",
            "Public Sub Main()",
            "    Stop",
            "",
            "    ' a comment",
            "    Total = 7",
            "    Debug.Print Total",
            "End Sub"), async (provider, _, _) =>
        {
            var moved = await Goto(provider, line: 3);

            Assert.IsTrue(moved.Moved, moved.Reason);
            Assert.AreEqual(5, moved.Line);
        });

    [TestMethod]
    public async Task AGoto_ToALabel_GoesOnFromTheLabel()
        => await DebugAsync(Program(
            "Public Total As Long",
            "Public Sub Main()",
            "    Stop",
            "    Total = 1",
            "Skip:",
            "    Total = Total + 5",
            "    Debug.Print Total",
            "End Sub"), async (provider, _, _) =>
        {
            Assert.IsTrue((await Goto(provider, label: "Skip")).Moved);

            CollectionAssert.AreEqual(new[] { "5" }, Lines(await Resume(provider)));
        });

    [TestMethod]
    public async Task AGoto_ToALineNumber_GoesOnFromTheLine()
        => await DebugAsync(Program(
            "Public Total As Long",
            "Public Sub Main()",
            "    Stop",
            "10  Total = 1",
            "20  Total = Total + 5",
            "30  Debug.Print Total",
            "End Sub"), async (provider, _, _) =>
        {
            Assert.IsTrue((await Goto(provider, label: "20")).Moved);

            CollectionAssert.AreEqual(new[] { "5" }, Lines(await Resume(provider)));
        });

    [TestMethod]
    public async Task AGoto_ToALabelThatIsNotThere_IsRefused_AndTheProgramGoesOnFromWhereItStopped()
        => await DebugAsync(Skippable, async (provider, _, _) =>
        {
            var moved = await Goto(provider, label: "Nowhere");

            Assert.IsFalse(moved.Moved);
            StringAssert.Contains(moved.Reason, "Nowhere");
            CollectionAssert.AreEqual(new[] { "111" }, Lines(await Resume(provider)));
        });

    [TestMethod]
    public async Task AGoto_PastTheLastStatement_IsRefused()
        => await DebugAsync(Skippable, async (provider, _, _) => Assert.IsFalse((await Goto(provider, line: 99)).Moved));

    [TestMethod]
    public async Task AGoto_WithNoProgramThatWaits_IsRefused()
        => await DebugAsync(Program("Public Sub Main()", "End Sub"), async (provider, _, _) =>
        {
            var moved = await Goto(provider, line: 0);

            Assert.IsFalse(moved.Moved);
            Assert.IsNotNull(moved.Reason);
        });

    [TestMethod]
    public async Task AGoto_AfterTheCodeChanged_GoesOnInTheEditedCode()
        => await DebugAsync(Skippable, async (provider, _, _) =>
        {
            Reload(provider, Skippable.Replace("Total + 100", "Total + 101"));

            Assert.IsTrue((await Goto(provider, line: 5)).Moved);
            CollectionAssert.AreEqual(new[] { "102" }, Lines(await Resume(provider)));
        });

    [TestMethod]
    public async Task AGoto_MovesTheActivationTheProgramWaitsIn_NotTheOnesThatCalledIt()
        => await DebugAsync(Program(
            "Public Total As Long",
            "Public Sub Main()",
            "    Helper",
            "    Debug.Print Total",
            "End Sub",
            "Private Sub Helper()",
            "    Stop",
            "    Total = 1",
            "    Total = Total + 20",
            "End Sub"), async (provider, _, _) =>
        {
            Assert.AreEqual(2, provider.Session.CallStack.Depth);
            Assert.IsTrue((await Goto(provider, line: 8)).Moved);

            CollectionAssert.AreEqual(new[] { "20" }, Lines(await Resume(provider)));
        });

    private static readonly string CalledAndWaiting = Program(
        "Public Total As Long",
        "Public Sub Main()",
        "    Helper",
        "    Debug.Print Total",
        "End Sub",
        "Private Sub Helper()",
        "    Stop",
        "    Total = 1",
        "    Total = Total + 20",
        "End Sub");

    // the first statement at or after a line of the module's declarations, or of a procedure above the one that waits, is the first statement of the one that
    // waits: a statement nobody pointed at.
    [TestMethod]
    [DataRow(0, DisplayName = "the module's declarations")]
    [DataRow(3, DisplayName = "the procedure that called it")]
    public async Task AGoto_ToALineOutsideTheProcedureThatWaits_IsRefused_AndTheProgramGoesOnFromWhereItStopped(int line)
        => await DebugAsync(CalledAndWaiting, async (provider, _, _) =>
        {
            var moved = await Goto(provider, line: line);

            Assert.IsFalse(moved.Moved, $"moved to line {moved.Line}");
            StringAssert.Contains(moved.Reason, "Program.Helper");
            CollectionAssert.AreEqual(new[] { "21" }, Lines(await Resume(provider)));
        });

    [TestMethod]
    public async Task AGoto_ToALineOfAnotherModule_IsRefused_AndTheProgramGoesOnFromWhereItStopped()
        => await DebugAsync(CalledAndWaiting, async (provider, _, _) =>
        {
            var moved = await Goto(provider, line: 8, moduleName: "Other");

            Assert.IsFalse(moved.Moved, $"moved to line {moved.Line}");
            StringAssert.Contains(moved.Reason, "Other");
            CollectionAssert.AreEqual(new[] { "21" }, Lines(await Resume(provider)));
        });

    [TestMethod]
    public async Task AGoto_ToALineOfTheModuleThatWaits_NamedAsItIs_GoesOnFromThere()
        => await DebugAsync(CalledAndWaiting, async (provider, _, _) =>
        {
            Assert.IsTrue((await Goto(provider, line: 8, moduleName: "Program")).Moved);

            CollectionAssert.AreEqual(new[] { "20" }, Lines(await Resume(provider)));
        });

    // a module's name is the fragment of its address, which escapes a letter that is not ASCII: Modèle is Mod%C3%A8le there.
    private static readonly (string Name, string Source)[] AnAccentedClass =
    [
        ("Modèle", ModuleWorkspace.ClassModule("Modèle",
            "Public Sub Attend()",
            "    Stop",
            "    Total = Total + 10",
            "    Total = Total + 100",
            "End Sub")),
    ];

    private static readonly string CallsTheAccentedClass = Program(
        "Public Total As Long",
        "Public Sub Main()",
        "    Dim m As New Modèle",
        "    m.Attend",
        "    Debug.Print Total",
        "End Sub");

    [TestMethod]
    public async Task AGoto_InAModuleWhoseNameIsNotAscii_NamedAsItIs_GoesOnFromThere_AndItsFrameSaysTheName()
        => await ModuleWorkspace.InspectAsync(AnAccentedClass, CallsTheAccentedClass, async (provider, stopped, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            Assert.AreEqual("Modèle", provider.Execution.Stack().Frames[0].Module);
            var line = provider.Execution.Stack().Frames[0].Line + 2;

            var moved = await Goto(provider, line: line, moduleName: "Modèle");

            Assert.IsTrue(moved.Moved, moved.Reason);
            CollectionAssert.AreEqual(new[] { "100" }, Lines(await Resume(provider)));
        }, debug: true);

    private static readonly string WaitsAboveABlankLine = Program(
        "Public Total As Long",
        "Public Sub Main()",
        "    Total = 1",
        "    Stop",
        "",
        "    Total = Total + 10",
        "    Debug.Print Total",
        "End Sub");

    [TestMethod]
    public async Task APeek_AtALineWithNoStatement_SaysTheLineOfTheNextOne()
        => await DebugAsync(WaitsAboveABlankLine, async (provider, _, _) =>
        {
            var peeked = await Goto(provider, line: 4, moduleName: "Program", peek: true);

            Assert.IsTrue(peeked.Moved, peeked.Reason);
            Assert.AreEqual(5, peeked.Line);
        });

    [TestMethod]
    public async Task APeek_MovesNothing()
        => await DebugAsync(WaitsAboveABlankLine, async (provider, _, _) =>
        {
            Assert.IsTrue((await Goto(provider, line: 2, peek: true)).Moved);

            var resumed = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, "the Stop was run again");
            CollectionAssert.AreEqual(new[] { "11" }, Lines(resumed));
        });

    [TestMethod]
    public async Task APeek_OutsideTheProcedureThatWaits_IsRefused()
        => await DebugAsync(CalledAndWaiting, async (provider, _, _) => Assert.IsFalse((await Goto(provider, line: 3, peek: true)).Moved));

    // line 4 is a statement of the code the program waited in, and a blank line of the code as it is now: only the edited code says the statement after it.
    [TestMethod]
    public async Task APeek_AfterTheCodeChanged_SaysTheLineOfTheEditedCode()
        => await DebugAsync(Skippable, async (provider, _, _) =>
        {
            Reload(provider, Skippable.Replace("    Stop\r\n", "    Stop\r\n\r\n"));

            var peeked = await Goto(provider, line: 4, peek: true);

            Assert.IsTrue(peeked.Moved, peeked.Reason);
            Assert.AreEqual(5, peeked.Line);
            CollectionAssert.AreEqual(new[] { "111" }, Lines(await Resume(provider)));
        });

    // ---- breakpoints ----

    private static Task<DebugBreakpointsResult> SetBreakpoints(EnvironmentSessionProvider provider, params int[] lines)
        => SetBreakpointLines(provider, [.. lines.Select(line => new HostBreakpointLine { Line = line })]);

    private static Task<DebugBreakpointsResult> SetBreakpointLines(EnvironmentSessionProvider provider, params HostBreakpointLine[] breakpoints)
        => new HostDebugBreakpointsHandler(provider).Handle(new HostDebugBreakpointsParams { ModuleName = "Program", Breakpoints = breakpoints }, CancellationToken.None).WaitAsync(Patience);

    // a condition reaches the host parsed, as the language server parses it: the value of an assignment in a procedure of its own.
    private static HostBreakpointLine Conditional(int line, string condition)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Condition.bas"), $"Public Sub C()\r\n__e = {condition}\r\nEnd Sub\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        var assignment = Descendants(parse.SyntaxTree!).OfType<AssignmentStatementNode>().Single();
        return new HostBreakpointLine { Line = line, ConditionJson = PlatformJson.Serialize<ExpressionNode>(assignment.Value) };
    }

    private static IEnumerable<SyntaxNode> Descendants(SyntaxNode node) => node.Children.SelectMany(Descendants).Prepend(node);

    private static readonly string Counting = Program(
        "Public Total As Long",
        "Public Sub Main()",
        "    Dim i As Long",
        "    Stop",
        "    For i = 1 To 3",
        "        Total = Total + i",
        "        Debug.Print Total",
        "    Next",
        "    Debug.Print \"done\"",
        "End Sub");

    [TestMethod]
    public async Task ABreakpoint_SuspendsTheProgramBeforeItsLine_AndTheResumeGoesOnPastIt()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            var set = await SetBreakpoints(provider, 8);

            Assert.IsTrue(set.Breakpoints.Single().Verified);

            var hit = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Suspended, hit.Outcome, hit.ErrorMessage);
            Assert.AreEqual(8, hit.ErrorLine);
            CollectionAssert.AreEqual(new[] { "1", "3", "6" }, Lines(hit), "the loop ran, and the line has not");

            var done = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, done.Outcome);
            CollectionAssert.AreEqual(new[] { "done" }, Lines(done));
        });

    [TestMethod]
    public async Task ABreakpointInALoop_IsWaitedAtOnEveryRound()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            _ = await SetBreakpoints(provider, 5);

            var rounds = new List<int>();
            var stop = await Resume(provider);
            while (stop.Outcome is ExecutionOutcome.Suspended)
            {
                rounds.Add(stop.ErrorLine);
                stop = await Resume(provider);
            }

            CollectionAssert.AreEqual(new[] { 5, 5, 5 }, rounds);
            Assert.AreEqual(ExecutionOutcome.Completed, stop.Outcome);
        });

    [TestMethod]
    public async Task ABreakpoint_ThatIsReplacedWithNone_IsNotWaitedAt()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            _ = await SetBreakpoints(provider, 5);
            _ = await SetBreakpoints(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, (await Resume(provider)).Outcome);
        });

    [TestMethod]
    public async Task ABreakpoint_OnALineWithNoStatement_IsNotVerified()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            var set = await SetBreakpoints(provider, 0, 5, 99);

            CollectionAssert.AreEqual(new[] { false, true, false }, set.Breakpoints.Select(breakpoint => breakpoint.Verified).ToArray());
        });

    [TestMethod]
    public async Task ABreakpoint_OnALineWithNoStatement_NeverWaitsTheProgram_AndTheVerdictIsFinal()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            var set = await SetBreakpoints(provider, 0, 99);

            Assert.IsTrue(set.Judged, "the code of the module is loaded: a line without a statement is a line that cannot have a breakpoint");

            var done = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, done.Outcome, done.ErrorMessage);
        });

    private static readonly string Blocks = Program(
        "Public Total As Long",
        "Public Sub Main()",
        "    Dim i As Long",
        "    Stop",
        "    For i = 1 To 4",
        "        If i Mod 2 = 0 Then",
        "            Total = Total + i",
        "        Else",
        "            Total = Total + 100",
        "        End If",
        "        Select Case i",
        "            Case 1",
        "                Total = Total + 1",
        "            Case Else",
        "                Total = Total + 2",
        "        End Select",
        "        With New Collection",
        "            .Add i",
        "        End With",
        "    Next",
        "    Debug.Print Total",
        "End Sub");

    // a breakpoint on the line that ends a block (its End If, End Select, End With, Next) is verified, and waited at each time the program goes through
    // that line, from whichever branch it took, in either engine.
    [TestMethod]
    [DataRow(9, VBExecutionEngine.Interpreter, DisplayName = "End If, interpreted")]
    [DataRow(9, VBExecutionEngine.Compiled, DisplayName = "End If, compiled")]
    [DataRow(15, VBExecutionEngine.Interpreter, DisplayName = "End Select, interpreted")]
    [DataRow(15, VBExecutionEngine.Compiled, DisplayName = "End Select, compiled")]
    [DataRow(18, VBExecutionEngine.Interpreter, DisplayName = "End With, interpreted")]
    [DataRow(18, VBExecutionEngine.Compiled, DisplayName = "End With, compiled")]
    [DataRow(19, VBExecutionEngine.Interpreter, DisplayName = "Next, interpreted")]
    [DataRow(19, VBExecutionEngine.Compiled, DisplayName = "Next, compiled")]
    public async Task ABreakpoint_OnTheLineThatEndsABlock_IsWaitedAtEachTimeTheProgramGoesThroughIt(int line, VBExecutionEngine engine)
        => await ModuleWorkspace.InspectAsync(NoClasses, Blocks, async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, first.Outcome, first.ErrorMessage);
            var set = await SetBreakpoints(provider, line);

            Assert.IsTrue(set.Breakpoints.Single().Verified);

            var stops = new List<int>();
            var stop = await Resume(provider);
            while (stop.Outcome is ExecutionOutcome.Suspended)
            {
                stops.Add(stop.ErrorLine);
                stop = await Resume(provider);
            }

            CollectionAssert.AreEqual(new[] { line, line, line, line }, stops, "once a round, from either branch");
            Assert.AreEqual(ExecutionOutcome.Completed, stop.Outcome, stop.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "213" }, Lines(stop));
        }, debug: true, engine: engine);

    [TestMethod]
    public async Task Breakpoints_OfAModuleThatIsNotLoaded_AreNotJudged()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            var set = await new HostDebugBreakpointsHandler(provider)
                .Handle(new HostDebugBreakpointsParams { ModuleName = "Nothing", Breakpoints = [new HostBreakpointLine { Line = 5 }] }, CancellationToken.None).WaitAsync(Patience);

            Assert.IsFalse(set.Judged, "there is no code to judge a line by");
            Assert.IsFalse(set.Breakpoints.Single().Verified);
        });

    [TestMethod]
    public async Task ABreakpoint_AtTheLineAStepStopsAt_IsWaitedAtOnce()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            _ = await SetBreakpoints(provider, 4);

            var stepped = await Resume(provider, StepKind.Over);

            Assert.AreEqual(ExecutionOutcome.Suspended, stepped.Outcome);
            Assert.AreEqual(4, stepped.ErrorLine);
            Assert.AreEqual(ExecutionOutcome.Suspended, (await Resume(provider, StepKind.Over)).Outcome, "the resume from there is a step to the next instruction, and not the same breakpoint");
        });

    [TestMethod]
    public async Task ABreakpoint_InAProcedureTheProgramCalls_IsWaitedAtThere()
        => await DebugAsync(Program(
            "Public Total As Long",
            "Public Sub Main()",
            "    Stop",
            "    Helper",
            "End Sub",
            "Private Sub Helper()",
            "    Total = 1",
            "    Total = 2",
            "End Sub"), async (provider, _, _) =>
        {
            _ = await SetBreakpoints(provider, 7);

            var hit = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Suspended, hit.Outcome);
            Assert.AreEqual(7, hit.ErrorLine);
            Assert.AreEqual(2, provider.Session.CallStack.Depth);
        });

    private static Task<DebugBreakpointsResult> SetBreakpointsIn(EnvironmentSessionProvider provider, string moduleName, params int[] lines)
        => new HostDebugBreakpointsHandler(provider).Handle(new HostDebugBreakpointsParams
        {
            ModuleName = moduleName,
            Breakpoints = [.. lines.Select(line => new HostBreakpointLine { Line = line })],
        }, CancellationToken.None).WaitAsync(Patience);

    // a file of the workspace, as the language server addresses it.
    private static Uri FileOf(string file) => RDCore.Tests.Platform.Wire.FileUri(Path.Combine(ModuleWorkspace.Root, file));

    private static Task<DebugBreakpointsResult> SetBreakpointsInFile(EnvironmentSessionProvider provider, string file, params int[] lines)
        => new HostDebugBreakpointsHandler(provider).Handle(new HostDebugBreakpointsParams
        {
            ModuleName = "Program",
            DocumentUri = FileOf(file),
            Breakpoints = [.. lines.Select(line => new HostBreakpointLine { Line = line })],
        }, CancellationToken.None).WaitAsync(Patience);

    // RD-VBAL §5.1: Program is written in two files, whose line 3 is a statement in each: the call of Add in Program.bas, and what Add prints in Extra.bas.
    private static readonly string ProgramOfParts = Program(
        "Public Sub Main()",
        "    Stop",
        "    Debug.Print \"main\"",
        "    Add",
        "End Sub");

    private static readonly (string Name, string Source)[] ExtraPart =
    [
        ("Extra", Program("Attribute VB_Name = \"Extra\"", "Partial Module Program", "Private Sub Add()", "    Debug.Print \"add\"", "End Sub", "End Module")),
    ];

    private static Task DebugPartsAsync(Func<EnvironmentSessionProvider, Task> test)
        => ModuleWorkspace.InspectAsync(NoClasses, ProgramOfParts, async (provider, stopped, _) =>
        {
            Assert.AreEqual((ExecutionOutcome.Suspended, 1), (stopped.Outcome, stopped.ErrorLine), "the premise: the program waits at its Stop");
            await test(provider);
        }, debug: true, modules: ExtraPart, blocks: true);

    // the breakpoints of a module of parts are of the file they are set in: setting Extra.bas's leaves Program.bas's, and line 3 of Program.bas is not
    // line 3 of Extra.bas.
    [TestMethod]
    public async Task TheBreakpointsOfAFileOfAModuleOfParts_AreThatFilesLines_AndTheOtherFilesAreLeftAsTheyAre()
        => await DebugPartsAsync(async provider =>
        {
            Assert.IsTrue((await SetBreakpointsInFile(provider, "Program.bas", 3)).Breakpoints.Single().Verified, "the call of Add");
            Assert.IsEmpty((await SetBreakpointsInFile(provider, "Extra.bas")).Breakpoints);

            var hit = await Resume(provider);

            Assert.AreEqual((ExecutionOutcome.Suspended, 3), (hit.Outcome, hit.ErrorLine), hit.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "main" }, Lines(hit), "Main waits before it calls Add");

            var done = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, done.Outcome, "Add's line 3 is Extra.bas's, which has no breakpoint");
            CollectionAssert.AreEqual(new[] { "add" }, Lines(done));
        });

    // a client that names the module and not a file cannot say which file of a module of parts its lines are of: each is refused, not set in every file.
    [TestMethod]
    public async Task TheBreakpointsOfAModuleOfParts_SetWithoutAFile_AreRefused()
        => await DebugPartsAsync(async provider =>
        {
            var set = await SetBreakpointsIn(provider, "Program", 3);

            Assert.IsFalse(set.Breakpoints.Single().Verified);
            Assert.IsTrue(set.Judged, "the refusal is final, so that a client drops the breakpoint and says why");
            StringAssert.Contains(set.Breakpoints.Single().Message, "Program", "the message says which module is written in several files");
            var done = await Resume(provider);
            Assert.AreEqual(ExecutionOutcome.Completed, done.Outcome, "no line 3 of either file waits");
            CollectionAssert.AreEqual(new[] { "main", "add" }, Lines(done));
        });

    // a class's and a form's lines are counted from the first of the file, the header and the attributes the VBE writes included.
    private static readonly (string Name, string Source) Greeter = ("Greeter", ModuleWorkspace.ClassModule("Greeter",
        "Option Explicit",
        "Public Sub Greet()",
        "    Debug.Print \"in Greet\"",
        "End Sub"));

    private const int GreeterGreetsAt = 7;

    private static readonly string Helpers = ModuleWorkspace.StandardModule("Helpers",
        "Option Explicit",
        "Public Sub Help()",
        "    Debug.Print \"in Help\"",
        "End Sub");

    private const int HelpersHelpsAt = 3;

    private static (string Name, string Source, RDCore.SDK.Workspace.Forms.FormDescriptor Designer) Form()
        => UnattendedRunTests.ExampleView("Public Sub Attend()\r\n    Debug.Print \"in Attend\"\r\nEnd Sub\r\n");

    private static int FormAttendsAt()
        => Array.FindIndex(Form().Source.Split("\r\n"), line => line.Contains("Debug.Print \"in Attend\"", StringComparison.Ordinal));

    private static readonly string CallsTheGreeterAndTheHelper = Program(
        "Public Sub Main()",
        "    Dim g As New Greeter",
        "    Stop",
        "    g.Greet",
        "    Helpers.Help",
        "    Debug.Print \"done\"",
        "End Sub");

    // the module of a breakpoint is the module named, whatever else the name means in code: a class's name is no value, and a form's is its default instance.
    [TestMethod]
    [DataRow("Greeter", DisplayName = "a class module")]
    [DataRow("ExampleView", DisplayName = "a form module")]
    [DataRow("Helpers", DisplayName = "a standard module")]
    public async Task ABreakpoint_OnALineAStatementBeginsOn_IsVerified_InAModuleOfAnyKind(string moduleName)
        => await ModuleWorkspace.InspectAsync([Greeter], CallsTheGreeterAndTheHelper, async (provider, stopped, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            var line = moduleName switch { "Greeter" => GreeterGreetsAt, "ExampleView" => FormAttendsAt(), _ => HelpersHelpsAt };

            var set = await SetBreakpointsIn(provider, moduleName, line - 1, line);

            CollectionAssert.AreEqual(new[] { false, true }, set.Breakpoints.Select(breakpoint => breakpoint.Verified).ToArray());
            Assert.IsTrue(set.Judged, "the module's code is loaded");
        }, debug: true, modules: [("Helpers", Helpers)], forms: [Form()],
            libraries: new ModuleWorkspace.WorkspaceLibraries(["MSForms"], UnattendedRunTests.Shipped));

    [TestMethod]
    public async Task ABreakpoint_InAClassModule_IsWaitedAtThere()
        => await ModuleWorkspace.InspectAsync([Greeter], CallsTheGreeterAndTheHelper, async (provider, stopped, rerun) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            _ = await SetBreakpointsIn(provider, "Greeter", GreeterGreetsAt);

            var hit = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Suspended, hit.Outcome, hit.ErrorMessage);
            Assert.AreEqual(GreeterGreetsAt, hit.ErrorLine);
            Assert.AreEqual("Greeter", provider.Execution.Stack().Frames[0].Module);
            Assert.IsEmpty(Lines(hit), "the line has not run");

            var done = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, done.Outcome, done.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "in Greet", "in Help", "done" }, Lines(done));
        }, debug: true, modules: [("Helpers", Helpers)]);

    // ---- conditional and disabled breakpoints ----

    [TestMethod]
    public async Task AConditionalBreakpoint_IsWaitedAt_OnlyWhenItsConditionIsTrue_InTheActivationThatReachesIt()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            var set = await SetBreakpointLines(provider, Conditional(5, "i = 2"));

            Assert.IsTrue(set.Breakpoints.Single().Verified);
            Assert.IsNull(set.Breakpoints.Single().ConditionError);

            var hit = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Suspended, hit.Outcome, hit.ErrorMessage);
            Assert.AreEqual(5, hit.ErrorLine);
            CollectionAssert.AreEqual(new[] { "1" }, Lines(hit), "the first round went past it: i was 1");

            var done = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, done.Outcome, done.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "3", "6", "done" }, Lines(done), "the third round went past it too");
        });

    [TestMethod]
    public async Task AConditionalBreakpoint_WhoseConditionIsNeverTrue_IsNeverWaitedAt()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            _ = await SetBreakpointLines(provider, Conditional(5, "i > 10"));

            var done = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, done.Outcome, done.ErrorMessage);
        });

    [TestMethod]
    public async Task AConditionalBreakpoint_WhoseConditionRaisesAnError_IsWaitedAt()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            _ = await SetBreakpointLines(provider, Conditional(5, "1 / 0 > i"));

            var hit = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Suspended, hit.Outcome, "a condition that cannot be evaluated is not passed over in silence");
            Assert.AreEqual(5, hit.ErrorLine);
            Assert.IsFalse(string.IsNullOrEmpty(hit.ConditionError), "the program is said to wait on what the condition raised");
            Assert.AreEqual(0, hit.ErrorNumber, "the error is the condition's, and not the program's");
        });

    [TestMethod]
    public async Task AConditionalBreakpoint_WhoseConditionHasANameNothingDefines_IsWaitedAt_AndSaysWhichName()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            _ = await SetBreakpointLines(provider, Conditional(5, "nowhere > i"));

            var hit = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Suspended, hit.Outcome);
            StringAssert.Contains(hit.ConditionError, "nowhere");
        });

    [TestMethod]
    public async Task ABreakpoint_WithoutACondition_SaysNoConditionFailed()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            _ = await SetBreakpoints(provider, 5);

            var hit = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Suspended, hit.Outcome);
            Assert.AreEqual(string.Empty, hit.ConditionError);
        });

    [TestMethod]
    public async Task ADisabledBreakpoint_IsJudged_AndNotWaitedAt()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            var set = await SetBreakpointLines(provider, new HostBreakpointLine { Line = 5, IsEnabled = false });

            Assert.IsTrue(set.Breakpoints.Single().Verified, "its line is judged as any other's is");
            Assert.AreEqual(ExecutionOutcome.Completed, (await Resume(provider)).Outcome);
        });

    [TestMethod]
    public async Task ABreakpoint_WhoseConditionIsNotAnExpression_IsRefused_AndNotWaitedAt()
        => await DebugAsync(Counting, async (provider, _, _) =>
        {
            var set = await SetBreakpointLines(provider, new HostBreakpointLine { Line = 5, ConditionJson = "this is not a tree" });

            Assert.IsNotNull(set.Breakpoints.Single().ConditionError);
            Assert.AreEqual(ExecutionOutcome.Completed, (await Resume(provider)).Outcome);
        });

    [TestMethod]
    public async Task ABreakpoint_InAProcedureAConditionCalls_IsNotWaitedAt()
        => await DebugAsync(Program(
            "Public Total As Long",
            "Public Sub Main()",
            "    Stop",
            "    Total = 1",
            "    Total = 2",
            "End Sub",
            "Private Function Check() As Boolean",
            "    Check = True",
            "End Function"), async (provider, _, _) =>
        {
            _ = await SetBreakpointLines(provider, Conditional(4, "Check()"), new HostBreakpointLine { Line = 7 });

            var hit = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Suspended, hit.Outcome, hit.ErrorMessage);
            Assert.AreEqual(4, hit.ErrorLine, "the condition's call is the debugger's, not the program's");
            Assert.AreEqual(1, provider.Session.CallStack.Depth);
            Assert.AreEqual(ExecutionOutcome.Completed, (await Resume(provider)).Outcome);
        });

    [TestMethod]
    public async Task ARunTimeError_InsideGoSubs_HasThemInItsStackTrace_InnermostFirst()
        => await ModuleWorkspace.InspectAsync(NoClasses, Program(
            "Public Sub Main()",
            "    GoSub First",
            "    Exit Sub",
            "First:",
            "    GoSub Second",
            "    Return",
            "Second:",
            "    Debug.Print 1 / 0",
            "    Return",
            "End Sub"), (_, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.RuntimeError, result.Outcome, result.ErrorMessage);
            var frame = result.StackTrace.Single();
            Assert.AreEqual(7, frame.Line);
            CollectionAssert.AreEqual(new[] { 4, 1 }, frame.ReturnLines.ToArray(), "the GoSub of line 4, which the GoSub of line 1 called");
            return Task.CompletedTask;
        });

    [TestMethod]
    public async Task ARunTimeError_InNoGoSub_HasNoneInItsStackTrace()
        => await ModuleWorkspace.InspectAsync(NoClasses, Program("Public Sub Main()", "    Debug.Print 1 / 0", "End Sub"), (_, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.RuntimeError, result.Outcome);
            Assert.IsEmpty(result.StackTrace.Single().ReturnLines);
            return Task.CompletedTask;
        });

    // the error is located at the operation that raised it, its first operand included: not at its operator, which locates a diagnostic about it.
    [TestMethod]
    public async Task ARunTimeError_OfAnOperation_IsLocatedAtTheOperation()
        => await ModuleWorkspace.InspectAsync(NoClasses, Program("Public Sub Main()", "    Dim z As Long", "    Debug.Print 1 + 5 \\ z", "End Sub"), (_, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.RuntimeError, result.Outcome);
            var frame = result.StackTrace.Single();
            Assert.AreEqual((2, 20), (frame.Line, frame.Character));
            return Task.CompletedTask;
        });

    [TestMethod]
    public async Task ABreakpoint_IsNotWaitedAtByAProgramNotUnderADebugger()
        => await ModuleWorkspace.InspectAsync(NoClasses, Program("Public Total As Long", "Public Sub Main()", "    Total = 1", "End Sub"), async (provider, result, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome);
            provider.Session.Halt.Breakpoints.Set(
                provider.Session.Symbols.TryResolveValue("Program", RDCore.SDK.Model.Symbols.GlobalSymbols.UnresolvedSymbol, out var module)
                    ? module!.Uri.AbsoluteUri
                    : string.Empty,
                FileOf("Program.bas"), [new RuntimeBreakpoint(2)]);
            Assert.AreEqual(ExecutionOutcome.Completed, (await runAgain()).Outcome);
        });

    // ---- a statement run while the program waits ----

    private static readonly string WithImmediates = Program(
        "Public Total As Long",
        "Public Sub Main()",
        "    Total = 1",
        "    Stop",
        "    Total = Total + 10",
        "    Debug.Print Total",
        "End Sub",
        "Public Sub Peek()",
        "    Debug.Print Total",
        "End Sub",
        "Public Sub SetTotal()",
        "    Total = 100",
        "End Sub",
        "Public Sub Halting()",
        "    End",
        "End Sub",
        "Public Sub Stopping()",
        "    Stop",
        "    Debug.Print \"after\"",
        "End Sub");

    // what the shell does with a statement typed at a stop: a procedure of the module, run alongside the program that waits.
    private static Task<ExecuteResult> Alongside(EnvironmentSessionProvider provider, string procedure)
    {
        var session = provider.Session;
        Assert.IsTrue(session.Symbols.TryResolveValue("Program", RDCore.SDK.Model.Symbols.GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(session.Symbols.TryResolveValue(procedure, module!, out var entry));
        var pipeline = RuntimeExecutionPipeline.Create(session, provider.Image, NSubstitute.Substitute.For<RDCore.Runtime.Semantics.IErrorDetailsRecorder>());
        return provider.Execution.RunAsync(pipeline, (RDCore.SDK.Model.Symbols.Abstract.VBTypeMemberSymbol)entry!, debug: false, CancellationToken.None, immediate: true).WaitAsync(Patience);
    }

    [TestMethod]
    public async Task AStatement_RunWhileTheProgramWaits_SeesTheVariablesAsTheProgramLeftThem_AndTheProgramWaitsStill()
        => await DebugAsync(WithImmediates, async (provider, _, _) =>
        {
            var peeked = await Alongside(provider, "Peek");

            Assert.AreEqual(ExecutionOutcome.Completed, peeked.Outcome, peeked.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "1" }, Lines(peeked));
            Assert.AreEqual(ProgramState.Suspended, provider.Execution.State);
            Assert.AreEqual(1, provider.Session.CallStack.Depth, "the activation of the program is the only one left on the stack");
            Assert.AreEqual(0, provider.Session.CallStack.Frames.Count(frame => frame.StaticSymbol.Name == "Peek"));
        });

    [TestMethod]
    public async Task AStatement_RunWhileTheProgramWaits_CanChangeTheVariables_AndTheProgramGoesOnWithThem()
        => await DebugAsync(WithImmediates, async (provider, _, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, (await Alongside(provider, "SetTotal")).Outcome);

            var resumed = await Resume(provider);

            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "110" }, Lines(resumed));
        });

    [TestMethod]
    public async Task AStatement_ThatStops_IsStoppedByIt_AndDoesNotWaitOrHoldTheProgram()
        => await DebugAsync(WithImmediates, async (provider, _, _) =>
        {
            var stopped = await Alongside(provider, "Stopping");

            Assert.AreEqual(ExecutionOutcome.Interrupted, stopped.Outcome, stopped.ErrorMessage);
            Assert.AreEqual(ProgramState.Suspended, provider.Execution.State);
            Assert.AreEqual(ExecutionOutcome.Completed, (await Resume(provider)).Outcome, "and the program goes on");
        });

    [TestMethod]
    public async Task AnEnd_RunWhileTheProgramWaits_EndsTheProgram()
        => await DebugAsync(WithImmediates, async (provider, _, _) =>
        {
            var ended = await Alongside(provider, "Halting");

            Assert.AreEqual(ExecutionOutcome.Halted, ended.Outcome);
            Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
            Assert.AreEqual(0, provider.Session.CallStack.Depth);
            Assert.IsNull(provider.Session.Halt.Gate);
        });

    [TestMethod]
    public async Task AResume_AfterAProcedureWasAdded_GoesOn()
        => await DebugAsync(Stopping, async (provider, _, _) =>
        {
            Reload(provider, Stopping + "Public Sub Added()\r\nEnd Sub\r\n");

            Assert.AreEqual(ExecutionOutcome.Completed, (await Resume(provider)).Outcome);
        });
}
