using Microsoft.Extensions.Logging.Abstractions;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Compiled;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Components;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>For Each</c> that is over (it ran out, or <c>Exit For</c> left it) has no loop running: a <c>Next</c> reached from a jump back into its body is error
/// 92, after the body ran once more, and a <c>Variant</c> control variable is left as it was when the loop went over an array, emptied when it went over a
/// <c>Collection</c>. A loop left by a <c>GoTo</c>, a <c>GoSub</c> or an error handler is not over (MS-VBA, observed in Excel; RD-VBAL §5.4.2.4). Both
/// engines do the same.
/// </summary>
[TestClass]
public sealed class ForEachEnteredAfterItsEndTests
{
    // Walk holds the case; declarations of other procedures follow it.
    private static string ProgramOf(string[] walk, params string[] others)
        => string.Join("\r\n", [
            "Option Explicit",
            "Public Sub Main()",
            "    Walk",
            "End Sub",
            "Private Sub Walk()",
            .. walk,
            "End Sub",
            .. others,
            ""]);

    private static async Task<string> PrintedAsync(string program, VBExecutionEngine engine)
    {
        string? printed = null;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([], program, (_, run, _) =>
        {
            var lines = run.Output.Select(line => line.Trim());
            if (run.Outcome != ExecutionOutcome.Completed)
            {
                lines = lines.Append($"unhandled {run.ErrorNumber}");
            }

            printed = string.Join("|", lines);
            return Task.CompletedTask;
        }, engine: engine);
        return printed!;
    }

    private static async Task AssertPrintsAsync(string expected, string[] walk, params string[] others)
    {
        var program = ProgramOf(walk, others);
        Assert.AreEqual(expected, await PrintedAsync(program, VBExecutionEngine.Interpreter), "interpreted");
        Assert.AreEqual(expected, await PrintedAsync(program, VBExecutionEngine.Compiled), "compiled");
    }

    // rows QB26 (an array) and QB28 (a Collection).
    [TestMethod]
    [DataRow("Array(10, 20)", DisplayName = "an array")]
    [DataRow("C", DisplayName = "a collection")]
    public async Task ALoopThatRanOut_JumpedBackInto_RunsTheBodyOnce_ThenItsNextIsError92(string collection)
        => await AssertPrintsAsync("body 1 Integer|body 2 Integer|body 3 Empty|err 92 3", [
            "Dim v As Variant, n As Long, C As New Collection",
            "C.Add 10: C.Add 20",
            "On Error GoTo H",
            "For Each v In " + collection,
            "Inside:",
            "    n = n + 1",
            "    Debug.Print \"body \" & n & \" \" & TypeName(v)",
            "    If n > 9 Then Exit For",
            "Next v",
            "If n = 2 Then GoTo Inside",
            "Debug.Print \"done \" & n",
            "Exit Sub",
            "H:",
            "Debug.Print \"err \" & Err.Number & \" \" & n"]);

    // row QB27: Exit For leaves the control variable its value.
    [TestMethod]
    [DataRow("Array(10, 20, 30)", DisplayName = "an array")]
    [DataRow("C", DisplayName = "a collection")]
    public async Task ALoopLeftByExitFor_JumpedBackInto_RunsTheBodyOnce_ThenItsNextIsError92(string collection)
        => await AssertPrintsAsync("body 2 10|err 92 2", [
            "Dim v As Variant, n As Long, C As New Collection",
            "C.Add 10: C.Add 20: C.Add 30",
            "On Error GoTo H",
            "For Each v In " + collection,
            "    n = n + 1",
            "    If n = 1 Then Exit For",
            "Inside:",
            "    Debug.Print \"body \" & n & \" \" & v",
            "    If n > 9 Then Exit For",
            "Next v",
            "If n = 1 Then n = 2: GoTo Inside",
            "Debug.Print \"done \" & n",
            "Exit Sub",
            "H:",
            "Debug.Print \"err \" & Err.Number & \" \" & n"]);

