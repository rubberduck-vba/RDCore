using RDCore.Runtime.Compiled;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.LanguageCore.Instructions;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>For</c> statement whose start, end or step is late-bound (MS-VBAL §5.4.2.3): its header costs at most one hand-over to the interpreter each time
/// the program enters the loop, and its <c>Next</c> none, whatever the type of the counter. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledRefusedOpenerTests
{
    // the class of P, a variable of the module declared As Object, whose members the headers call. Count, Given and Fails count their calls;
    // Count and Named print when they are called.
    private static readonly (string Name, string Source)[] Bags =
    [
        ("Bag", ModuleWorkspace.ClassModule("Bag", "Option Explicit",
            "Public Calls As Long",
            "Public Property Get Count() As Long", "    Calls = Calls + 1", "    Debug.Print \"count\"", "    Count = 5", "End Property",
            "Public Function Given(ByVal V As Variant) As Variant", "    Calls = Calls + 1", "    Given = V", "End Function",
            "Public Function Fails(ByVal N As Long) As Long", "    Calls = Calls + 1", "    Fails = 10 \\ N", "End Function",
            "Public Function Named(ByVal Which As String, ByVal V As Variant) As Variant", "    Debug.Print Which", "    Named = V", "End Function",
            "Public Function Bump(N As Long) As Long", "    N = N + 10", "    Bump = N", "End Function",
            "Public Function Holder() As Object", "    Set Holder = New Valued", "End Function",
            "Public Function Text() As String", "    Text = \"x\"", "End Function",
            "Public Function Size(ByVal S As String) As Long", "    Size = Len(S)", "End Function")),
        ("Valued", ModuleWorkspace.ClassModule("Valued",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = 3", "End Property")),
    ];

    // Main runs its lines, then prints how many passes the loops of Walk made, what Walk left in Last, a variable of type, and how often a header called P.
    private static string Module(string type, string[] main, string[] walk) => Program(["Option Explicit", "Public Enum Level", "    Low = 1", "    High = 3",
        "End Enum", "Public Const Four As Long = 4", "Public P As Object", "Public Passes As Long", $"Public Last As {type}", "Public Sub Main()",
        "    Set P = New Bag", .. main,
        "    Debug.Print Passes & \",\" & Last & \",\" & P.Calls", "End Sub", .. walk]);

    private static string Walking(string type, params string[] lines) => Module(type, ["    Walk"], ["Private Sub Walk()", .. lines, "End Sub"]);

    // the program run by both engines alike, Walk compiled and never handed over for good, no Next of it the interpreter's, and no more instructions or loops
    // handed over than atMost. A Next the interpreter runs is reported by its instruction's kind, at its For.
    private static async Task AssertTheNextIsCompiledAsync(string program, long atMost, string? expected = null)
    {
        var compiled = await AssertAlikeAsync(program, Bags, expected);

        Assert.IsTrue(compiled.TryGetValue("Walk", out var result), "Walk was not called");
        Assert.IsNotNull(result.Body, string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
        Assert.IsFalse(result.Stepped.Any(reason => reason.Kind is IneligibilityKind.Instruction && reason.Detail == nameof(InstructionKind.ForNext)),
            "the interpreter runs a Next");

        // under the random walk-back every activation may be handed to the interpreter, which is what that run is for.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(0L, result.Body.WalkBacks, "Walk's walk-backs");
            Assert.IsLessThanOrEqualTo(atMost, result.Body.Recoveries, "Walk's recoveries");
        }
    }

    // Count prints when it is called: a header evaluated again at a pass prints again.
    [TestMethod]
    public async Task ALateBoundEnd_IsEvaluatedOnce_AndTheNextIsCompiled()
        => await AssertTheNextIsCompiledAsync(Walking("Long",
            "    Dim I As Long, T As Long",
            "    For I = 1 To P.Count",
            "        T = (T + I) Mod 7919",
            "        Passes = Passes + 1",
            "    Next",
            "    Last = T"), atMost: 1);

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
    [DataRow("LongPtr", "1 To P.Given(3)", DisplayName = "a LongPtr")]
    [DataRow("Integer", "5 To 1 Step P.Given(-2)", DisplayName = "an Integer counting down, to an end of its type")]
    [DataRow("Long", "P.Given(1) To Four", DisplayName = "to a constant of the counter's type")]
    public async Task ALoopOfALateBoundHeader_IsSteppedByCompiledCode(string type, string header)
        => await AssertTheNextIsCompiledAsync(Walking(type,
            $"    Dim I As {type}",
            $"    For I = {header}",
            "        Passes = Passes + 1",
            "    Next",
            "    Last = I"), atMost: 1);

    // an enumeration, whose members are 1 and 3, and the types that hold 1 to 3 as they are: three passes, and the counter at 4, as MS-VBA has it for the
    // same bounds written as constants (observed in Excel).
    [TestMethod]
    [DataRow("Byte", "1 To P.Given(3)", DisplayName = "a Byte")]
    [DataRow("LongLong", "1 To P.Given(3)", DisplayName = "a LongLong")]
    [DataRow("Level", "1 To P.Given(3)", DisplayName = "an enumeration")]
    [DataRow("Level", "P.Given(1) To High", DisplayName = "to a member of the enumeration")]
    public async Task ALoopFrom1To3_MakesThreePasses(string type, string header)
        => await AssertTheNextIsCompiledAsync(Walking(type,
            $"    Dim I As {type}",
            $"    For I = {header}",
            "        Passes = Passes + 1",
            "    Next",
            "    Last = I"), atMost: 1, "| 3,4,");

    // the counter is the caller's variable, which the For and the Next both assign.
    [TestMethod]
    public async Task ACounterPassedByReference_IsSteppedInTheCallersVariable()
        => await AssertTheNextIsCompiledAsync(Module("Long",
            ["    Dim K As Long", "    Walk K", "    Last = K"],
            [
                "Private Sub Walk(I As Long)",
                "    For I = 1 To P.Given(4)",
                "        Passes = Passes + I",
                "    Next",
                "End Sub",
            ]), atMost: 1);

    // the inner loop has another end each time it is entered.
    [TestMethod]
    public async Task ANestedLoop_IsHandedOver_AtMostOnceForEachTimeItIsEntered()
        => await AssertTheNextIsCompiledAsync(Walking("Long",
            "    Dim I As Long, K As Long",
            "    For K = 1 To 3",
            "        For I = 1 To P.Given(K + 1)",
            "            Passes = Passes + I",
            "        Next",
            "        Last = Last * 10 + I",
            "    Next"), atMost: 3);

    // the end is the one N gave when the loop was entered; the Next steps the counter from what the body assigned it.
    [TestMethod]
    public async Task ABodyThatAssignsTheCounterAndWhatTheEndRead_ChangesTheCounterOnly()
        => await AssertTheNextIsCompiledAsync(Walking("Long",
            "    Dim I As Long, N As Long",
            "    N = 6",
            "    For I = 1 To P.Given(N)",
            "        N = 2",
            "        If I = 3 Then I = 4",
            "        Passes = Passes + 1",
            "    Next",
            "    Last = I"), atMost: 1);

    [TestMethod]
    public async Task ALoopLeftByExitFor_IsOpenedAgainWithItsNewEnd()
        => await AssertTheNextIsCompiledAsync(Walking("Long",
            "    Dim I As Long, K As Long",
            "    For K = 1 To 2",
            "        For I = 1 To P.Given(K * 3)",
            "            Passes = Passes + 1",
            "            If K = 1 And I = 2 Then Exit For",
            "        Next",
            "    Next",
            "    Last = I"), atMost: 2);

    // each prints its name when it is called: a call made twice, left out or made in another order prints otherwise.
    [TestMethod]
    public async Task TheStartTheEndAndTheStep_AreCalledInTheSameOrder_EachTimeTheLoopIsEntered()
        => await AssertTheNextIsCompiledAsync(Walking("Long",
            "    Dim I As Long, K As Long",
            "    For K = 1 To 2",
            "        For I = P.Named(\"start\", 1) To P.Named(\"end\", 5) Step P.Named(\"step\", 2)",
            "            Passes = Passes + I",
            "        Next",
            "    Next",
            "    Last = I"), atMost: 2);

    // the end's call changes the variable the start reads.
    [TestMethod]
    public async Task AStartTheEndsCallChanges_IsTheSameInBothEngines()
        => await AssertTheNextIsCompiledAsync(Walking("Long",
            "    Dim I As Long, A As Long",
            "    A = 1",
            "    For I = A To P.Bump(A)",
            "        Passes = Passes + I",
            "    Next",
            "    Last = A"), atMost: 1);

    // an end that is converted to the counter's type, or whose conversion fails: the error, its line and the counter are the same in both engines. One
    // hand-over is the header's, and one is left for the statement that prints Erl.
    [TestMethod]
    [DataRow("Long", "P.Given(Null)", DisplayName = "Null")]
    [DataRow("Long", "P.Given(\"abc\")", DisplayName = "a String that is not a number")]
    [DataRow("Long", "P.Given(\"3\")", DisplayName = "a String that is a number")]
    [DataRow("Long", "P.Given(Empty)", DisplayName = "Empty")]
    [DataRow("Long", "P.Holder", DisplayName = "an object with a default member")]
    [DataRow("Integer", "P.Given(40000)", DisplayName = "a Long an Integer does not hold")]
    public async Task AnEndOfAnotherType_IsConvertedOrFails_TheSameInBothEngines(string type, string end)
        => await AssertTheNextIsCompiledAsync(Walking(type,
            $"    Dim I As {type}",
            "    On Error GoTo Failed",
            $"    For I = 1 To {end}",
            "        Passes = Passes + 1",
            "    Next",
            "Failed:",
            "    Debug.Print Err.Number; Erl; I"), atMost: 2);

    // the handler gives N a value the end can be computed from, then runs the header again, or goes on in the body with a loop never given an end.
    [TestMethod]
    [DataRow("Resume", 3L, DisplayName = "Resume")]
    [DataRow("Resume Next", 2L, DisplayName = "Resume Next")]
    public async Task AHandlerOfAFailingHeader_ThatResumes_GoesOnTheSameInBothEngines(string resume, long atMost)
        => await AssertTheNextIsCompiledAsync(Walking("Long",
            "    Dim I As Long, N As Long",
            "    On Error GoTo Failed",
            "    For I = 1 To P.Fails(N)",
            "        Passes = Passes + 1",
            "    Next",
            "    Last = I",
            "    Exit Sub",
            "Failed:",
            "    N = 5",
            $"    {resume}"), atMost);

    // a loop whose body is late-bound too, beside a compiled loop or inside one, is handed over once each time it is entered, and not at each of its 5
    // passes.
    [TestMethod]
    [DataRow("For K = 1 To 3|T = T + K|Next|For I = 1 To P.Given(5)|S = S & P.Text|Next", 1L, DisplayName = "beside a compiled loop")]
    [DataRow("For K = 1 To 3|T = T + K|For I = 1 To P.Given(5)|S = S & P.Text|Next|Next", 3L, DisplayName = "inside a compiled loop")]
    public async Task ALoopWhoseBodyIsLateBoundToo_IsHandedOver_AtMostOnceForEachTimeItIsEntered(string loops, long atMost)
        => await AssertTheNextIsCompiledAsync(Walking("Long", [
            "Dim I As Long, K As Long, T As Long, S As String",
            .. loops.Split('|'),
            "Debug.Print S",
            "Passes = T",
            "Last = I"]), atMost);

    // MS-VBAL §5.4.4.1: the body runs, untested, and the Next steps the counter with the end and the step of a loop never given any: a 0 end, and a step of
    // 1, or of 0 for a loop that writes a Step. The passes and the counter are MS-VBA's, observed in Excel (ForHeaderResumeNextTests).
    [TestMethod]
    [DataRow("1 To P.Fails(0)", "| 1,1,", DisplayName = "the end")]
    [DataRow("1 To 3 Step P.Fails(0)", "| 3,0,", DisplayName = "the step")]
    public async Task AnErrorInTheHeader_UnderResumeNext_RunsTheBody(string header, string expected)
        => await AssertTheNextIsCompiledAsync(Walking("Long",
            "    Dim I As Long",
            "    On Error Resume Next",
            $"    For I = {header}",
            "        Passes = Passes + 1",
            "        If Passes > 2 Then Exit For",
            "    Next",
            "    Last = I"), atMost: 1, expected);

    // the second time, the header fails, and the loop keeps the end of 10 the first time gave it. The passes and the counter are MS-VBA's, observed in Excel
    // (ForHeaderResumeNextTests).
    [TestMethod]
    public async Task AnErrorInTheHeader_OfASecondEntry_LeavesTheLoopTheEndItHad()
        => await AssertTheNextIsCompiledAsync(Walking("Long",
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
            "    Last = I"), atMost: 2, "| 7,6,");

    // the Next fails too, and its error goes to the handler: 6, after two passes, as BoundAssignmentTests has it.
    [TestMethod]
    public async Task ACounterThatLeavesTheRangeOfItsType_IsAnOverflowAtTheNext()
        => await AssertTheNextIsCompiledAsync(Walking("Long",
            "    Dim I As Integer",
            "    On Error GoTo Failed",
            "    For I = 32766 To P.Given(32767)",
            "        Passes = Passes + 1",
            "    Next",
            "    Exit Sub",
            "Failed:",
            "    Last = Err.Number"), atMost: 2, "| 2,6,");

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
    // second time, and falls through to the statement after it: the For runs to its new end, 3. Four passes: one of the first loop, three of the second.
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
            "    Last = I"), Bags, "| 4,4,2 |");
}
