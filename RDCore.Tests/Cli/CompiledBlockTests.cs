using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// The blocks whose state the frame holds, stepped by the interpreter inside compiled code: a <c>With</c>, and its <c>End With</c>
/// when letting go of the block's object destroys it (any other is compiled code's), and a <c>Select Case</c> or a <c>Case</c> compiled code does not
/// compare; and a <c>For Each</c> and its <c>Next</c>, which the interpreter runs for compiled code. What a block holds is let go of where the interpreter
/// lets go of it, so a <c>Class_Terminate</c> runs at the same place either way.
/// </summary>
[TestClass]
public sealed class CompiledBlockTests
{
    // an object whose Class_Terminate says so, and a procedure that says where the program is: called by compiled code, it runs before anything the caller
    // steps would let go of what a block held.
    private static readonly (string Name, string Source)[] Noisy =
        [("Noisy", ModuleWorkspace.ClassModule("Noisy", "Public Id As Long", "Private Sub Class_Terminate()", "    Debug.Print \"gone \" & Id", "End Sub"))];

    private static readonly string[] Helpers =
    [
        "Private Sub Report(ByVal N As Long)",
        "    Debug.Print \"at \" & N",
        "End Sub",
        "Private Function Made() As Variant",
        "    Dim A(1 To 2) As Variant",
        "    Set A(1) = New Noisy",
        "    A(1).Id = 1",
        "    Set A(2) = New Noisy",
        "    A(2).Id = 2",
        "    Made = A",
        "End Function",
    ];

    private static string WithHelpers(params string[] lines) => Program([.. lines, .. Helpers]);