    [TestMethod]
    public async Task TheError_UnderResumeNext_GoesOnAfterTheNext_AndKeepsTheVariantOfAnArrayLoop()
        => await AssertPrintsAsync("after 0 Integer|after 92 Integer|done 2", [
            "Dim v As Variant, n As Long",
            "On Error Resume Next",
            "For Each v In Array(10, 20)",
            "Inside:",
            "    n = n + 1",
            "    If n = 1 Then Exit For",
            "Next v",
            "Debug.Print \"after \" & Err.Number & \" \" & TypeName(v)",
            "Err.Clear",
            "If n = 1 Then GoTo Inside",
            "If n = 2 Then",
            "    Debug.Print \"done \" & n",
            "End If"]);

    [TestMethod]
    public async Task TheError_WithNoHandler_EndsTheRun()
        => await AssertPrintsAsync("body|body|unhandled 92", [
            "Dim v As Variant, n As Long",
            "For Each v In Array(10)",
            "Inside:",
            "    n = n + 1",
            "    Debug.Print \"body\"",
            "Next v",
            "If n = 1 Then GoTo Inside",
            "Debug.Print \"done\""]);

    [TestMethod]
    public async Task AnInnerLoopThatRanOut_IsOver_WhileTheOuterOneRuns()
        => await AssertPrintsAsync("body 1 Integer|body 2 Integer|body 3 Empty|err 92", [
            "Dim a As Variant, b As Variant, n As Long",
            "On Error GoTo H",
            "For Each a In Array(1)",
            "    For Each b In Array(10, 20)",
            "Inside:",
            "        n = n + 1",
            "        Debug.Print \"body \" & n & \" \" & TypeName(b)",
            "        If n > 9 Then Exit For",
            "    Next b",
            "    If n = 2 Then GoTo Inside",
            "Next a",
            "Exit Sub",
            "H:",
            "Debug.Print \"err \" & Err.Number"]);

    // the inner loop, started again from the outer body, runs as usual.
    [TestMethod]
    public async Task AnOuterLoopThatRanOut_IsOver_AndTheLoopInItStartsAgain()
        => await AssertPrintsAsync("body Integer 10|body Empty 10|err 92", [
            "Dim a As Variant, b As Variant, n As Long",
            "On Error GoTo H",
            "For Each a In Array(1)",
            "Inside:",
            "    For Each b In Array(10)",
            "        n = n + 1",
            "        Debug.Print \"body \" & TypeName(a) & \" \" & b",
            "    Next b",
            "Next a",
            "If n = 1 Then GoTo Inside",
            "Exit Sub",
            "H:",
            "Debug.Print \"err \" & Err.Number"]);

    [TestMethod]
    [DataRow("Array(10, 20)", DisplayName = "an array")]
    [DataRow("C", DisplayName = "a collection")]
    public async Task ALoopThatIsOver_StartedAgain_Runs(string collection)
        => await AssertPrintsAsync("10|10|20|10|done", [
            "Dim v As Variant, k As Long, C As New Collection",
            "C.Add 10: C.Add 20",
            "For k = 1 To 3",
            "    For Each v In " + collection,
            "        Debug.Print v",
            "        If k <> 2 Then Exit For",
            "    Next v",
            "Next k",
            "Debug.Print \"done\""]);

    [TestMethod]
    public async Task ALoopOfARecursiveProcedure_IsOverInItsOwnActivationOnly()
        => await AssertPrintsAsync("1 Integer|2 Integer|2 Integer|2 Empty|2 err 92|1 Integer|1 done", [
            "R 1"],
            "Private Sub R(ByVal d As Long)",
            "    Dim v As Variant, n As Long",
            "    On Error GoTo H",
            "    For Each v In Array(10, 20)",
            "Inside:",
            "        n = n + 1",
            "        Debug.Print d & \" \" & TypeName(v)",
            "        If d = 1 And n = 1 Then R 2",
            "        If n > 9 Then Exit For",
            "    Next v",
            "    If d = 2 And n = 2 Then GoTo Inside",
            "    Debug.Print d & \" done\"",
            "    Exit Sub",
            "H:",
            "    Debug.Print d & \" err \" & Err.Number",
            "End Sub");

