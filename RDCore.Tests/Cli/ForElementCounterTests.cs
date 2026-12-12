using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL §5.4.2.3 and §5.6.16.6: the control variable of a <c>For</c> loop is any bound variable expression, which an element of an array
/// (§5.6.13.1) and a field of a record (§5.6.12) are. The expected output of each program is what Excel 16.0 printed, measured 2026-12-12
/// (C:\Dev\Claude\oracle\for-element-counter\results-2026-12-12.md). Each program runs in the interpreter and in compiled code alike.
/// </summary>
[TestClass]
public sealed class ForElementCounterTests
{
    [TestMethod]
    public async Task AnElementOfAFixedArray_AsTheCounter_CountsThatElement()
        // Excel: "fixed element: 4 0"
        => await AssertRunsAsync(Program(
            "Private a(0 To 1) As Long",
            "Public Sub Main()",
            "    For a(0) = 1 To 3",
            "    Next",
            "    Debug.Print a(0) & \" \" & a(1)",
            "End Sub"), "| 4 0 |");

    [TestMethod]
    public async Task AnElementOfADynamicArray_AsTheCounter_CountsThatElement()
        // Excel: "dynamic element: 0 4"
        => await AssertRunsAsync(Program(
            "Private d() As Long",
            "Public Sub Main()",
            "    ReDim d(1)",
            "    For d(1) = 1 To 3",
            "    Next",
            "    Debug.Print d(0) & \" \" & d(1)",
            "End Sub"), "| 0 4 |");

    [TestMethod]
    public async Task AnElementAsTheCounter_NamedAgainAfterNext_CountsThatElement()
        // Excel: "explicit next: 0 4"
        => await AssertRunsAsync(Program(
            "Private a(0 To 1) As Long",
            "Public Sub Main()",
            "    For a(1) = 1 To 3",
            "    Next a(1)",
            "    Debug.Print a(0) & \" \" & a(1)",
            "End Sub"), "| 0 4 |");

    [TestMethod]
    public async Task AnElementGivenToAParamArray_AsTheCounter_IsTheCellTheParamArrayHolds()
        // Excel: "paramarray held: 0|4|4": p(0) before, then p(0) and a(0) after.
        => await AssertRunsAsync(Program(
            "Private a(0) As Long",
            "Private Sub F(ParamArray p() As Variant)",
            "    Dim s As String",
            "    s = p(0)",
            "    For a(0) = 1 To 3",
            "    Next",
            "    Debug.Print s & \"|\" & p(0) & \"|\" & a(0)",
            "End Sub",
            "Public Sub Main()",
            "    F a(0)",
            "End Sub"), "| 0|4|4 |");

    [TestMethod]
    public async Task AFieldOfARecord_AsTheCounter_CountsThatField()
        // Excel: "record field: 4"
        => await AssertRunsAsync(Program(
            "Private Type TCount",
            "    N As Long",
            "End Type",
            "Private t As TCount",
            "Public Sub Main()",
            "    For t.N = 1 To 3",
            "    Next",
            "    Debug.Print t.N",
            "End Sub"), "| 4 |");

    // the three below: C:\Dev\Claude\oracle\for-counter-index\README.md, Excel 16.0, 2026-12-12. The counter's place, subscript included, is evaluated once
    // for the start assignment and once for each Next, which reads, increments, writes and compares that same cell.
    [TestMethod]
    public async Task ASubscriptOfTheCounter_IsEvaluatedOnceForTheStartAndOnceForEachNext()
        // Excel: "index count: calls 7 steps 6 a 1 1 1 4"
        => await AssertRunsAsync(Program(
            "Private a(0 To 3) As Long",
            "Private calls As Long",
            "Private Function Ix() As Long",
            "    calls = calls + 1",
            "    Ix = calls - 1",
            "    If Ix > 3 Then Ix = 3",
            "End Function",
            "Public Sub Main()",
            "    Dim steps As Long",
            "    For a(Ix()) = 1 To 3",
            "        steps = steps + 1",
            "    Next",
            "    Debug.Print calls & \" \" & steps & \" \" & a(0) & \" \" & a(1) & \" \" & a(2) & \" \" & a(3)",
            "End Sub"), "| 7 6 1 1 1 4 |");

