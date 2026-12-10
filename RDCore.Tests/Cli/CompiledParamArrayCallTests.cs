using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledArrayFieldTests;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call compiled code makes of a procedure that has a <c>ParamArray</c> parameter: the array it collects is made as the interpreter makes it (MS-VBAL
/// §5.3.1.5), 0-based, a variable named bare given by reference and any other argument a copy. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledParamArrayCallTests
{
    // each element is the Variant it is given: a variable named bare as the type it is declared, a literal as the type it is written, a computed value as
    // the type its operation gives (MS-VBAL §5.6.9: Long + Integer is a Long, Integer * Integer an Integer, / a Double, a comparison a Boolean). What the
    // callee assigns an element given a variable is what the variable holds when compiled code reads it after the call; an element given a literal is a
    // copy. A ParamArray given nothing is 0-based and empty: LBound is 0 and UBound -1. The computed values read variables no element refers to, which
    // compiled code reads before the call as any argument's.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AParamArrayCall_FromCompiledCode_CollectsItsArgumentsAsTheInterpreterDoes()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Collected(); Written(); Bounds()",
            "End Sub",
            "Private Function Collected() As String",
            "    Dim L As Long, N As Integer, D As Double, V As Variant, B As Boolean, P As Long, Q As Integer, R As Double",
            "    L = 1: N = 2: D = 0.5: V = 3: B = True: P = 1: Q = 2: R = 0.5",
            "    Collected = Kinds(L, N, D, V, B, 7, 2.5, \"x\", 300000, P + 1, Q * 2, R / 2, P > 0)",
            "End Function",
            "Private Function Written() As Double",
            "    Dim L As Long, N As Integer, D As Double, V As Variant, K As Long",
            "    L = 1: N = 2: D = 0.5: V = 3: K = 7",
            "    Doubled L, N, D, V, 7",
            "    Written = L * 10000 + N * 1000 + D * 100 + V * 10 + K",
            "End Function",
            "Private Function Bounds() As Long",
            "    Dim L As Long",
            "    Bounds = Lower() * 100 + (Upper() + 5) * 10 + Upper(L, 1)",
            "End Function",
            "Private Function Kinds(ParamArray Args() As Variant) As String",
            "    Dim K As Long",
            "    For K = LBound(Args) To UBound(Args)",
            "        Kinds = Kinds & VarType(Args(K)) & \":\" & Args(K) & \" \"",
            "    Next",
            "End Function",
            "Private Sub Doubled(ParamArray Args() As Variant)",
            "    Dim K As Long, R As Variant",
            "    For K = LBound(Args) To UBound(Args)",
            "        R = Args(K)",
            "        Args(K) = R * 2",
            "    Next",
            "End Sub",
            "Private Function Lower(ParamArray Args() As Variant) As Long",
            "    Lower = LBound(Args)",
            "End Function",
            "Private Function Upper(ParamArray Args() As Variant) As Long",
            "    Upper = UBound(Args)",
            "End Function"), [],
            "| 3:1 2:2 5:0.5 2:3 11:True 2:7 5:2.5 8:x 3:300000 3:2 2:4 5:0.25 11:True  24167  41 |", ("Collected", 0), ("Written", 0), ("Bounds", 0));

    // the same variable given twice is one variable: each element refers to it, and the second write sees the first. In a loop, compiled code makes the
    // call each time round and reads what it left in the variable.
    [TestMethod]
    public async Task AVariableGivenTwice_IsOneVariable_ForBothElements()
        => AssertMade(await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Twice()",
            "End Sub",
            "Private Function Twice() As Long",
            "    Dim L As Long, I As Long",
            "    L = 3",
            "    For I = 1 To 2",
            "        Doubled L, L",
            "        Twice = Twice + L",
            "    Next",
            "End Function",
            "Private Sub Doubled(ParamArray Args() As Variant)",
            "    Dim K As Long",
            "    For K = LBound(Args) To UBound(Args)",
            "        Args(K) = Args(K) * 2",
            "    Next",
            "End Sub"), "Twice", 0, expected: "| 60 |"), calls: 2, raised: 0);

    // a ParamArray function called within an expression, in a loop, and one with a parameter before its ParamArray, which takes the first argument.
    [TestMethod]
    public async Task AParamArrayFunction_WithinAnExpression_ReturnsWhatTheInterpreterReturns()
        => await AssertCompiledAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Summed()",
            "End Sub",
            "Private Function Summed() As Long",
            "    Dim I As Long, J As Long",
            "    For I = 1 To 3",
            "        J = I * 10",
            "        Summed = Summed + Total(I, 2) + Tally(J, 10, 20)",
            "    Next",
            "End Function",
            "Private Function Total(ParamArray Values() As Variant) As Long",
            "    Dim K As Long",
            "    For K = LBound(Values) To UBound(Values)",
            "        Total = Total + Values(K)",
            "    Next",
            "End Function",
            "Private Function Tally(ByVal First As Long, ParamArray Rest() As Variant) As Long",
            "    Tally = First * 100 + UBound(Rest) + 1",
            "End Function"), [], "| 6018 |", ("Summed", 0));

    // an element whose value raises an error raises it before the call is made, which an On Error of the caller takes (MS-VBAL §5.4.4): compiled code
    // evaluates the element and raises the error, and makes no call. The caller hands the interpreter the error, and the statement Resume Next goes past,
    // as it does an error of any statement: 1 recovery.
    [TestMethod]
    public async Task AnElementThatRaisesAnError_RaisesItBeforeTheCall()
        => AssertMade(await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Private Calls As Long",
            "Public Sub Main()",
            "    Caller",
            "End Sub",
            "Private Sub Caller()",
            "    Dim N As Integer",
            "    N = 2",
            "    On Error Resume Next",
            "    Noted 1, N * 20000",
            "    Debug.Print Err.Number; Calls",
            "End Sub",
            "Private Sub Noted(ParamArray Args() As Variant)",
            "    Calls = Calls + 1",
            "End Sub"), "Caller", 1, expected: "| 6  0 |"), calls: 0, raised: 1);

    // an error the callee raises is the caller's to handle; what the callee assigned an element before it is in the caller's variable, and what it would
    // have assigned after it is not. Compiled code makes the call, and hands the interpreter the error it raises: 1 recovery.
    [TestMethod]
    public async Task AnErrorRaisedInTheCallee_LeavesTheElementsItAssignedBeforeIt()
        => AssertMade(await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Caller",
            "End Sub",
            "Private Sub Caller()",
            "    Dim L As Long, N As Integer",
            "    L = 1: N = 2",
            "    On Error Resume Next",
            "    Failing L, N",
            "    Debug.Print Err.Number; L; N",
            "End Sub",
            "Private Sub Failing(ParamArray Args() As Variant)",
            "    Args(0) = Args(0) * 10",
            "    Err.Raise 5",
            "    Args(1) = 7",
            "End Sub"), "Caller", 1, expected: "| 5  10  2 |"), calls: 1, raised: 0);

    // what compiled code leaves the interpreter to collect - an element that makes a call, a String variable, an omitted element, which is Missing, an
    // element of an array, a member of a user-defined type, an object - is collected by it, in the same order, by reference where the interpreter refers
    // to what it names.
    [TestMethod]
    public async Task ElementsTheInterpreterCollects_RunAsTheInterpreterRunsThem()
    {
        var compiled = await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Private Type Pair",
            "    Count As Long",
            "End Type",
            "Public Sub Main()",
            "    Caller",
            "End Sub",
            "Private Sub Caller()",
            "    Dim S As String, A(1) As Long, P As Pair, C As Collection",
            "    S = \"ab\": A(1) = 5: P.Count = 4: Set C = New Collection",
            "    Debug.Print Kinds(Kinds(1), S, , A(1), P.Count, C); Missed(1, , 3)",
            "    Doubled S, A(1), P.Count",
            "    Debug.Print S; A(1); P.Count",
            "End Sub",
            "Private Function Kinds(ParamArray Args() As Variant) As String",
            "    Dim K As Long",
            "    For K = LBound(Args) To UBound(Args)",
            "        Kinds = Kinds & VarType(Args(K)) & \" \"",
            "    Next",
            "End Function",
            "Private Function Missed(ParamArray Args() As Variant) As String",
            "    Missed = IsMissing(Args(1)) & UBound(Args)",
            "End Function",
            "Private Sub Doubled(ParamArray Args() As Variant)",
            "    Dim K As Long",
            "    For K = LBound(Args) To UBound(Args)",
            "        Args(K) = Args(K) & Args(K)",
            "    Next",
            "End Sub"), expected: "| 8 8 10 3 3 9 True2 ; abab 55  44 |");

        // the statements are the interpreter's in a procedure that is compiled: the test is of what compiled code leaves it.
        Assert.IsNotNull(compiled["Caller"].Body, "Caller is compiled");
    }

    // the calls the procedure compiled made through the invoker, a ParamArray's among them, and the errors it raised itself; under the random walk-back
    // any activation may be handed to the interpreter, which then makes them.
    private static void AssertMade(CompilationResult result, long calls, long raised)
    {
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual((calls, raised), (result.Body!.IndirectCalls, result.Body.RaisedErrors), "calls made through the invoker, and errors raised");
        }
    }
}