    [TestMethod]
    [DataRow("Array(10, 20)", DisplayName = "an array")]
    [DataRow("C", DisplayName = "a collection")]
    public async Task ALoopLeftByAGoSub_IsNotOver(string collection)
        => await AssertPrintsAsync("10|back|20|back|done", [
            "Dim v As Variant, C As New Collection",
            "C.Add 10: C.Add 20",
            "For Each v In " + collection,
            "    GoSub Show",
            "    Debug.Print \"back\"",
            "Next v",
            "Debug.Print \"done\"",
            "Exit Sub",
            "Show:",
            "Debug.Print v",
            "Return"]);

    [TestMethod]
    [DataRow("Array(10, 20)", DisplayName = "an array")]
    [DataRow("C", DisplayName = "a collection")]
    public async Task ALoopLeftByAnErrorHandlerThatResumesIntoIt_IsNotOver(string collection)
        => await AssertPrintsAsync("10|back|20|back|done", [
            "Dim v As Variant, C As New Collection",
            "C.Add 10: C.Add 20",
            "On Error GoTo H",
            "For Each v In " + collection,
            "    Debug.Print v",
            "    Debug.Print 1 \\ 0",
            "    Debug.Print \"back\"",
            "Next v",
            "Debug.Print \"done\"",
            "Exit Sub",
            "H:",
            "Resume Next"]);

    private static string[] GoToOutAndBack(string collection)
        => [
            "Dim v As Variant, n As Long, C As New Collection",
            "C.Add 10: C.Add 20: C.Add 30",
            "For Each v In " + collection,
            "    n = n + 1",
            "    If n = 1 Then GoTo Away",
            "Back:",
            "    Debug.Print TypeName(v) & \" \" & v",
            "Next v",
            "Debug.Print \"done \" & n & \" \" & TypeName(v)",
            "Exit Sub",
            "Away:",
            "GoTo Back"];

    // row GJ1: a loop a GoTo leaves is not over, and goes on with the elements it has left when the program comes back.
    [TestMethod]
    public async Task AnArrayLoopLeftByGoTo_AndComeBackTo_GoesOn()
        => await AssertPrintsAsync("Integer 10|Integer 20|Integer 30|done 3 Empty", GoToOutAndBack("Array(10, 20, 30)"));

    // row GJ2. The GoTo out lets go of the enumerator, which only the loop holds, and the Next is error 438 (as on main).
    [TestMethod]
    [Ignore("a GoTo out of a For Each over a Collection lets go of its enumerator: the Next after coming back is error 438 (row GJ2)")]
    public async Task ACollectionLoopLeftByGoTo_AndComeBackTo_GoesOn()
        => await AssertPrintsAsync("Integer 10|Integer 20|Integer 30|done 3 Empty", GoToOutAndBack("C"));

    // row GJ3.
    [TestMethod]
    public async Task ALoopLeftByGoTo_GoesOn_AfterAnotherLoopRanMeanwhile()
        => await AssertPrintsAsync("w1|w2|Integer 10|Integer 20|Integer 30|done 3 Empty", [
            "Dim v As Variant, w As Variant, n As Long",
            "For Each v In Array(10, 20, 30)",
            "    n = n + 1",
            "    If n = 1 Then GoTo Away",
            "Back:",
            "    Debug.Print TypeName(v) & \" \" & v",
            "Next v",
            "Debug.Print \"done \" & n & \" \" & TypeName(v)",
            "Exit Sub",
            "Away:",
            "For Each w In Array(1, 2)",
            "    Debug.Print \"w\" & w",
            "Next w",
            "GoTo Back"]);

