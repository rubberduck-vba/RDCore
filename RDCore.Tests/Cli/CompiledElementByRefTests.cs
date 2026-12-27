using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// An element of an array given to a parameter passed by reference is the parameter's second name (MS-VBAL §5.3.1.11). Compiled code gives a callee that
/// cannot tell the element from a copy of it (it calls nothing, reads no array, object or Variant, takes no address) a cell holding the element, and
/// writes what the cell holds back to the element it found; every other callee, and every other element, is the interpreter's. A program runs the same
/// whichever engine runs it.
/// </summary>
[TestClass]
public sealed class CompiledElementByRefTests
{
    // the program run to its end with engine: what it did, and what the bodies compiled for it say of the calls Go made.
    private static async Task<(string Observed, long Direct, long Support, long Recoveries)> RunAsync(string program, VBExecutionEngine engine,
        IReadOnlyList<(string Name, string Source)> classes)
    {
        (string, long, long, long) made = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(classes, program, (provider, run, _) =>
        {
            var go = engine is VBExecutionEngine.Compiled ? provider.Image.Compiler.Results.Single(result => result.Procedure.Name == "Go").Result.Body : null;
            made = (Observed(run), go?.DirectCalls ?? 0, go?.SupportCallsMade ?? 0, go?.Recoveries ?? 0);
            return Task.CompletedTask;
        }, engine: engine);
        return made;
    }

