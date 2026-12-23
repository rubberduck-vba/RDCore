using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>For</c> statement whose start, end or step compiled code does not do (MS-VBAL §5.4.2.3): the interpreter runs the statement once each time the
/// program enters the loop, and the loop's <c>Next</c> is compiled, whatever the type of the counter. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledRefusedOpenerTests
{
    // the class of P, a variable of the module declared As Object: within a For statement, what a member of it returns is an operand the interpreter
    // evaluates. Each member that a header calls counts its calls, and Count prints that it was called.
    private static readonly (string Name, string Source)[] Bags =
    [
        ("Bag", ModuleWorkspace.ClassModule("Bag", "Option Explicit",
            "Public Calls As Long",
            "Public Property Get Count() As Long", "    Calls = Calls + 1", "    Debug.Print \"count\"", "    Count = 5", "End Property",
            "Public Function Given(ByVal V As Variant) As Variant", "    Calls = Calls + 1", "    Given = V", "End Function",
            "Public Function Fails(ByVal N As Long) As Long", "    Calls = Calls + 1", "    Fails = 10 \\ N", "End Function",
            "Public Function Text() As String", "    Text = \"x\"", "End Function",
            "Public Function Size(ByVal S As String) As Long", "    Size = Len(S)", "End Function")),
    ];

    // Main runs its lines, then prints how many passes the loops of Walk made, what Walk left in Last, a variable of type, and how often a header called P.
    private static string Module(string type, string[] main, string[] walk) => Program(["Option Explicit", "Public P As Object", "Public Passes As Long",
        $"Public Last As {type}", "Public Sub Main()", "    Set P = New Bag", .. main,
        "    Debug.Print Passes & \",\" & Last & \",\" & P.Calls", "End Sub", .. walk]);

    private static string Walking(string type, params string[] lines) => Module(type, ["    Walk"], ["Private Sub Walk()", .. lines, "End Sub"]);

    // the program run by both engines alike, Walk compiled and never handed over for good, and the For statements that call P all the interpreter runs of it.
    private static async Task AssertOnlyTheForIsSteppedAsync(string program, long recoveries, string? expected = null)
    {
        var result = await AssertAlikeAsync(program, "Walk", recoveries, classes: Bags, expected: expected);

        var refused = program.Split("\r\n").Select((line, number) => (line, number))
            .Where(each => each.line.TrimStart().StartsWith("For ", StringComparison.Ordinal) && each.line.Contains("P.", StringComparison.Ordinal))
            .Select(each => each.number).ToArray();
        CollectionAssert.AreEqual(refused, result.Stepped.Select(reason => reason.Location!.Value.Range.Start.Line).Distinct().Order().ToArray(),
            string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));
    }

    // Count prints when it is called: a header evaluated again at a pass prints again.
    [TestMethod]
    public async Task ALateBoundEnd_IsTheInterpreters_ItsNextCompiled()
        => await AssertOnlyTheForIsSteppedAsync(Walking("Long",
            "    Dim I As Long, T As Long",
            "    For I = 1 To P.Count",
            "        T = (T + I) Mod 7919",
            "        Passes = Passes + 1",
            "    Next",
            "    Last = T"), recoveries: 1);

    // the end and the step are read back in the counter's type, and the loop counts up or down with them.
    [TestMethod]
    [DataRow("Long", "P.Given(2) To 5", DisplayName = "the start")]
    [DataRow("Long", "1 To P.Given(5)", DisplayName = "the end")]
    [DataRow("Long", "1 To 9 Step P.Given(3)", DisplayName = "the step")]
    [DataRow("Integer", "1 To P.Given(5)", DisplayName = "an Integer")]
    [DataRow("Single", "0.5 To P.Given(2.25) Step 0.5", DisplayName = "a Single")]
    [DataRow("Double", "0 To 2 Step P.Given(0.25)", DisplayName = "a Double")]
    [DataRow("Currency", "1 To P.Given(2.5) Step 0.5", DisplayName = "a Currency")]
    [DataRow("Date", "1 To P.Given(3) Step 0.5", DisplayName = "a Date")]
    [DataRow("Long", "5 To P.Given(1) Step -2", DisplayName = "a Long counting down")]
    [DataRow("Double", "2 To 1 Step P.Given(-0.5)", DisplayName = "a Double counting down")]
    [DataRow("Long", "5 To P.Given(1)", DisplayName = "no pass")]
    public async Task ALoopWhoseHeaderTheInterpreterRuns_IsSteppedByCompiledCode(string type, string header)
        => await AssertOnlyTheForIsSteppedAsync(Walking(type,
            $"    Dim I As {type}",
            $"    For I = {header}",
            "        Passes = Passes + 1",
            "    Next",
            "    Last = I"), recoveries: 1);

    // the counter is the caller's variable, which the For assigns in the interpreter and the Next in compiled code.
    [TestMethod]
    public async Task ACounterPassedByReference_IsSteppedInTheCallersVariable()
        => await AssertOnlyTheForIsSteppedAsync(Module("Long",
            ["    Dim K As Long", "    Walk K", "    Last = K"],
            [
                "Private Sub Walk(I As Long)",
                "    For I = 1 To P.Given(4)",
                "        Passes = Passes + I",
                "    Next",
                "End Sub",
            ]), recoveries: 1);

    // the inner loop has another end each time it is entered.
    [TestMethod]
    public async Task ANestedLoop_IsHandedOver_OnceForEachTimeItIsEntered()
        => await AssertOnlyTheForIsSteppedAsync(Walking("Long",
            "    Dim I As Long, K As Long",
            "    For K = 1 To 3",
            "        For I = 1 To P.Given(K + 1)",
            "            Passes = Passes + I",
            "        Next",
            "        Last = Last * 10 + I",
            "    Next"), recoveries: 3);

    // the end is the one N gave when the loop was entered; the Next steps the counter from what the body assigned it.
    [TestMethod]
    public async Task ABodyThatAssignsTheCounterAndWhatTheEndRead_ChangesTheCounterOnly()
        => await AssertOnlyTheForIsSteppedAsync(Walking("Long",
            "    Dim I As Long, N As Long",
            "    N = 6",
            "    For I = 1 To P.Given(N)",
            "        N = 2",
            "        If I = 3 Then I = 4",
            "        Passes = Passes + 1",
            "    Next",
            "    Last = I"), recoveries: 1);

    [TestMethod]
    public async Task ALoopLeftByExitFor_IsOpenedAgainWithItsNewEnd()
        => await AssertOnlyTheForIsSteppedAsync(Walking("Long",
            "    Dim I As Long, K As Long",
            "    For K = 1 To 2",
            "        For I = 1 To P.Given(K * 3)",
            "            Passes = Passes + 1",
            "            If K = 1 And I = 2 Then Exit For",
            "        Next",
            "    Next",
            "    Last = I"), recoveries: 2);

    // with no handler in Walk, the error is its caller's: the activation is over, and nothing goes on in compiled code.
    [TestMethod]
    public async Task AnErrorInTheHeader_WithNoHandler_IsTheCallers()
        => await AssertOnlyTheForIsSteppedAsync(Module("Long",
            ["    On Error Resume Next", "    Walk", "    Last = Err.Number"],
            [
                "Private Sub Walk()",
                "    Dim I As Long",
                "    For I = 1 To P.Fails(0)",
                "        Passes = Passes + 1",
                "    Next",
                "End Sub",
            ]), recoveries: 0);

    [TestMethod]
    public async Task AnErrorInTheHeader_GoesToTheHandler()
        => await AssertOnlyTheForIsSteppedAsync(Walking("Long",
            "    Dim I As Long",
            "    On Error GoTo Failed",
            "    For I = 1 To P.Fails(0)",
            "        Passes = Passes + 1",
            "    Next",
            "    Exit Sub",
            "Failed:",
            "    Last = Err.Number"), recoveries: 1);

    // MS-VBAL §5.4.4.1: the body runs, untested, and the Next steps the counter with the end and the step of a loop never given any: a 0 end, and a step of
    // 1, or of 0 for a loop that writes a Step. The passes and the counter are MS-VBA's, observed in Excel (ForHeaderResumeNextTests).
    [TestMethod]
    [DataRow("1 To P.Fails(0)", "| 1,1,", DisplayName = "the end")]
    [DataRow("1 To 3 Step P.Fails(0)", "| 3,0,", DisplayName = "the step")]
    public async Task AnErrorInTheHeader_UnderResumeNext_RunsTheBody(string header, string expected)
        => await AssertOnlyTheForIsSteppedAsync(Walking("Long",
            "    Dim I As Long",
            "    On Error Resume Next",
            $"    For I = {header}",
            "        Passes = Passes + 1",
            "        If Passes > 2 Then Exit For",
            "    Next",
            "    Last = I"), recoveries: 1, expected);

    // the second time, the header fails, and the loop keeps the end of 10 the first time gave it. The passes and the counter are MS-VBA's, observed in Excel
    // (ForHeaderResumeNextTests).
    [TestMethod]
    public async Task AnErrorInTheHeader_OfASecondEntry_LeavesTheLoopTheEndItHad()
        => await AssertOnlyTheForIsSteppedAsync(Walking("Long",
            "    Dim I As Long, K As Long, N As Long",
            "    On Error Resume Next",
            "    N = 1",
            "    For K = 1 To 2",
            "        For I = 1 To P.Fails(N)",
            "            Passes = Passes + 1",
            "            If K = 1 And I >= 2 Then Exit For",
            "            If Passes > 6 Then Exit For",
            "        Next",
            "        N = 0",
            "    Next",
            "    Last = I"), recoveries: 2, "| 7,6,");

    // the Next fails too, and its error goes to the handler: 6, after two passes, as BoundAssignmentTests has it.
    [TestMethod]
    public async Task ACounterThatLeavesTheRangeOfItsType_IsAnOverflowAtTheNext()
        => await AssertOnlyTheForIsSteppedAsync(Walking("Long",
            "    Dim I As Integer",
            "    On Error GoTo Failed",
            "    For I = 32766 To P.Given(32767)",
            "        Passes = Passes + 1",
            "    Next",
            "    Exit Sub",
            "Failed:",
            "    Last = Err.Number"), recoveries: 2, "| 2,6,");

    // the loop's For statement never runs: its body runs once, with the counter at 0, and its Next steps the counter past a 0 end. MS-VBA, observed in Excel
    // (ForLoopNotInitializedTests).
    [TestMethod]
    public async Task AGoSubIntoTheLoop_ItsForNeverRun_RunsTheLoopToA0End()
    {
        var compiled = await AssertAlikeAsync(Walking("Long",
            "    Dim I As Long",
            "    GoSub Inside",
            "    Passes = Passes + 100",
            "    Exit Sub",
            "    For I = 1 To P.Given(3)",
            "Inside:",
            "        Passes = Passes + 1",
            "        If Passes > 4 Then Exit For",
            "    Next",
            "    Last = I",
            "    Return"), Bags, "| 101,1,");

        Assert.IsNotNull(compiled["Walk"].Body, "Walk is compiled");
    }

    // a GoTo from a loop inside the For to before it opens the For again, with the end N has then. The loop inside is entered at its last instruction the
    // second time, and falls through to the statement after it: the For runs to its new end.
    [TestMethod]
    public async Task AForOpenedAgainFromALoopInsideIt_RunsToItsNewEnd()
        => _ = await AssertAlikeAsync(Walking("Long",
            "    Dim I As Long, N As Long, S As String",
            "    N = 1",
            "Again:",
            "    For I = 1 To P.Given(N)",
            "        Do",
            "            S = S & P.Text",
            "            If P.Size(S) = 3 Then GoTo Again",
            "Inside:",
            "        Loop Until P.Size(S) >= 4 Or P.Size(S) = 1",
            "        Passes = Passes + 1",
            "        If Passes = 1 Then",
            "            N = 3",
            "            S = \"aa\"",
            "            GoTo Inside",
            "        End If",
            "    Next",
            "    Last = I"), Bags);
}
