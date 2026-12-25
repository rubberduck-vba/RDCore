using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An <c>End</c> in a <c>Class_Terminate</c> ends the program there (<strong>MS-VBAL §5.4.2.22</strong>), whatever let go of the object: no statement that
/// follows runs, and no other object terminates (observed in Excel for a <c>Set</c>, and for a local at the end of its procedure).
/// </summary>
[TestClass]
public sealed class EndInTerminateTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Ender", ClassModule("Ender", "Option Explicit", "Public Held As Noisy", "Public Value As Long",
            "Private Sub Class_Terminate()", "    Debug.Print \"terminating\"", "    End", "    Debug.Print \"after End\"", "End Sub")),
        ("Caller", ClassModule("Caller", "Option Explicit",
            "Private Sub Class_Terminate()", "    Debug.Print \"terminating\"", "    EndIt", "    Debug.Print \"after End\"", "End Sub")),
        ("Stopper", ClassModule("Stopper", "Option Explicit",
            "Private Sub Class_Terminate()", "    Debug.Print \"terminating\"", "    Stop", "    Debug.Print \"after Stop\"", "End Sub")),
        ("Noisy", ClassModule("Noisy", "Option Explicit",
            "Private Sub Class_Terminate()", "    Debug.Print \"gone\"", "End Sub")),
    ];

    private static async Task<ExecuteResult> RunMainAsync(VBExecutionEngine engine, string[] main, params string[] others)
    {
        ExecuteResult? first = null;
        await InspectAsync(Classes, StandardModule("Program", ["Option Explicit", "Public Kept As Long", "Public Sub EndIt()", "    End", "End Sub", .. others,
            "Public Sub Main()", "    Debug.Print \"before\" & Kept", .. main, "    Debug.Print \"went on\"", "End Sub"]),
            (_, result, _) =>
            {
                first = result;
                return Task.CompletedTask;
            }, engine: engine);
        return first!;
    }

    private static void AssertEnded(ExecuteResult result, params string[] printed)
    {
        CollectionAssert.AreEqual(printed, result.Output.Select(line => line.Trim()).ToArray());
        Assert.AreEqual(ExecutionOutcome.Halted, result.Outcome, result.ErrorMessage);
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ObjectSetToNothing_EndsTheProgram(VBExecutionEngine engine)
        => AssertEnded(await RunMainAsync(engine, ["    Dim e As Ender", "    Set e = New Ender", "    Set e = Nothing"]), "before0", "terminating");

    // the program ends even when the caller has an On Error Resume Next.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task LocalAtTheEndOfItsProcedure_EndsTheProgram(VBExecutionEngine engine)
        => AssertEnded(await RunMainAsync(engine, ["    On Error Resume Next", "    Inner"],
            "Private Sub Inner()", "    Dim e As Ender", "    Set e = New Ender", "    Debug.Print \"inner\"", "End Sub"), "before0", "inner", "terminating");

    // the call is inside an expression: the statement that waited for the function does not run either.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task LocalAtTheEndOfAFunction_EndsTheProgram(VBExecutionEngine engine)
        => AssertEnded(await RunMainAsync(engine, ["    Debug.Print Inner() + 1"],
            "Private Function Inner() As Long", "    Dim e As Ender", "    Set e = New Ender", "    Inner = 1", "End Function"), "before0", "terminating");

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task LastStatementOfAProcedure_EndsTheProgram(VBExecutionEngine engine)
        => AssertEnded(await RunMainAsync(engine, ["    Inner"],
            "Private Sub Inner()", "    Dim e As Ender", "    Set e = New Ender", "    Set e = Nothing", "End Sub"), "before0", "terminating");

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task EndInAProcedureTheHandlerCalls_EndsTheProgram(VBExecutionEngine engine)
        => AssertEnded(await RunMainAsync(engine, ["    Dim c As Caller", "    Set c = New Caller", "    Set c = Nothing"]), "before0", "terminating");

    // neither the object it holds, nor another the procedure holds, terminates.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task OtherObjects_DoNotTerminate(VBExecutionEngine engine)
        => AssertEnded(await RunMainAsync(engine,
            ["    Dim e As Ender, k As Noisy", "    Set k = New Noisy", "    Set e = New Ender", "    Set e.Held = New Noisy", "    Set e = Nothing"]),
            "before0", "terminating");

    // the program ended as the first local was let go of: the second is not.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnotherLocalAtTheEndOfTheProcedure_DoesNotTerminate(VBExecutionEngine engine)
        => AssertEnded(await RunMainAsync(engine, ["    Inner"],
            "Private Sub Inner()", "    Dim e As Ender, k As Noisy", "    Set e = New Ender", "    Set k = New Noisy", "End Sub"), "before0", "terminating");

    // each way a statement goes on after it lets go of an object that nothing else holds: to the next line, into a block or past it, round a loop or out of
    // it, and past an error it raised.
    private static readonly (string Statements, string Printed)[] StatementsHoldingTheObject =
    [
        ("Take New Ender", "taken;terminating"),
        ("n = Make().Value", "terminating"),
        ("n = Make().Value|Show", "terminating"),
        ("If Make().Value = 0 Then|Debug.Print \"then\"|End If", "terminating"),
        ("If Make().Value = 1 Then|n = 1|Else|Debug.Print \"else\"|End If", "terminating"),
        ("Do|n = n + 1|Debug.Print n|Loop While Make().Value = 0 And n < 2", "1;terminating"),
        ("Do|n = n + 1|Loop Until Make().Value = 0", "terminating"),
        ("For n = Make().Value To 1|Debug.Print n|Next", "terminating"),
        ("For n = Make().Value To -1|Next", "terminating"),
        ("Select Case n|Case Make().Value|Debug.Print \"matched\"|End Select", "terminating"),
        ("Select Case n|Case Make().Value + 1|n = 1|Case Else|Debug.Print \"else\"|End Select", "terminating"),
        ("On Error Resume Next|n = 1 \\ Make().Value", "terminating"),
    ];

    public static IEnumerable<object[]> StatementsHoldingTheObjectInEachEngine
        => from row in StatementsHoldingTheObject
           from engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled }
           select new object[] { engine, row.Statements, row.Printed };

    [TestMethod]
    [DynamicData(nameof(StatementsHoldingTheObjectInEachEngine))]
    public async Task ObjectOnlyTheStatementHolds_EndsTheProgram(VBExecutionEngine engine, string statements, string printed)
        => AssertEnded(await RunMainAsync(engine, ["    Dim n As Long", .. statements.Split('|')],
            "Private Function Make() As Ender", "    Set Make = New Ender", "End Function",
            "Private Sub Take(ByVal o As Ender)", "    Debug.Print \"taken\"", "End Sub",
            "Private Sub Show()", "    Debug.Print \"shown\"", "End Sub"), ["before0", .. printed.Split(';')]);

    // the object goes when the call Sets the variable to what the parameter holds (MS-VBAL §5.3.1.11).
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ObjectReplacedThroughAByRefParameter_EndsTheProgram(VBExecutionEngine engine)
        => AssertEnded(await RunMainAsync(engine, ["    Dim e As Ender", "    Set e = New Ender", "    Debug.Print Cleared(e)"],
            "Private Function Cleared(ByRef o As Object) As Long", "    Set o = Nothing", "    Debug.Print \"cleared\"", "End Function"),
            "before0", "cleared", "terminating");

    // compiled code runs the loop: what it does after the object is let go of is not run.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ObjectLetGoOfInALoop_EndsTheProgram(VBExecutionEngine engine)
        => AssertEnded(await RunMainAsync(engine, ["    Counted 3"],
            "Private Sub Counted(ByVal n As Long)", "    Dim i As Long, e As Ender", "    For i = 1 To n", "        Set e = New Ender",
            "        Set e = Nothing", "        Debug.Print i", "    Next", "End Sub"), "before0", "terminating");

    // nothing follows in the body to stop at: the loop does not go round again. The Caller's End is in a procedure its handler calls.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Ender")]
    [DataRow(VBExecutionEngine.Compiled, "Ender")]
    [DataRow(VBExecutionEngine.Interpreter, "Caller")]
    [DataRow(VBExecutionEngine.Compiled, "Caller")]
    public async Task ObjectLetGoOfAtTheEndOfALoopsBody_EndsTheProgram(VBExecutionEngine engine, string className)
        => AssertEnded(await RunMainAsync(engine, ["    Counted 3"],
            "Private Sub Counted(ByVal n As Long)", $"    Dim i As Long, e As {className}", "    For i = 1 To n", "        Debug.Print i",
            $"        Set e = New {className}", "        Set e = Nothing", "    Next", "End Sub"), "before0", "1", "terminating");

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheNextRun_StartsFromTheStart(VBExecutionEngine engine)
    {
        ExecuteResult? second = null;
        await InspectAsync(Classes, StandardModule("Program", "Option Explicit", "Public Kept As Long", "Public Sub EndIt()", "End Sub", "Public Sub Main()",
            "    Debug.Print \"kept \" & Kept", "    Kept = 7", "    Dim e As Ender", "    Set e = New Ender", "    Set e = Nothing", "    Kept = 8", "End Sub"),
            async (_, _, again) => second = await again(), engine: engine);

        AssertEnded(second!, "kept 0", "terminating");
    }

    // a Stop with no debugger to wait in stops the program where it is, as a Stop anywhere does.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task StopInAHandler_StopsTheProgram(VBExecutionEngine engine)
    {
        var result = await RunMainAsync(engine, ["    Dim s As Stopper", "    Set s = New Stopper", "    Set s = Nothing"]);

        CollectionAssert.AreEqual(new[] { "before0", "terminating" }, result.Output.Select(line => line.Trim()).ToArray());
        Assert.AreEqual(ExecutionOutcome.Interrupted, result.Outcome, result.ErrorMessage);
    }
}