    // the program run both ways: the compiled run is the interpreted one.
    private static async Task<(string Observed, long Direct, long Support, long Recoveries)> AssertAlikeAsync(string program,
        IReadOnlyList<(string Name, string Source)>? classes = null)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, classes ?? []);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, classes ?? []);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        return compiled;
    }

    // every call of Go compiled code makes is made directly, with no support call of the interpreter's: under the random walk-back it makes some of them.
    private static void AssertGivenACell(long calls, (string Observed, long Direct, long Support, long Recoveries) run)
    {
        AssertCalls(calls, (run.Direct, 0));
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(0L, run.Support, "the call is compiled code's");
        }
    }

    // a call the interpreter makes of the statement: no call is made directly.
    private static void AssertInterpreted((string Observed, long Direct, long Support, long Recoveries) run)
        => Assert.AreEqual(0L, run.Direct, "the interpreter makes the call");

    private static string Counting(string declarations, string callee, string loop = "    For I = 1 To 3\r\n        Bump A(I)\r\n    Next")
        => Program(
            declarations,
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Dim I As Long",
            loop,
            "    Debug.Print A(1); A(2); A(3)",
            "End Sub",
            callee);

    private const string BumpLong = "Private Sub Bump(ByRef X As Long)\r\n    X = X + 1\r\nEnd Sub";

    // each scalar type compiled code does arithmetic on: the elements the callee assigned through its parameter are what the array holds afterwards.
    [TestMethod]
    [DataRow("Byte", "A(I) = I * 10", "X = X + 1", "| 11  21  31 |", DisplayName = "Byte")]
    [DataRow("Integer", "A(I) = -I", "X = X * 2 - 1", "| -3 -5 -7 |", DisplayName = "Integer")]
    [DataRow("Long", "A(I) = I * 100000", "X = X * 2 + 1", "| 200001  400001  600001 |", DisplayName = "Long")]
    [DataRow("LongLong", "A(I) = I", "X = X + 4000000000#", "| 4000000001  4000000002  4000000003 |", DisplayName = "LongLong")]
    [DataRow("Single", "A(I) = I", "X = X + 0.5", "| 1.5  2.5  3.5 |", DisplayName = "Single")]
    [DataRow("Double", "A(I) = I / 4", "X = X + 0.5", "| 0.75  1  1.25 |", DisplayName = "Double")]
    [DataRow("Boolean", "A(I) = (I = 2)", "X = Not X", "| TrueFalseTrue |", DisplayName = "Boolean")]
    public async Task AnElementOfEachScalarType_IsWhatTheCalleeAssignedItsParameter(string type, string setUp, string assignment, string expected)
    {
        var run = await AssertAlikeAsync(Counting(
            $"Private A(1 To 3) As {type}",
            $"Private Sub Bump(ByRef X As {type})\r\n    {assignment}\r\nEnd Sub",
            $"    For I = 1 To 3\r\n        {setUp}\r\n        Bump A(I)\r\n    Next"));

        StringAssert.Contains(run.Observed, expected);
        AssertGivenACell(3, run);
    }

    // the same element given to two parameters, which are one place: the callee reads through the second what it wrote through the first.
    [TestMethod]
    public async Task TheSameElementGivenTwice_IsOnePlace()
    {
        var run = await AssertAlikeAsync(Program(
            "Private A(1 To 3) As Long",
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    A(1) = 5",
            "    Both A(1), A(1)",
            "    Debug.Print A(1); A(2); A(3)",
            "End Sub",
            "Private Sub Both(ByRef X As Long, ByRef Y As Long)",
            "    X = X + 1",
            "    Y = Y * 10",
            "End Sub"));

        StringAssert.Contains(run.Observed, "| 60  0  0 |");
        AssertInterpreted(run);
    }

    // a callee that sorts out two elements of one array, and the order they are given in.
    [TestMethod]
    public async Task TwoElementsOfOneArray_AreSwapped()
    {
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Dim A(1 To 4) As Long, I As Long, J As Long",
            "    A(1) = 10: A(2) = 20: A(3) = 30: A(4) = 40",
            "    I = 1: J = 4",
            "    Swap A(I), A(J)",
            "    Swap A(I + 1), A(J - 1)",
            "    Debug.Print A(1); A(2); A(3); A(4)",
            "End Sub",
            "Private Sub Swap(ByRef X As Long, ByRef Y As Long)",
            "    Dim T As Long",
            "    T = X: X = Y: Y = T",
            "End Sub"));

        StringAssert.Contains(run.Observed, "| 40  30  20  10 |");
        AssertGivenACell(2, run);
    }

    // the callee changes the variable that is the subscript: the element is the one found before the call, which is written, not the one at the new subscript.
    [TestMethod]
    public async Task TheElementFoundBeforeTheCall_IsTheOneWritten_WhenTheCalleeChangesTheSubscript()
    {
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Dim A(1 To 3) As Long, I As Long",
            "    I = 1",
            "    Both A(I), I",
            "    Debug.Print A(1); A(2); A(3); I",
            "End Sub",
            "Private Sub Both(ByRef X As Long, ByRef N As Long)",
            "    N = 2",
            "    X = 7",
            "End Sub"));

        StringAssert.Contains(run.Observed, "| 7  0  0  2 |");
        AssertGivenACell(1, run);
    }

    // a callee that writes its parameter and then fails: the caller's handler finds the element as the callee left it, with the callee's error.
    [TestMethod]
    public async Task AnElementTheCalleeAssignedBeforeItFailed_IsWhatTheHandlerFinds()
    {
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Dim A(1 To 2) As Long, Z As Long",
            "    On Error Resume Next",
            "    Boom A(2), Z",
            "    Debug.Print Err.Number; A(1); A(2)",
            "End Sub",
            "Private Sub Boom(ByRef X As Long, ByRef Z As Long)",
            "    X = 7",
            "    X = X \\ Z",
            "End Sub"));

        StringAssert.Contains(run.Observed, "| 11  0  7 |");
        AssertCalls(1, (run.Direct, 0));
    }

    // a callee that has a frame, for a declaration it never uses, is called through the invoker: the element is written back before what it returned is
    // assigned, which ends the object the variable held, so what that object's Class_Terminate reads is what the callee wrote, and what it writes is kept.
    [TestMethod]
    [DataRow("Seen = Seen & \" t\" & Numbers(2): Numbers(2) = 7", "| t5 | 3 7 |", DisplayName = "Class_Terminate reads the element and writes it, recorded in Excel")]
    [DataRow("ReDim Preserve Numbers(1 To 9): Seen = Seen & \" e\" & Err.Number", "| e0 | 9 5 |", DisplayName = "Class_Terminate ReDims the array, recorded in Excel")]
    public async Task AnElement_IsWrittenBack_BeforeTheResultOfACallThroughTheInvokerIsAssigned(string ending, string expected)
    {
        var classes = new (string Name, string Source)[]
        {
            ("Ending", ModuleWorkspace.ClassModule("Ending", "Option Explicit", "Private Sub Class_Terminate()", "    On Error Resume Next", $"    {ending}", "End Sub")),
        };
        var result = await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Public Numbers() As Long",
            "Public Seen As String",
            "Public Sub Main()",
            "    ReDim Numbers(1 To 3)",
            "    Numbers(2) = 4",
            "    Go",
            "    Debug.Print Seen & \" | \" & UBound(Numbers) & \" \" & Numbers(2)",
            "End Sub",
            "Private Sub Go()",
            "    Dim V As Variant",
            "    Set V = New Ending",
            "    V = F(Numbers(2))",
            "End Sub",
            "Private Function F(ByRef X As Long) As Long",
            "    Dim T As Variant",
            "    X = 5",
            "    F = 1",
            "End Function"), "Go", recoveries: 0, classes: classes, expected: expected);

        AssertCalls(1, (result.Body!.DirectCalls, result.Body.IndirectCalls), indirect: 1);
    }

    // the same call, of a callee that fails after it wrote its parameter.
    [TestMethod]
    public async Task AnElement_IsWrittenBack_WhenACallThroughTheInvokerFails()
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Program(
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Dim A(1 To 2) As Long",
            "    On Error Resume Next",
            "    F A(2)",
            "    Debug.Print Err.Number; A(1); A(2)",
            "End Sub",
            "Private Function F(ByRef X As Long) As Long",
            "    Dim T As Variant, Z As Long",
            "    X = 5",
            "    X = X \\ Z",
            "End Function");
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, []);
        long indirect = 0, direct = 0;
        using (CompiledExecution.Running(VBExecutionEngine.Compiled))
        {
            await ModuleWorkspace.InspectAsync([], program, (provider, run, _) =>
            {
                Assert.AreEqual(interpreted.Observed, Observed(run));
                var body = BodyOf(provider, "Go");
                (direct, indirect) = (body.DirectCalls, body.IndirectCalls);
                return Task.CompletedTask;
            }, engine: VBExecutionEngine.Compiled);
        }

        StringAssert.Contains(interpreted.Observed, "| 11  0  5 |");
        AssertCalls(1, (direct, indirect), indirect: 1);
    }

    // a callee that does anything but arithmetic on its own variables is given the element where it is: it reads the array, calls, takes an address, ReDims.
    [TestMethod]
    [DataRow("Private Sub Bump(ByRef X As Long)\r\n    X = 9\r\n    M(1) = M(1) + X\r\nEnd Sub", "Private M(1 To 3) As Long", "", "| 18  0  0 |",
        DisplayName = "a callee that reads and writes the module's array")]
    [DataRow("Private Sub Bump(ByRef X As Long)\r\n    X = 9\r\n    Other X\r\nEnd Sub\r\nPrivate Sub Other(ByRef Y As Long)\r\n    Y = Y + 1\r\nEnd Sub",
        "Private M(1 To 3) As Long", "", "| 10  0  0 |", DisplayName = "a callee that calls another")]
    [DataRow("Private Sub Bump(ByRef X As Long)\r\n    X = CLng(VarPtr(X) - VarPtr(M(1)))\r\nEnd Sub", "Private M(1 To 3) As Long", "", "| 0  0  0 |",
        DisplayName = "a callee that takes the address of its parameter")]
    [DataRow("Private Sub Bump(ByRef X As Long)\r\n    On Error Resume Next\r\n    ReDim M(1 To 1)\r\n    Debug.Print Err.Number\r\n    X = 4\r\nEnd Sub",
        "Private M() As Long", "    ReDim M(1 To 3)", "| 10 ; 4  0  0 |", DisplayName = "a callee that ReDims the array its parameter is an element of")]
    public async Task ACalleeThatCouldTellACopy_IsGivenTheElement(string callee, string declarations, string setUp, string expected)
    {
        var run = await AssertAlikeAsync(Program(
            declarations,
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            setUp,
            "    Bump M(1)",
            "    Debug.Print M(1); M(2); M(3)",
            "End Sub",
            callee));

        StringAssert.Contains(run.Observed, expected);
        AssertInterpreted(run);
    }

    // a subscript outside the array: error 9 from the subscript, before the callee is entered.
    [TestMethod]
    public async Task ASubscriptOutsideTheArray_RaisesError9_BeforeTheCalleeRuns()
    {
        var run = await AssertAlikeAsync(Program(
            "Private Entered As Long",
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Dim A(1 To 3) As Long, I As Long",
            "    I = 5",
            "    On Error Resume Next",
            "    Bump A(I)",
            "    Debug.Print Err.Number; Err.Description; A(1)",
            "    Debug.Print Entered",
            "End Sub",
            "Private Sub Bump(ByRef X As Long)",
            "    Entered = 1",
            "    X = X + 1",
            "End Sub"));

        StringAssert.Contains(run.Observed, "| 9 ");
        StringAssert.Contains(run.Observed, "; 0 |");
    }

    // a subscript that calls is evaluated once, before the call, whichever engine makes it.
    [TestMethod]
    public async Task ASubscriptThatCalls_IsEvaluatedOnce_BeforeTheCall()
    {
        var run = await AssertAlikeAsync(Program(
            "Private Made As Long",
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Dim A(1 To 3) As Long",
            "    Bump A(Next2())",
            "    Debug.Print Made; A(1); A(2); A(3)",
            "End Sub",
            "Private Function Next2() As Long",
            "    Made = Made + 1",
            "    Next2 = Made + 1",
            "End Function",
            "Private Sub Bump(ByRef X As Long)",
            "    X = X + 5",
            "End Sub"));

        StringAssert.Contains(run.Observed, "| 1  0  5  0 |");
    }

    // an element of an array of another kind than the parameter's own scalar type: the interpreter gives it where it is.
    [TestMethod]
    [DataRow("Private A(1 To 3) As Variant", "Private Sub Bump(ByRef X As Variant)\r\n    X = 5\r\nEnd Sub", "| 5 |", DisplayName = "an array of Variants")]
    [DataRow("Private A(1 To 3) As String", "Private Sub Bump(ByRef X As String)\r\n    X = \"s\"\r\nEnd Sub", "| s |", DisplayName = "an array of Strings")]
    [DataRow("Private A(1 To 3) As Long", "Private Sub Bump(ByRef X As Variant)\r\n    X = 5\r\nEnd Sub", "| 5  0  0 |", DisplayName = "an element given to a Variant parameter")]
    [DataRow("Private A(1 To 3) As Object", "Private Sub Bump(ByRef X As Object)\r\n    Debug.Print X Is Nothing\r\nEnd Sub", "| True |", DisplayName = "an array of objects")]
    public async Task AnElementOfAnotherKind_IsTheInterpreters(string declarations, string callee, string expected)
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Program(
            declarations,
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Bump A(1)",
            "    Debug.Print A(1); A(2); A(3)",
            "End Sub",
            callee);
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, []);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, []);

        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        AssertInterpreted(compiled);
        StringAssert.Contains(compiled.Observed, expected);
    }

    // an element of an array a Variant holds is the interpreter's too.
    [TestMethod]
    public async Task AnElementOfAnArrayAVariantHolds_IsTheInterpreters()
    {
        var run = await AssertAlikeAsync(Program(
            "Private V As Variant",
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    V = Array(1, 2)",
            "    Bump V(1)",
            "    Debug.Print V(0); V(1)",
            "End Sub",
            "Private Sub Bump(ByRef X As Variant)",
            "    X = X + 10",
            "End Sub"));

        StringAssert.Contains(run.Observed, "| 1  12 |");
        AssertInterpreted(run);
    }

    // the arrays the elements are found in: a local, a module's, a parameter, a field of a class, one of two dimensions, a dynamic one.
    [TestMethod]
    public async Task AnElement_OfAnyArrayTheProcedureHolds_IsWhatTheCalleeAssigned()
    {
        var classes = new (string Name, string Source)[]
        {
            ("Holder", ModuleWorkspace.ClassModule("Holder",
                "Option Explicit",
                "Private Items(1 To 3) As Long",
                "",
                "Public Sub Fill()",
                "    Bump Items(2)",
                "    Bump Items(2)",
                "    Debug.Print Items(2)",
                "End Sub")),
        };
        var run = await AssertAlikeAsync(Program(
            "Private M() As Long",
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Dim L(0 To 2) As Long, D(1 To 2, 1 To 3) As Long, H As Holder",
            "    ReDim M(5 To 7)",
            "    Bump L(1)",
            "    Bump M(6)",
            "    Bump D(2, 3)",
            "    Through L",
            "    Set H = New Holder",
            "    H.Fill",
            "    Debug.Print L(0); L(1); L(2); M(5); M(6); D(2, 3)",
            "End Sub",
            "Private Sub Through(ByRef P() As Long)",
            "    Bump P(2)",
            "End Sub",
            BumpLong.Replace("Private", "Public")), classes);

        StringAssert.Contains(run.Observed, "| 2 ");
        StringAssert.Contains(run.Observed, "; 0  1  1  0  1  1 |");
    }

    // a For Each variable of the array's type given by reference is a variable of the procedure: no element is given.
    [TestMethod]
    public async Task AForEachVariable_GivenByReference_IsAVariable()
    {
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Go",
            "End Sub",
            "Private Sub Go()",
            "    Dim A(1 To 3) As Long, V As Long, N As Long",
            "    For Each V In A",
            "        Bump V",
            "        N = N + V",
            "    Next",
            "    Debug.Print N; A(1)",
            "End Sub",
            BumpLong));

        StringAssert.Contains(run.Observed, "| 3  0 |");
    }
}