    // row GJ5.
    [TestMethod]
    public async Task AnInnerLoopLeftIntoTheOuterOne_ByGoTo_GoesOn()
        => await AssertPrintsAsync("away|1-10|1-20|away|2-10|2-20|done 2 Empty", [
            "Dim v As Variant, w As Variant, n As Long",
            "For Each w In Array(1, 2)",
            "    n = 0",
            "    For Each v In Array(10, 20)",
            "        n = n + 1",
            "        If n = 1 Then GoTo Away",
            "Back:",
            "        Debug.Print w & \"-\" & v",
            "    Next v",
            "    GoTo NextOuter",
            "Away:",
            "    Debug.Print \"away\"",
            "    GoTo Back",
            "NextOuter:",
            "Next w",
            "Debug.Print \"done \" & n & \" \" & TypeName(v)"]);

    // a GoTo out of the loop let go of what it held; an Exit For after coming back ends it all the same.
    [TestMethod]
    [DataRow("Array(10, 20, 30)", "err 92 Integer", DisplayName = "an array")]
    [DataRow("C", "err 92 Empty", DisplayName = "a collection")]
    public async Task ALoopLeftByGoTo_ThenByExitFor_IsOver(string collection, string error)
        => await AssertPrintsAsync("10|10|" + error, [
            "Dim v As Variant, n As Long, C As New Collection",
            "C.Add 10: C.Add 20: C.Add 30",
            "On Error GoTo H",
            "For Each v In " + collection,
            "    GoTo Away",
            "Back:",
            "    Debug.Print v",
            "    If n = 0 Then Exit For",
            "Next v",
            "n = n + 1",
            "If n = 1 Then GoTo Back",
            "Exit Sub",
            "Away:",
            "GoTo Back",
            "H:",
            "Debug.Print \"err \" & Err.Number & \" \" & TypeName(v)"]);

    // Exit Do is not Exit For: the For Each it jumps out of is not over.
    [TestMethod]
    public async Task ALoopLeftByExitDo_IsNotOver()
        => await AssertPrintsAsync("10|20|done", [
            "Dim v As Variant, n As Long",
            "Do",
            "    For Each v In Array(10, 20)",
            "        n = n + 1",
            "        If n = 1 Then Exit Do",
            "Back:",
            "        Debug.Print v",
            "    Next v",
            "    Debug.Print \"done\"",
            "    Exit Sub",
            "Loop",
            "GoTo Back"]);

    // row GJ4.
    [TestMethod]
    public async Task TheNextOfAnArrayLoopLeftByExitFor_KeepsTheVariant()
        => await AssertPrintsAsync("body 10|err 92 Integer", [
            "Dim v As Variant, n As Long",
            "On Error GoTo Bad",
            "For Each v In Array(10, 20, 30)",
            "    n = n + 1",
            "    If n > 5 Then GoTo Fin",
            "    If n = 1 Then Exit For",
            "Back:",
            "    Debug.Print \"body \" & v",
            "Next v",
            "If n < 3 Then n = n + 1: GoTo Back",
            "Fin:",
            "Debug.Print \"done \" & n & \" \" & TypeName(v)",
            "Exit Sub",
            "Bad:",
            "Debug.Print \"err \" & Err.Number & \" \" & TypeName(v)"]);

    // rows GJ6 (an array that ran out) and GJ8 (a loop that never started, even over Array()). A Collection that ran out has no row: it is emptied as one left
    // by Exit For is (GJ7).
    [TestMethod]
    [DataRow("", "Array(10)", "body mine|over 1 Empty|body mine|err 92 String", DisplayName = "GJ6, an array that ran out")]
    [DataRow("GoTo Back", "Array(10)", "body mine|err 92 Empty", DisplayName = "GJ8, a loop that never started")]
    [DataRow("", "C", "body mine|body mine|over 2 Empty|body mine|err 92 Empty", DisplayName = "a collection that ran out")]
    public async Task TheNextOfALoopThatIsNotRunning_KeepsOrEmptiesTheVariant(string before, string collection, string expected)
        => await AssertPrintsAsync(expected, [
            "Dim v As Variant, n As Long, C As New Collection",
            "C.Add 10: C.Add 20",
            "On Error GoTo Bad",
            before,
            "For Each v In " + collection,
            "    n = n + 1",
            "Back:",
            "    v = \"mine\"",
            "    Debug.Print \"body \" & v",
            "Next v",
            "Debug.Print \"over \" & n & \" \" & TypeName(v)",
            "If n < 3 Then n = 3: GoTo Back",
            "Debug.Print \"done \" & n",
            "Exit Sub",
            "Bad:",
            "Debug.Print \"err \" & Err.Number & \" \" & TypeName(v)"]);