    [TestMethod]
    public async Task ASubscriptOfTheCounter_NamedAgainAfterNext_IsNotEvaluatedAgainThere()
        // Excel: "next index: calls 4 steps 3 a 4"
        => await AssertRunsAsync(Program(
            "Private a(0 To 3) As Long",
            "Private calls As Long",
            "Private Function Ix() As Long",
            "    calls = calls + 1",
            "End Function",
            "Public Sub Main()",
            "    Dim steps As Long",
            "    For a(Ix()) = 1 To 3",
            "        steps = steps + 1",
            "    Next a(Ix())",
            "    Debug.Print calls & \" \" & steps & \" \" & a(0)",
            "End Sub"), "| 4 3 4 |");

    [TestMethod]
    public async Task AReDimOfTheCountersArray_InsideTheLoop_RaisesNothing_AndTheNextNextReadsTheNewArray()
        // Excel: "redim inside: err 0 steps 5 ubound 5 d1 0": the loop does not lock its array (no error 10); a successful ReDim resets d(1), so the
        // loop is bounded by the Exit For.
        => await AssertRunsAsync(Program(
            "Private d() As Long",
            "Public Sub Main()",
            "    Dim e As Long, steps As Long",
            "    ReDim d(1)",
            "    On Error Resume Next",
            "    For d(1) = 1 To 3",
            "        steps = steps + 1",
            "        ReDim d(5)",
            "        If e = 0 Then e = Err.Number",
            "        Err.Clear",
            "        If steps >= 5 Then Exit For",
            "    Next",
            "    Debug.Print e & \" \" & steps & \" \" & UBound(d) & \" \" & d(1)",
            "End Sub"), "| 0 5 5 0 |");

    // the counter is a place any Let assignment writes (§5.6.16.6): a field of the record a With block names, an element or a variable named through
    // its module. The For semantics are measured above; these are ordinary assignments of a variable.
    [TestMethod]
    public async Task AFieldOfTheWithBlocksRecord_AsTheCounter_CountsThatField()
        => await AssertRunsAsync(Program(
            "Private Type TCount",
            "    N As Long",
            "End Type",
            "Private t As TCount",
            "Public Sub Main()",
            "    With t",
            "        For .N = 1 To 3",
            "        Next",
            "    End With",
            "    Debug.Print t.N",
            "End Sub"), "| 4 |");

    [TestMethod]
    public async Task AnElementOfAnArrayNamedThroughItsModule_AsTheCounter_CountsThatElement()
        => await AssertRunsAsync(Program(
            "Public Sub Main()",
            "    For Module1.a(0) = 1 To 3",
            "    Next",
            "    Debug.Print Module1.a(0) & \" \" & Module1.a(1)",
            "End Sub"), "| 4 0 |", ("Module1", ModuleWorkspace.StandardModule("Module1", "Public a(0 To 1) As Long")));

    [TestMethod]
    public async Task AVariableNamedThroughItsModule_AsTheCounter_CountsThatVariable()
        => await AssertRunsAsync(Program(
            "Public Sub Main()",
            "    For Module1.v = 1 To 3",
            "    Next",
            "    Debug.Print Module1.v",
            "End Sub"), "| 4 |", ("Module1", ModuleWorkspace.StandardModule("Module1", "Public v As Long")));

    private static async Task AssertRunsAsync(string program, string expected, params (string Name, string Source)[] modules)
    {
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, modules);
        CompiledExecutionTests.RequirePayloads();
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, modules);
        StringAssert.Contains(interpreted, expected, $"interpreter: {interpreted}; compiled: {compiled}");
        StringAssert.Contains(compiled, expected, $"interpreter: {interpreted}; compiled: {compiled}");
    }

    private static async Task<string> RunAsync(string program, VBExecutionEngine engine, (string Name, string Source)[] modules)
    {
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectWithModulesAsync(modules, program, (_, run, _) =>
        {
            observed = Observed(run);
            return Task.CompletedTask;
        }, engine: engine);
        return observed;
    }
}
