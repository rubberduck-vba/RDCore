using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A late-bound call of a member of an object variable declared <c>As Object</c> (MS-VBAL §5.6.12), compiled: compiled code finds the member of its name the
/// object's class has, as the interpreter finds it, and calls it when it takes the call as the call was compiled; an object of any other class, and
/// <c>Nothing</c>, are the interpreter's. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledLateBoundCallTests
{
    // each row folds what each call gives into the number it prints, in order: a call made on the wrong object, of the wrong member, or with the wrong
    // argument is another number. Tally and Tripled have members of the same names and shapes, which do different things; Widened has a Half that takes
    // another type; ByOnes has its members only through the interface it implements.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Tally", ModuleWorkspace.ClassModule("Tally", "Option Explicit",
            "Private mTotal As Long",
            "Public Sub Add(ByVal N As Long)",
            "    mTotal = mTotal * 3 + N",
            "End Sub",
            "Public Function Total() As Long",
            "    Total = mTotal",
            "End Function",
            "Public Function Twice(ByVal N As Long) As Long",
            "    Twice = N * 2 + mTotal",
            "End Function",
            "Public Sub Bump(ByRef N As Long)",
            "    N = N * 2 + 1",
            "End Sub",
            "Public Property Get Count() As Long",
            "    Count = mTotal Mod 7",
            "End Property",
            "Public Function Half(ByVal N As Long) As Double",
            "    Half = N \\ 2 + mTotal",
            "End Function",
            "Public Function Big() As Integer",
            "    Big = 30000",
            "End Function")),
        ("Tripled", ModuleWorkspace.ClassModule("Tripled", "Option Explicit",
            "Private mTotal As Long",
            "Public Sub Add(ByVal N As Long)",
            "    mTotal = mTotal * 5 + N * 3",
            "End Sub",
            "Public Function Total() As Long",
            "    Total = mTotal + 1",
            "End Function")),
        ("Widened", ModuleWorkspace.ClassModule("Widened", "Option Explicit",
            "Public Function Half(ByVal N As Double) As Double",
            "    Half = N / 4",
            "End Function")),
        ("ICounter", ModuleWorkspace.ClassModule("ICounter", "Option Explicit",
            "Public Sub Increment(ByVal By As Long)",
            "End Sub")),
        ("ByOnes", ModuleWorkspace.ClassModule("ByOnes", "Option Explicit",
            "Implements ICounter",
            "Private Sub ICounter_Increment(ByVal By As Long)",
            "End Sub")),
    ];

    // a Sub called as a statement, given a variable and a literal; a Function and a Property Get whose result is assigned whole to a variable of the kind it
    // returns, and to the function's result; a variable passed by reference, which the member assigns. Each is a call compiled code makes. Followed by
    // hand: the total goes 1, 5, 17, 53, ... 4406; V is 7, 57, 494, 4414 and N 1, 3, 7, 15, so Called is 8, 116, 1313, 13620, then 4406 Mod 7 = 3 is added.
    [TestMethod]
    public async Task ALateBoundMember_IsCalledByCompiledCode()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Called()",
            "End Sub",
            "Private Function Called() As Long",
            "    Dim O As Object",
            "    Dim I As Long, V As Long, N As Long",
            "    Set O = New Tally",
            "    For I = 1 To 4",
            "        O.Add I",
            "        O.Add 2",
            "        V = O.Twice(I)",
            "        O.Bump N",
            "        Called = Called * 7 + V + N",
            "    Next",
            "    V = O.Count",
            "    Called = Called * 10 + V",
            "End Function"), "Called", 0, classes: Classes, expected: "| 136203 |");
        AssertCalled(result, "Called", 17);
    }

    // one call made on objects of two classes in turn, each of which has the member: each object's own is called, the last class's found again when the
    // object is of the other class. Tripled's totals are 4, 25, 136 and Tally's 2, 10, 36, folded by 3 in turn: 4, 14, 67, 211, 769, 2343.
    [TestMethod]
    public async Task ALateBoundCall_OnObjectsOfTwoClasses_CallsEachOnesMember()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Alternated()",
            "End Sub",
            "Private Function Alternated() As Long",
            "    Dim O As Object, A As Object, B As Object",
            "    Dim I As Long, T As Long",
            "    Set A = New Tally: Set B = New Tripled",
            "    For I = 1 To 6",
            "        If I Mod 2 = 0 Then Set O = A Else Set O = B",
            "        O.Add I",
            "        T = O.Total()",
            "        Alternated = Alternated * 3 + T",
            "    Next",
            "End Function"), "Alternated", 0, classes: Classes, expected: "| 2343 |");
        AssertCalled(result, "Alternated", 12);
    }

    // a member that takes the call otherwise than it was compiled, which another class has by the same name, is called by the interpreter, with what the
    // argument is let-coerced to as the interpreter coerces it: the instruction is handed to it, a recovery, and compiled code goes on after it. Tally's
    // Half takes a Long, Widened's a Double: whichever the call was compiled for is called by compiled code, on two objects of the four, and the other by
    // the interpreter. With no On Error the activation is handed to the interpreter instead, as it is for a call on Nothing. Widened gives 1 / 4 and
    // 3 / 4, Tally 2 \ 2 and 4 \ 2 (each a new object, its total 0): 0.25, 3.5, 35.75, 359.5.
    [TestMethod]
    public async Task AMemberThatTakesTheCallOtherwise_IsCalledAsTheInterpreterCallsIt()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Halved()",
            "End Sub",
            "Private Function Halved() As Double",
            "    Dim O As Object",
            "    Dim I As Long, D As Double",
            "    On Error Resume Next",
            "    For I = 1 To 4",
            "        If I Mod 2 = 0 Then Set O = New Tally Else Set O = New Widened",
            "        D = O.Half(I)",
            "        Halved = Halved * 10 + D",
            "    Next",
            "End Function"), "Halved", 2, classes: Classes, expected: "| 359.5 |");
        AssertCalled(result, "Halved", 2);
    }

    // a call on Nothing is error 91, and one on an object whose class has no member of the name error 438: ByOnes has Increment only through ICounter,
    // its own member private (MS-VBAL §5.3.1.9). Of a call statement and of a call within an assignment alike; the variable assigned keeps its value.
    // Compiled code hands each of the four calls to the interpreter, which raises the error, and the interpreter prints each number (Debug.Print is
    // stepped): 8 recoveries.
    [TestMethod]
    public async Task ALateBoundCall_OfNothingOrOfNoMember_RaisesWhatTheInterpreterRaises()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Caller",
            "End Sub",
            "Private Sub Caller()",
            "    Dim O As Object",
            "    Dim N As Long, V As Long",
            "    N = 2: V = 5",
            "    On Error Resume Next",
            "    O.Add N",
            "    Debug.Print Err.Number",
            "    Err.Clear",
            "    V = O.Twice(N)",
            "    Debug.Print Err.Number; V",
            "    Err.Clear",
            "    Set O = New ByOnes",
            "    O.Increment N",
            "    Debug.Print Err.Number",
            "    Err.Clear",
            "    V = O.Twice(N)",
            "    Debug.Print Err.Number; V",
            "End Sub"), "Caller", 8, classes: Classes, expected: "| 91 ; 91  5 ; 438 ; 438  5 |");
        AssertCalled(result, "Caller", 0);
    }

    // the arguments of a late-bound call are evaluated before the receiver's error is raised, and an error one raises wins (observed in Excel): Integer
    // 2 * 20000 overflows (MS-VBAL §5.6.9.3), error 6 on Nothing; Counted runs once, then error 91, V keeps its 0. On a Tally, arguments that compute and
    // call are given to its members: the total 2 * 3 + 1 = 7, Twice(20) = 47, Counted run twice in all. Compiled code calls Counted twice, Add and Twice;
    // the interpreter prints each number (Debug.Print is stepped), and the 6 and the 91 are handed to it: 5 recoveries.
    [TestMethod]
    public async Task ALateBoundCallsArguments_AreEvaluatedBeforeItsReceiverRaisesAnError()
    {
        var result = await AssertAlikeAsync(Program(
            "Private Calls As Long",
            "Public Sub Main()",
            "    Ordered",
            "End Sub",
            "Private Sub Ordered()",
            "    Dim O As Object",
            "    Dim N As Integer, V As Long",
            "    N = 2",
            "    On Error Resume Next",
            "    O.Add N * 20000",
            "    Debug.Print Err.Number",
            "    Err.Clear",
            "    V = O.Twice(Counted(3))",
            "    Debug.Print Err.Number; Calls; V",
            "    Err.Clear",
            "    Set O = New Tally",
            "    O.Add N * 3 + Counted(1)",
            "    V = O.Twice(N * 10)",
            "    Debug.Print Calls; V; Err.Number",
            "End Sub",
            "Private Function Counted(ByVal N As Long) As Long",
            "    Calls = Calls + 1",
            "    Counted = N",
            "End Function"), "Ordered", 5, classes: Classes, expected: "| 6 ; 91  1  0 ; 2  47  0 |");
        AssertCalled(result, "Ordered", 4);
    }

    // what compiled code leaves the interpreter to call: a named argument (MS-VBAL §5.3.1.11: N:=3 gives Twice 3, so 6), a Property Get called as a
    // statement (error 450, observed in Excel), a member that returns another kind than the variable assigned (5 * 2 = 10), and a late-bound call within
    // an expression: its declared type is Variant (MS-VBAL §5.6.12), and a Variant operand's Integer sum that overflows is a Long (MS-VBAL §5.6.9.3),
    // 60000. The call statement is a support call; the other three calls and the three Debug.Print are run by the interpreter alone, and the error the
    // Property Get raises is handed to it: 7 recoveries.
    [TestMethod]
    public async Task LateBoundCallsCompiledCodeLeaves_RunAsTheInterpreterRunsThem()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Leftover",
            "End Sub",
            "Private Sub Leftover()",
            "    Dim O As Object",
            "    Dim V As Long, D As Double",
            "    Set O = New Tally",
            "    On Error Resume Next",
            "    V = O.Twice(N:=3)",
            "    Debug.Print V; Err.Number",
            "    Err.Clear",
            "    O.Count",
            "    Debug.Print Err.Number",
            "    Err.Clear",
            "    D = O.Twice(5)",
            "    V = O.Big + O.Big",
            "    Debug.Print D; V; Err.Number",
            "End Sub"), "Leftover", 7, classes: Classes, expected: "| 6  0 ; 450 ; 10  60000  0 |");
        AssertCalled(result, "Leftover", 0);
    }

    // the calls of members the procedure compiled made itself; under the random walk-back any activation may be handed to the interpreter, which then
    // makes them.
    private static void AssertCalled(RDCore.Runtime.Compiled.CompilationResult result, string compiled, long calls)
    {
        if (!RDCore.Runtime.Compiled.CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(calls, result.Body!.DirectCalls + result.Body.IndirectCalls, $"{compiled}'s calls of members");
        }
    }
}