    // row GJ7.
    [TestMethod]
    public async Task TheNextOfACollectionLoopLeftByExitFor_EmptiesTheVariant()
        => await AssertPrintsAsync("over 1 Integer|body 10|err 92 Empty", [
            "Dim v As Variant, n As Long, C As New Collection",
            "C.Add 10: C.Add 20",
            "On Error GoTo Bad",
            "For Each v In C",
            "    n = n + 1",
            "    If n = 1 Then Exit For",
            "Back:",
            "    Debug.Print \"body \" & v",
            "Next v",
            "Debug.Print \"over \" & n & \" \" & TypeName(v)",
            "If n < 3 Then n = 3: GoTo Back",
            "Debug.Print \"done \" & n",
            "Exit Sub",
            "Bad:",
            "Debug.Print \"err \" & Err.Number & \" \" & TypeName(v)"]);

    // one For Each statement over an array, then over a collection: what the last end of the loop went over is what counts.
    [TestMethod]
    public async Task AStatementThatWentOverAnArray_ThenACollection_EmptiesTheVariant()
        => await AssertPrintsAsync("err 92 Empty", [
            "Dim v As Variant, x As Variant, k As Long, C As New Collection",
            "C.Add 10",
            "x = Array(1)",
            "On Error GoTo H",
            "For k = 1 To 2",
            "    For Each v In x",
            "        If k < 3 Then Exit For",
            "Inside:",
            "        v = \"mine\"",
            "    Next v",
            "    Set x = C",
            "Next k",
            "GoTo Inside",
            "H:",
            "Debug.Print \"err \" & Err.Number & \" \" & TypeName(v)"]);

    // the loop ended before an edit made at a Stop, which moves its statement: its Next still finds it over, and over an array. The Stop is in a procedure the
    // loop's calls, so a compiled activation is moved when the call returns.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnEditAtAStop_AfterTheLoopEnded_LeavesItEnded(VBExecutionEngine engine)
    {
        var program = ProgramOf([
            "Dim v As Variant, n As Long",
            "On Error GoTo H",
            "' here",
            "For Each v In Array(10, 20)",
            "Inside:",
            "    n = n + 1",
            "    If n = 1 Then Exit For",
            "Next v",
            "Pause",
            "If n = 1 Then GoTo Inside",
            "Exit Sub",
            "H:",
            "Debug.Print \"err \" & Err.Number & \" \" & TypeName(v)"],
            "Private Sub Pause()",
            "    Stop",
            "End Sub");
        ExecuteResult? resumed = null;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([], program, async (provider, stopped, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
            var edited = program.Replace("' here", "n = 0\r\nn = 0", StringComparison.Ordinal);
            var errors = await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited));
            Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
            resumed = await new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
                .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(5));
        }, debug: true, engine: engine);

        Assert.AreEqual(ExecutionOutcome.Completed, resumed!.Outcome, resumed.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "err 92 Integer" }, resumed.Output.Select(line => line.Trim()).ToArray());
    }

    // a counted For keeps its end and step after it is over, and its Next steps the counter on.
    [TestMethod]
    public async Task ACountedForThatRanOut_JumpedBackInto_StepsOn()
        => await AssertPrintsAsync("1|2|3|done 4", [
            "Dim i As Long, n As Long",
            "For i = 1 To 2",
            "Inside:",
            "    n = n + 1",
            "    Debug.Print i",
            "Next i",
            "If n = 2 Then GoTo Inside",
            "Debug.Print \"done \" & i"]);
}