    // the With is compiled code's; each call of .Add is a support call, made on the object the block holds; the For loop inside the block is compiled
    // code's, and so are the call of .Count inside an expression and the End With, the variable still holding the object.
    [TestMethod]
    public async Task AWith_IsOpenedByCompiledCode_AroundACompiledLoop()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Filled()",
            "End Sub",
            "Private Function Filled() As Long",
            "    Dim C As Collection, I As Long",
            "    Set C = New Collection",
            "    With C",
            "        For I = 1 To 3",
            "            .Add I",
            "            Filled = Filled + I",
            "        Next",
            "        Filled = Filled + .Count",
            "    End With",
            "End Function"), "Filled", recoveries: 0);

        Assert.IsFalse(
            compiled.Stepped.Any(reason
                => reason is { Kind: IneligibilityKind.Instruction, Detail: nameof(RDCore.Runtime.LanguageCore.Instructions.InstructionKind.With) }),
            string.Join("; ", compiled.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));
    }

    // MS-VBAL §5.4.2.21: End With lets go of the block's object, whose Class_Terminate runs there, before what compiled code calls next.
    [TestMethod]
    public async Task TheObjectOfAWith_IsLetGoOfAtItsEndWith()
        => await AssertAlikeAsync(WithHelpers(
            "Public Sub Main()",
            "    Debug.Print Held()",
            "End Sub",
            "Private Function Held() As Long",
            "    Dim I As Long",
            "    With New Noisy",
            "        .Id = 7",
            "        For I = 1 To 2",
            "            Held = Held + I",
            "        Next",
            "    End With",
            "    Report Held",
            "End Function"), "Held", recoveries: 1, classes: Noisy);

    // the element a For Each assigns V each pass is in V's cell, which compiled code reads: the statements of the body are its own. The Add of the
    // Collection is a support call, and so are the For Each and its Next.
    [TestMethod]
    public async Task AForEach_IsRunByTheInterpreterForCompiledCode_AroundACompiledBody()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Summed()",
            "End Sub",
            "Private Function Summed() As Long",
            "    Dim C As Collection, V As Variant, I As Long",
            "    Set C = New Collection",
            "    For I = 1 To 4",
            "        C.Add I * 10",
            "    Next",
            "    For Each V In C",
            "        Summed = Summed + V",
            "        I = I + 1",
            "    Next",
            "    Summed = Summed + I",
            "End Function"), "Summed", recoveries: 0);

    // the array a For Each reads is let go of when the loop ends, at its Next: the element V does not hold is gone before the call compiled code makes next.
    [TestMethod]
    public async Task AForEachThatEnds_LetsGoOfWhatItRead_BeforeCompiledCodeGoesOn()
        => await AssertAlikeAsync(WithHelpers(
            "Public Sub Main()",
            "    Debug.Print Ended()",
            "End Sub",
            "Private Function Ended() As Long",
            "    Dim V As Variant, I As Long",
            "    For Each V In Made()",
            "        I = I + 1",
            "    Next",
            "    Report I",
            "    Ended = I",
            "End Function"), "Ended", recoveries: 0, classes: Noisy);

    // an Exit For is a jump of compiled code out of the block: where it lands, what the block held is let go of before the call compiled code makes there.
    [TestMethod]
    public async Task AnExitForOutOfAForEach_LetsGoOfWhatItRead_WhereItLands()
        => await AssertAlikeAsync(WithHelpers(
            "Public Sub Main()",
            "    Debug.Print Left1()",
            "End Sub",
            "Private Function Left1() As Long",
            "    Dim V As Variant, I As Long",
            "    For Each V In Made()",
            "        I = I + 1",
            "        If I = 1 Then Exit For",
            "    Next",
            "    Report I",
            "    Left1 = I",
            "End Function"), "Left1", recoveries: 0, classes: Noisy);

    // an error a Terminate leaves unhandled ends the program at the Exit For that let go of the object's last reference (MS-VBA): nothing after it runs,
    // compiled or not. The activation is the interpreter's where the jump lands, which stops the program there.
    [TestMethod]
    public async Task AnErrorATerminateLeavesUnhandled_AtAnExitForOutOfAForEach_EndsTheProgramThere()
    {
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print \"before\"",
            "    Debug.Print Left1()",
            "End Sub",
            "Private Function Failings() As Collection",
            "    Set Failings = New Collection",
            "    Failings.Add New Failing",
            "    Failings.Add New Failing",
            "End Function",
            "Private Function Left1() As Long",
            "    Dim C As Collection, D As Collection, V As Variant, I As Long",
            "    Set C = Failings()",
            "    Set D = New Collection",
            "    For I = 1 To 1",
            "        For Each V In C",
            "            Set C = D",
            "            Exit For",
            "        Next",
            "        Debug.Print \"after the Exit For\"",
            "    Next",
            "End Function"), [("Failing", ModuleWorkspace.ClassModule("Failing", "Option Explicit",
                "Private Sub Class_Terminate()",
                "    Err.Raise 5",
                "End Sub"))], "| before | 5 ");
        var left = run["Left1"];
        Assert.IsNotNull(left.Body, string.Join("; ", left.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
        Assert.IsGreaterThan(0L, left.Body.WalkBacks, "Left1 ran on in compiled code after the Exit For");
    }

    // a Return from inside a For Each to a GoSub outside it leaves the block too.
    [TestMethod]
    public async Task AReturnOutOfAForEach_LetsGoOfWhatItRead_WhereItReturns()
        => await AssertAlikeAsync(WithHelpers(
            "Public Sub Main()",
            "    Debug.Print Back()",
            "End Sub",
            "Private Function Back() As Long",
            "    Dim V As Variant",
            "    GoSub Walk",
            "    Report Back",
            "    Exit Function",
            "Walk:",
            "    For Each V In Made()",
            "        Back = Back + 1",
            "        If Back = 1 Then Return",
            "    Next",
            "    Return",
            "End Function"), "Back", recoveries: 0, classes: Noisy);

    // a GoTo out of the block is a jump of compiled code too: the label it lands on lets go of what the block held, before the call compiled code makes there.
    [TestMethod]
    public async Task AGoToOutOfAForEach_LetsGoOfWhatItRead_WhereItLands()
        => await AssertAlikeAsync(WithHelpers(
            "Public Sub Main()",
            "    Debug.Print Jumped()",
            "End Sub",
            "Private Function Jumped() As Long",
            "    Dim V As Variant, I As Long",
            "    For Each V In Made()",
            "        I = I + 1",
            "        If I = 1 Then GoTo Out",
            "    Next",
            "Out:",
            "    Report I",
            "    Jumped = I",
            "End Function"), "Jumped", recoveries: 1, classes: Noisy);

    // an error in the loop goes to a handler outside it: the interpreter runs the instruction that fails, and what the block held is let go of before
    // compiled code goes on in the handler.
    [TestMethod]
    public async Task AnErrorToAHandlerOutsideAForEach_LetsGoOfWhatItRead_BeforeTheHandler()
        => await AssertAlikeAsync(WithHelpers(
            "Public Sub Main()",
            "    Debug.Print Caught()",
            "End Sub",
            "Private Function Caught() As Long",
            "    Dim V As Variant, I As Long",
            "    On Error GoTo Handler",
            "    For Each V In Made()",
            "        I = I + 1",
            "        If I = 1 Then I = I \\ 0",
            "    Next",
            "    Exit Function",
            "Handler:",
            "    Report I",
            "    Caught = I",
            "End Function"), "Caught", recoveries: 1, classes: Noisy);

    // an End in the loop ends the program there, in either engine, with what the block held.
    [TestMethod]
    public async Task AnEndInAForEach_EndsTheProgramThere()
        => await AssertAlikeAsync(WithHelpers(
            "Public Sub Main()",
            "    Ended",
            "    Debug.Print \"not reached\"",
            "End Sub",
            "Private Sub Ended()",
            "    Dim V As Variant, I As Long",
            "    For Each V In Made()",
            "        I = I + 1",
            "        Report I",
            "        If I = 1 Then End",
            "    Next",
            "End Sub"), "Ended", recoveries: 0, classes: Noisy);

    // the target of an inner With is evaluated against the outer one's object; each End With lets go of its own, the Collection's two objects with the outer.
    // The two calls of Add are support calls, made on the object the outer block holds. The inner End With is compiled code's, the Collection still holding
    // its object; the outer one, which destroys the Collection, is the interpreter's.
    [TestMethod]
    public async Task AnInnerWith_IsEvaluatedAgainstTheOuter_AndEachEndWithLetsGoOfItsOwn()
        => await AssertAlikeAsync(WithHelpers(
            "Public Sub Main()",
            "    Debug.Print Nested()",
            "End Sub",
            "Private Function Nested() As Long",
            "    Dim I As Long",
            "    With New Collection",
            "        .Add New Noisy",
            "        .Add New Noisy",
            "        With .Item(2)",
            "            .Id = 5",
            "            For I = 1 To 2",
            "                Nested = Nested + I",
            "            Next",
            "            Nested = Nested + .Id",
            "        End With",
            "        Report Nested",
            "    End With",
            "    Report Nested + 1",
            "End Function"), "Nested", recoveries: 4, classes: Noisy);

    // an Exit For out of a With inside the loop leaves the With without its End With: compiled code lets its object go where the interpreter does.
    [TestMethod]
    public async Task AnExitForOutOfAWith_LetsGoOfItsObject_WhereTheInterpreterDoes()
        => await AssertAlikeAsync(WithHelpers(
            "Public Sub Main()",
            "    Debug.Print Quit()",
            "End Sub",
            "Private Function Quit() As Long",
            "    Dim I As Long",
            "    For I = 1 To 3",
            "        With New Noisy",
            "            .Id = I",
            "            Quit = Quit + I",
            "            If I = 2 Then Exit For",
            "        End With",
            "    Next",
            "    Report Quit",
            "End Function"), "Quit", recoveries: 1, classes: Noisy);

    // a Select Case of a fixed-length String selector, and its Cases, are the interpreter's, and so is the Let of the String (three Selects, five Cases and
    // three Lets); the loop around them is compiled code's.
    [TestMethod]
    public async Task ASelectOfAFixedLengthString_IsSteppedByTheInterpreter()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Named()",
            "End Sub",
            "Private Function Named() As Long",
            "    Dim S As String * 1, I As Long",
            "    For I = 1 To 3",
            "        S = Chr$(96 + I)",
            "        Select Case S",
            "            Case \"a\"",
            "                Named = Named + 1",
            "            Case \"b\", \"c\"",
            "                Named = Named + 10",
            "        End Select",
            "    Next",
            "End Function"), "Named", recoveries: 11);

    // a Case of a value that is no scalar is compared by the interpreter, with the selector compiled code gave the frame; the other Cases are compiled code's.
    [TestMethod]
    public async Task ACaseOfAString_IsSteppedByTheInterpreter_WithTheSelector()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Mixed()",
            "End Sub",
            "Private Function Mixed() As Long",
            "    Dim I As Long",
            "    For I = 1 To 4",
            "        Select Case I",
            "            Case 1",
            "                Mixed = Mixed + 1",
            "            Case \"2\"",
            "                Mixed = Mixed + 10",
            "            Case 3",
            "                Mixed = Mixed + 100",
            "        End Select",
            "    Next",
            "End Function"), "Mixed", recoveries: 3);

    // a For Each whose body the interpreter runs, with nothing else in the procedure, keeps it in the interpreter: its Next, which the interpreter runs too,
    // is not a gain.
    [TestMethod]
    public async Task AForEachWhoseBodyTheInterpreterRuns_KeepsItsProcedureInterpreted()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim C As Collection",
            "    Set C = New Collection",
            "    C.Add 1",
            "    C.Add 2",
            "    Listed C",
            "End Sub",
            "Private Sub Listed(ByVal C As Collection)",
            "    Dim V As Variant",
            "    For Each V In C",
            "        Debug.Print V",
            "    Next",
            "End Sub"));

        Assert.IsNull(compiled["Listed"].Body);
        Assert.IsTrue(compiled["Listed"].Reasons.Any(reason => reason is { Kind: IneligibilityKind.Statement, Detail: "DebugPrint" }),
            string.Join("; ", compiled["Listed"].Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
    }
}
