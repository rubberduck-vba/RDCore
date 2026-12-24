using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A late-bound call of a member of an object variable declared <c>As Object</c> (MS-VBAL §5.6.12), compiled: compiled code finds the member of its name the
/// object's class has, as the interpreter finds it, and calls it when it takes the call as the call was compiled; an object of any other class, and
/// <c>Nothing</c>, are the interpreter's. A program runs the same either way.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class CompiledLateBoundCallTests
{
    // each row folds what each call gives into the number it prints, in order: a call made on the wrong object, of the wrong member, or with the wrong
    // argument is another number. Tally and Tripled have members of the same names and shapes, which do different things; Widened has a Half that takes
    // another type; ByOnes has its members only through the interface it implements; Labelled has a Total that returns a String.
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
            "End Function",
            "Public Function Pair(ByVal A As Long, ByVal B As Long) As Long",
            "    Pair = A * 10 + B + mTotal",
            "End Function",
            "Public Function Swap(ByVal A As Long, ByRef B As Long) As Long",
            "    Swap = A * 100 + B",
            "    B = B + 1",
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
        ("Labelled", ModuleWorkspace.ClassModule("Labelled", "Option Explicit",
            "Public Function Total() As String",
            "    Total = \"t\"",
            "End Function")),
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
    // Compiled code hands each of the four calls to the interpreter, which raises the error: 4 recoveries.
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
            "End Sub"), "Caller", 4, classes: Classes, expected: "| 91 ; 91  5 ; 438 ; 438  5 |");
        AssertCalled(result, "Caller", 0);
    }

    // the arguments of a late-bound call are evaluated before the receiver's error is raised, and an error one raises wins (observed in Excel): Integer
    // 2 * 20000 overflows (MS-VBAL §5.6.9.3), error 6 on Nothing; Counted runs once, then error 91, V keeps its 0. On a Tally, arguments that compute and
    // call are given to its members: the total 2 * 3 + 1 = 7, Twice(20) = 47, Counted run twice in all. Compiled code calls Counted twice, Add and Twice;
    // the 6 and the 91 are handed to the interpreter: 2 recoveries.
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
            "End Function"), "Ordered", 2, classes: Classes, expected: "| 6 ; 91  1  0 ; 2  47  0 |");
        AssertCalled(result, "Ordered", 4);
    }

    // a late-bound call evaluates its arguments left to right as written, and the first that raises stops the rest (observed in Excel): 7 \ Z is error 11
    // (MS-VBAL §5.6.9.3.6), and Counted after it never runs, in an assignment and a call statement alike; Counted before it, or inside it, runs. V keeps its
    // 0 at each error; with no error, Pair(3, 4) is 34. Compiled code calls Counted four times and Pair once; the four errors are handed to the
    // interpreter: 4 recoveries.
    [TestMethod]
    public async Task ALateBoundCallsArguments_AreEvaluatedLeftToRight_TheFirstErrorStoppingTheRest()
    {
        var result = await AssertAlikeAsync(Program(
            "Private Calls As Long",
            "Public Sub Main()",
            "    Written",
            "End Sub",
            "Private Sub Written()",
            "    Dim O As Object",
            "    Dim V As Long, Z As Long",
            "    Set O = New Tally",
            "    On Error Resume Next",
            "    V = O.Pair(7 \\ Z, Counted(2))",
            "    Debug.Print Err.Number; Calls; V",
            "    Err.Clear",
            "    V = O.Pair(Counted(1), 7 \\ Z)",
            "    Debug.Print Err.Number; Calls; V",
            "    Err.Clear",
            "    V = O.Pair(Counted(1) \\ Z, Counted(2))",
            "    Debug.Print Err.Number; Calls; V",
            "    Err.Clear",
            "    O.Pair 7 \\ Z, Counted(2)",
            "    Debug.Print Err.Number; Calls",
            "    Err.Clear",
            "    V = O.Pair(Counted(3), Counted(4))",
            "    Debug.Print Err.Number; Calls; V",
            "End Sub",
            "Private Function Counted(ByVal N As Long) As Long",
            "    Calls = Calls + 1",
            "    Counted = N",
            "End Function"), "Written", 4, classes: Classes, expected: "| 11  0  0 ; 11  1  0 ; 11  2  0 ; 11  2 ; 0  4  34 |");
        AssertCalled(result, "Written", 5);
    }

    // a variable given after an argument that calls is read when the member runs, after the call: given by reference, it is the variable itself (MS-VBAL
    // §5.3.1.11), and given by value, it is read after the calls, as a call bound early reads it (ArgumentOrder). Bumped makes N 12 and returns 1, so Swap
    // is 1 * 100 + 12 = 112, and it makes N 13; Bumped makes it 23, so Pair is 1 * 10 + 23 = 33. Read before the call, they would be 102 and 23.
    [TestMethod]
    public async Task AVariableGivenAfterACall_IsWhatTheCallLeftIt()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Referred()",
            "End Sub",
            "Private Function Referred() As Long",
            "    Dim O As Object",
            "    Dim N As Long, V As Long",
            "    Set O = New Tally",
            "    N = 2",
            "    V = O.Swap(Bumped(N), N)",
            "    Referred = V * 100 + N",
            "    V = O.Pair(Bumped(N), N)",
            "    Referred = Referred * 100 + V",
            "End Function",
            "Private Function Bumped(ByRef X As Long) As Long",
            "    X = X + 10",
            "    Bumped = 1",
            "End Function"), "Referred", 0, classes: Classes, expected: "| 1121333 |");
        AssertCalled(result, "Referred", 4);
    }

    // an operation given before an argument that calls is computed before the call: the arguments of a call bound late are evaluated as they are written
    // (RD-VBAL §5.3.1.11). N + 0 is 2 and Bumped returns 1, so Pair is 21; Bumped makes N 12. Computed after the call, Pair would be 121.
    [TestMethod]
    public async Task AnOperationGivenBeforeACall_IsComputedBeforeTheCall()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Operated()",
            "End Sub",
            "Private Function Operated() As Long",
            "    Dim O As Object",
            "    Dim N As Long, V As Long",
            "    Set O = New Tally",
            "    N = 2",
            "    V = O.Pair(N + 0, Bumped(N))",
            "    Operated = V * 100 + N",
            "End Function",
            "Private Function Bumped(ByRef X As Long) As Long",
            "    X = X + 10",
            "    Bumped = 1",
            "End Function"), "Operated", 0, classes: Classes, expected: "| 2112 |");
        AssertCalled(result, "Operated", 2);
    }

    // a value of another type is let-coerced to the parameter's, as the member coerces it: a Double to a Long rounds half to even (MS-VBAL §5.5.1.2.1),
    // so Twice(2.5) is Twice(2), 4, and Twice(3.5) is Twice(4), 8; 1E+10 does not fit a Long, error 6. Compiled code makes the two calls; the coercion that
    // fails is handed to the interpreter, which raises it: 1 recovery. 4, 48, 486.
    [TestMethod]
    public async Task AValueOfAnotherType_IsCoercedToTheParametersType()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Narrowed()",
            "End Sub",
            "Private Function Narrowed() As Long",
            "    Dim O As Object",
            "    Dim D As Double, V As Long",
            "    Set O = New Tally",
            "    D = 2.5",
            "    V = O.Twice(D)",
            "    Narrowed = V",
            "    D = 3.5",
            "    V = O.Twice(D)",
            "    Narrowed = Narrowed * 10 + V",
            "    On Error Resume Next",
            "    D = 1E+10",
            "    V = O.Twice(D)",
            "    Narrowed = Narrowed * 10 + Err.Number",
            "End Function"), "Narrowed", 1, classes: Classes, expected: "| 486 |");
        AssertCalled(result, "Narrowed", 2);
    }

    // a late-bound call returns a Variant (MS-VBAL §5.6.12): assigned whole to a Variant, it holds what the member found returns, of its own type, a
    // Labelled's String "t" and a new Tally's Long 0. Compiled code makes each call: one an activation, no recovery.
    [TestMethod]
    public async Task ALateBoundResult_AssignedToAVariant_IsWhatTheMemberFoundReturns()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print TypeName(Assigned(1)); \" \"; Assigned(1); \" \"; TypeName(Assigned(2)); \" \"; CStr(Assigned(2))",
            "End Sub",
            "Private Function Assigned(ByVal I As Long) As Variant",
            "    Dim O As Object, V As Variant",
            "    If I Mod 2 = 0 Then Set O = New Tally Else Set O = New Labelled",
            "    V = O.Total()",
            "    Assigned = V",
            "End Function"), "Assigned", 0, classes: Classes, expected: "| String t Long 0 |");
        AssertCalled(result, "Assigned", 4);
    }

    // the same, assigned to a String: a Labelled's "t" as it is, a Tally's 0 let-coerced to "0" (MS-VBAL §5.5.1.2.4).
    [TestMethod]
    public async Task ALateBoundResult_AssignedToAString_IsWhatTheMemberFoundReturnsAsText()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Texted(1); \" \"; Texted(2)",
            "End Sub",
            "Private Function Texted(ByVal I As Long) As String",
            "    Dim O As Object, S As String",
            "    If I Mod 2 = 0 Then Set O = New Tally Else Set O = New Labelled",
            "    S = O.Total()",
            "    Texted = S",
            "End Function"), "Texted", 0, classes: Classes, expected: "| t 0 |");
        AssertCalled(result, "Texted", 2);
    }

    // what compiled code leaves the interpreter to call: a named argument (MS-VBAL §5.3.1.11: N:=3 gives Twice 3, so 6), a Property Get called as a
    // statement (error 450, observed in Excel), a member that returns another kind than the variable assigned (5 * 2 = 10), and a late-bound call within
    // an expression: its declared type is Variant (MS-VBAL §5.6.12), and a Variant operand's Integer sum that overflows is a Long (MS-VBAL §5.6.9.3),
    // 60000. The call statement is a support call; the other three calls are run by the interpreter alone, and the error the Property Get raises is
    // handed to it: 4 recoveries.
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
            "End Sub"), "Leftover", 4, classes: Classes, expected: "| 6  0 ; 450 ; 10  60000  0 |");
        AssertCalled(result, "Leftover", 0);
    }

    // the rows of MemberCallArgumentOrderTests observed in Excel for the order a late-bound call evaluates its arguments in (each beside its early-bound
    // pair), run with Body compiled: what MS-VBA prints, and what compiled code leaves the interpreter. A late-bound function assigned whole to a String
    // or a Variant (Sum2F and RefSum return a String) is made by compiled code; an error an argument raises in a statement compiled code makes is handed
    // to the interpreter, a recovery (N42, N43, N45, N46). A Property Let, late-bound or not, is a statement the interpreter runs alone, a recovery. The
    // same orders as call statements: Take2 1 / 0, CLng("x") raises 11 and Take2 CLng("x"), 1 / 0 raises 13, as N42 and N45 do; Vl before 1 / 0 runs,
    // Vl after Z \ Z does not, as in N37 and N38. A bare variable passed by reference before a call that changes it is the variable itself (N56 to N59):
    // compiled code calls Bump and RefSum or AddTo, 11 + 11. N60 reads X beside Bump, which is given X by reference:
    // compiled code reads a variable given alone as an argument after the calls beside it (RD-VBAL §5.3.1.11), so it makes both calls, and what Bump returns is
    // given to the ByRef parameter as a temporary. A member of a Variant (N61) is the interpreter's, a recovery. Rows N44, N50 and N55, whose object is
    // Nothing, leave Body nothing to compile: they are the interpreter's whole.
    [TestMethod]
    [DataRow("N42", "Dim O As Object ;; Set O = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = O.Sum2F(1 / 0, CLng(\"x\"))"
        + " ;; P Err.Number ;; P Trail", "11||", 1, 0)]
    [DataRow("N43", "Dim B As Box ;; Set B = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = B.Sum2F(1 / 0, CLng(\"x\"))"
        + " ;; P Err.Number ;; P Trail", "13||", 1, 0)]
    [DataRow("N45", "Dim O As Object ;; Set O = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = O.Sum2F(CLng(\"x\"), 1 / 0)"
        + " ;; P Err.Number ;; P Trail", "13||", 1, 0)]
    [DataRow("N46", "Dim B As Box ;; Set B = New Box ;; Dim R As Variant ;; On Error Resume Next ;; R = B.Sum2F(CLng(\"x\"), 1 / 0)"
        + " ;; P Err.Number ;; P Trail", "11||", 1, 0)]
    [DataRow("N47", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Item(1 / 0) = Vl(\"b\", 2) ;; P Err.Number ;; P Trail",
        "11||", 1, 0)]
    [DataRow("N48", "Dim B As Box ;; Set B = New Box ;; On Error Resume Next ;; B.Item(1 / 0) = Vl(\"b\", 2) ;; P Err.Number ;; P Trail",
        "11|b |", 1, 0)]
    [DataRow("N49", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Item(Vl(\"a\", 1)) = 1 / 0 ;; P Err.Number ;; P Trail",
        "11|a |", 1, 0)]
    [DataRow("N51", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Item(1 / 0) = CLng(\"x\") ;; P Err.Number ;; P Trail",
        "11||", 1, 0)]
    [DataRow("N52", "Dim B As Box ;; Set B = New Box ;; On Error Resume Next ;; B.Item(1 / 0) = CLng(\"x\") ;; P Err.Number ;; P Trail",
        "13||", 1, 0)]
    [DataRow("N53", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Item(CLng(\"x\")) = 1 / 0 ;; P Err.Number ;; P Trail",
        "13||", 1, 0)]
    [DataRow("N54", "Dim B As Box ;; Set B = New Box ;; On Error Resume Next ;; B.Item(CLng(\"x\")) = 1 / 0 ;; P Err.Number ;; P Trail",
        "11||", 1, 0)]
    [DataRow("N56", "Dim O As Object ;; Set O = New Box ;; Dim X As Long ;; X = 1 ;; Dim R As Variant ;; R = O.RefSum(X, Bump(X)) ;; P R ;; P X",
        "11,11|11|", 0, 2)]
    [DataRow("N57", "Dim B As Box ;; Set B = New Box ;; Dim X As Long ;; X = 1 ;; Dim R As Variant ;; R = B.RefSum(X, Bump(X)) ;; P R ;; P X",
        "11,11|11|", 0, 2)]
    [DataRow("N58", "Dim O As Object ;; Set O = New Box ;; Dim X As Long ;; X = 1 ;; O.AddTo X, Bump(X) ;; P X", "22|", 0, 2)]
    [DataRow("N59", "Dim B As Box ;; Set B = New Box ;; Dim X As Long ;; X = 1 ;; B.AddTo X, Bump(X) ;; P X", "22|", 0, 2)]
    [DataRow("N60", "Dim O As Object ;; Set O = New Box ;; Dim X As Long ;; X = 1 ;; Dim R As Variant ;; R = O.RefSum(Bump(X), X) ;; P R ;; P X",
        "11,11|11|", 0, 2)]
    [DataRow("N61", "Dim V As Variant ;; Set V = New Box ;; Dim X As Long ;; X = 1 ;; Dim R As Variant ;; R = V.RefSum(X, Bump(X)) ;; P R ;; P X",
        "11,11|11|", 1, 0)]
    [DataRow("N42 as a call statement", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Take2 1 / 0, CLng(\"x\") ;; P Err.Number"
        + " ;; P Trail", "11||", 1, 0)]
    [DataRow("N45 as a call statement", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Take2 CLng(\"x\"), 1 / 0 ;; P Err.Number"
        + " ;; P Trail", "13||", 1, 0)]
    [DataRow("N37 as a call statement", "Dim O As Object ;; Set O = New Box ;; On Error Resume Next ;; O.Take2 Vl(\"a\", 1), 1 / 0 ;; P Err.Number"
        + " ;; P Trail", "11|a |", 1, 1)]
    [DataRow("N38 of a variable", "Dim O As Object ;; Set O = New Box ;; Dim Z As Long ;; On Error Resume Next ;; O.Take2 Z \\ Z, Vl(\"b\", 2)"
        + " ;; P Err.Number ;; P Trail", "11||", 1, 0)]
    public async Task AnOrderRowObservedInExcel_RunsAlikeWithItsProcedureCompiled(string row, string body, string expected, long recoveries,
        long calls)
    {
        var result = await AssertAlikeAsync(Program([.. MemberCallArgumentOrderTests.Procedures, "Private Sub Body()", .. body.Split(" ;; "), "End Sub",
            "Public Sub Main()", "    Body", "    Debug.Print acc", "End Sub"]), "Body", recoveries, classes: [MemberCallArgumentOrderTests.Box],
            expected: $"| {expected} |");
        AssertCalled(result, row, calls);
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
