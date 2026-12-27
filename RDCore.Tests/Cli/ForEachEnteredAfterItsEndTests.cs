using RDCore.Runtime.Compiled;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>For Each</c> that is over (it ran out, or <c>Exit For</c> or a jump left it) has no loop running: a <c>Next</c> reached from a jump back into its
/// body is error 92, after the body ran once more (MS-VBA, observed in Excel; RD-VBAL §5.4.2.4). A loop left by a <c>GoSub</c> or an error handler is not
/// over. Both engines do the same.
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

    // row QB27: Exit For leaves the control variable its value. A GoTo out of the loop ends it the same way.
    [TestMethod]
    [DataRow("Array(10, 20, 30)", "Exit For", DisplayName = "an array left by Exit For")]
    [DataRow("C", "Exit For", DisplayName = "a collection left by Exit For")]
    [DataRow("Array(10, 20, 30)", "GoTo Past", DisplayName = "an array left by GoTo")]
    public async Task ALoopThatWasLeft_JumpedBackInto_RunsTheBodyOnce_ThenItsNextIsError92(string collection, string leave)
        => await AssertPrintsAsync("body 2 10|err 92 2", [
            "Dim v As Variant, n As Long, C As New Collection",
            "C.Add 10: C.Add 20: C.Add 30",
            "On Error GoTo H",
            "For Each v In " + collection,
            "    n = n + 1",
            "    If n = 1 Then " + leave,
            "Inside:",
            "    Debug.Print \"body \" & n & \" \" & v",
            "    If n > 9 Then Exit For",
            "Next v",
            "Past:",
            "If n = 1 Then n = 2: GoTo Inside",
            "Debug.Print \"done \" & n",
            "Exit Sub",
            "H:",
            "Debug.Print \"err \" & Err.Number & \" \" & n"]);

    [TestMethod]
    public async Task TheError_UnderResumeNext_GoesOnAfterTheNext_WithTheVariantEmptied()
        => await AssertPrintsAsync("after 0 Integer|after 92 Empty|done 2", [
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
