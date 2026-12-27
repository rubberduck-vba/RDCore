using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A record or an array given to a procedure compiled code calls (MS-VBAL §5.3.1.11: both are passed by reference): the parameter is a second name for the
/// caller's variable, so that a field or an element the callee writes, and an array it <c>ReDim</c>s, is the variable's after the call. A compiled callee is
/// called through its typed entry, given the cell of the variable, with no frame made; a program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledRecordArrayArgumentTests
{
    private const string Point = "Private Type TPoint\r\n    X As Long\r\n    Y As Long\r\nEnd Type\r\n";

    // the program run to its end with engine: what it did, and the direct calls of caller and the frames made for callee, of the bodies compiled for it.
    private static async Task<(string Observed, long Direct, long Frames)> RunAsync(string program, VBExecutionEngine engine, string caller, string callee)
    {
        (string, long, long) made = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([], program, (provider, run, _) =>
        {
            made = engine is VBExecutionEngine.Compiled
                ? (Observed(run), BodyOf(provider, caller).DirectCalls, BodyOf(provider, callee).FramesMade)
                : (Observed(run), 0, 0);
            return Task.CompletedTask;
        }, engine: engine);
        return made;
    }

    // the program run both ways: the compiled run is the interpreted one.
    private static async Task<(string Observed, long Direct, long Frames)> AssertAlikeAsync(string program, string caller, string callee)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, caller, callee);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, caller, callee);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        return compiled;
    }

    // every call made directly, and no frame made for the callee: under the random walk-back the interpreter makes some of the calls, and frames.
    private static void AssertDirect(long calls, (string Observed, long Direct, long Frames) run)
    {
        AssertCalls(calls, (run.Direct, 0));
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(0L, run.Frames, "the callee runs with no frame");
        }
    }

    [TestMethod]
    public async Task ARecordGivenToAProcedure_IsTheCallersVariable()
    {
        var run = await AssertAlikeAsync(Point + Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As Long",
            "    Dim I As Long, S As Long, P As TPoint",
            "    P.Y = 100",
            "    For I = 1 To 10",
            "        Bump P",
            "        S = S + Sum(P)",
            "    Next",
            "    Go = S * 1000 + P.X",
            "End Function",
            "Private Sub Bump(P As TPoint)",
            "    P.X = P.X + 1",
            "End Sub",
            "Private Function Sum(ByRef P As TPoint) As Long",
            "    Sum = P.X + P.Y",
            "End Function"), "Go", "Bump");

        StringAssert.Contains(run.Observed, "| 1055010 |");
        AssertDirect(20, run);
    }

    [TestMethod]
    public async Task AnArrayGivenToAProcedure_IsTheCallersVariable_AndItsReDimIsTheCallers()
    {
        var run = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim I As Long, S As Long, A() As Long, V() As Variant",
            "    ReDim A(1 To 3)",
            "    ReDim V(1 To 2)",
            "    V(1) = 5",
            "    For I = 1 To 4",
            "        BumpFirst A",
            "        S = S + FirstOf(A) + FirstVariant(V)",
            "    Next",
            "    Grow A",
            "    Go = S & \" \" & UBound(A) & \" \" & A(1) & \" \" & A(20)",
            "End Function",
            "Private Sub BumpFirst(A() As Long)",
            "    A(1) = A(1) + 1",
            "End Sub",
            "Private Function FirstOf(A() As Long) As Long",
            "    FirstOf = A(1)",
            "End Function",
            "Private Function FirstVariant(A() As Variant) As Long",
            "    FirstVariant = A(1)",
            "End Function",
            "Private Sub Grow(A() As Long)",
            "    ReDim Preserve A(1 To 20)",
            "    A(20) = 7",
            "End Sub"), "Go", "BumpFirst");

        StringAssert.Contains(run.Observed, "| 30 20 4 7 |");
        AssertCalls(13, (run.Direct, 0));
    }

    // the callee handed to the interpreter in the middle (its error handler): the frame made then holds the caller's cells, and what the interpreter writes
    // through the parameters is the caller's.
    [TestMethod]
    public async Task ARecordAndAnArrayGivenToACalleeTheInterpreterGoesOnWith_AreTheCallersVariables()
    {
        var run = await AssertAlikeAsync(Point + Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim I As Long, P As TPoint, A() As Long",
            "    ReDim A(1 To 2)",
            "    For I = 1 To 3",
            "        Touch P, A",
            "    Next",
            "    Go = P.X & \" \" & P.Y & \" \" & A(1) & \" \" & A(2)",
            "End Function",
            "Private Sub Touch(P As TPoint, A() As Long)",
            "    On Error GoTo Handler",
            "    P.X = P.X + 1",
            "    A(1) = A(1) + 1",
            "    Err.Raise 5",
            "    Exit Sub",
            "Handler:",
            "    P.Y = P.Y + 10",
            "    A(2) = A(2) + 10",
            "End Sub"), "Go", "Touch");

        StringAssert.Contains(run.Observed, "| 3 30 3 30 |");
        AssertCalls(3, (run.Direct, 0));
    }

    // a callee an error walks back to the interpreter, after it Set an element of the array it was given: the frame made then ends as the call's, and lets
    // go of nothing of the caller's array, whose element holds the object until the caller lets go of it.
    [TestMethod]
    public async Task AnArrayOfObjectsGivenToACalleeAnErrorWalksBack_KeepsTheObjectItsElementHolds()
    {
        var compiled = await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A() As Noisy, X As Noisy",
            "    ReDim A(1 To 2)",
            "    Set X = New Noisy",
            "    X.Name = \"w\"",
            "    On Error Resume Next",
            "    Fill A, X, 1",
            "    Debug.Print Err.Number; A(1) Is X",
            "    Set X = Nothing",
            "    Debug.Print \"x dropped\"",
            "    Erase A",
            "    Debug.Print \"a dropped\"",
            "End Sub",
            "Private Sub Fill(A() As Noisy, ByVal X As Noisy, ByVal D As Long)",
            "    Dim Small As Integer",
            "    Set A(1) = X",
            "    Small = 32767 + D",
            "End Sub"), Noisy(), expected: "6 True ; x dropped ; gone w ; a dropped");

        // the premise: the caller gives the callee its array directly, the alias whose frame's end this is about.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(1L, compiled["Main"].Body!.DirectCalls, "Main calls Fill directly");
        }
    }

    private static (string Name, string Source)[] Noisy()
        => [("Noisy", ModuleWorkspace.ClassModule("Noisy", ["Option Explicit", "Public Name As String",
            "Private Sub Class_Terminate()", "    Debug.Print \"gone \" & Name", "End Sub"]))];

    // a record passed down a recursion is the one variable at every level.
    [TestMethod]
    public async Task ARecordPassedDownARecursion_IsTheOneVariable()
    {
        var run = await AssertAlikeAsync(Point + Program(
            "Public Sub Main()",
            "    Dim P As TPoint",
            "    Down P, 50",
            "    Debug.Print P.X & \" \" & P.Y",
            "End Sub",
            "Private Sub Down(P As TPoint, ByVal N As Long)",
            "    If N = 0 Then Exit Sub",
            "    P.X = P.X + 1",
            "    Down P, N - 1",
            "    P.Y = P.Y + P.X",
            "End Sub"), "Down", "Down");

        StringAssert.Contains(run.Observed, "| 50 2500 |");
        AssertDirect(50, run);
    }

    private const string Line = "Private Type TLine\r\n    Quantity As Long\r\n    Total As Long\r\nEnd Type\r\n";

    // the loop reads the last element and the bound of an array on each pass, after a call that lends it an element of another one and gives the first
    // variable a longer array, two calls down from the callee, in one row before an error the loop resumes past. The element lent is of a
    // module's array, or of an array a record holds.
    [TestMethod]
    [DataRow("Lines(I)", "Grow N", "", DisplayName = "a call down")]
    [DataRow("Order.Items(I)", "Grow N", "", DisplayName = "an element of an array field")]
    [DataRow("Lines(I)", "Grow N: Err.Raise 5", "On Error Resume Next", DisplayName = "then an error")]
    public async Task AnArrayTheCalleeReDims_WhileItIsLentAnElementOfAnother_IsTheNewOneAfterTheCall(string lent, string further, string handler)
    {
        var run = await AssertAlikeAsync(Line + Program(
            "Private Type TOrder",
            "    Items() As TLine",
            "End Type",
            "Private Lines() As TLine",
            "Private Other() As Long",
            "Public Sub Main()",
            "    ReDim Lines(1 To 3)",
            "    ReDim Other(1 To 1)",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As Long",
            "    Dim I As Long, Order As TOrder",
            "    ReDim Order.Items(1 To 3)",
            "    " + handler,
            "    For I = 1 To 3",
            $"        {lent}.Quantity = I",
            $"        Price {lent}, I",
            $"        Go = Go * 1000 + {lent}.Total * 100 + Other(UBound(Other)) * 10 + UBound(Other)",
            "    Next",
            "End Function",
            "Private Sub Price(Line As TLine, ByVal N As Long)",
            "    Line.Total = Line.Quantity * 2",
            "    Further N",
            "End Sub",
            "Private Sub Further(ByVal N As Long)",
            "    " + further,
            "End Sub",
            "Private Sub Grow(ByVal N As Long)",
            "    ReDim Other(1 To N + 1)",
            "    Other(N + 1) = N + 5",
            "End Sub"), "Go", "Price");

        StringAssert.Contains(run.Observed, "| 262473684 |");
        AssertCalls(3, (run.Direct, 0));
    }

    // what a statement assigns the result of a call to held an object, which is let go of once the call returned, when the array the call was lent an element
    // of is no longer locked: its Class_Terminate gives the variable another array, which the loop reads and writes from there on. The array is named as the
    // module's variable, or as a parameter that is a second name for it.
    [TestMethod]
    [DataRow("Lines", DisplayName = "the module's variable")]
    [DataRow("A", DisplayName = "an array parameter")]
    public async Task TheArrayLent_WhichWhatTheResultReplacesReDims_IsTheNewOneAfterTheCall(string array)
    {
        var compiled = await CompiledErrorHandlingTests.AssertAlikeAsync(GrowsLines(
            "    Dim V As Variant",
            "    For I = 1 To 3",
            "        Set V = New Last",
            $"        V = Price({array}(I))",
            $"        {array}(I).Quantity = I",
            $"        Go = Go * 10 + UBound({array})",
            "    Next",
            "End Function",
            "Private Function Price(Line As TLine) As Variant",
            "    Line.Total = 1",
            "    Price = 5",
            "End Function"), Growing, expected: "| 456 1 2 3  1 1 1 |");

        // the premise: compiled code makes the calls, and finds the elements they are lent.
        AssertCalls(3, (compiled["Go"].Body!.DirectCalls, 0));
    }

    // an argument evaluated before the element is found gives the variable another array: the element lent is the new array's, which has what the callee writes.
    [TestMethod]
    [DataRow("New First", "ByVal X As Object", DisplayName = "New, whose Class_Initialize does")]
    [DataRow("Grown()", "ByVal X As Long", DisplayName = "a function that does")]
    public async Task TheArrayLent_WhichAnotherArgumentReDims_IsTheNewOneInTheCall(string argument, string parameter)
        => await CompiledErrorHandlingTests.AssertAlikeAsync(GrowsLines(
            "    For I = 1 To 3",
            "        Lines(I).Quantity = I",
            $"        Price Lines(I), {argument}",
            "        Go = Go * 10 + UBound(Lines)",
            "    Next",
            "End Function",
            "Private Function Grown() As Long",
            "    Grow",
            "End Function",
            $"Private Sub Price(Line As TLine, {parameter})",
            "    Line.Total = Line.Quantity",
            "End Sub"), Growing, expected: "| 456 1 2 3  1 2 3 |");

    // the lines of Go, which loops over the module's Lines, given to it as A too: what it returns, and each line's fields. Grow makes Lines one longer.
    private static string GrowsLines(params string[] go) => Line + Program([
        "Private Lines() As TLine",
        "Public Sub Main()",
        "    ReDim Lines(1 To 3)",
        "    Debug.Print Go(Lines) & \" \" & Lines(1).Quantity & \" \" & Lines(2).Quantity & \" \" & Lines(3).Quantity & \"  \" & Lines(1).Total & \" \" & Lines(2).Total & \" \" & Lines(3).Total",
        "End Sub",
        "Public Sub Grow()",
        "    ReDim Preserve Lines(1 To UBound(Lines) + 1)",
        "End Sub",
        "Private Function Go(A() As TLine) As Long",
        "    Dim I As Long",
        .. go]);

    private static readonly (string Name, string Source)[] Growing =
    [
        ("First", ModuleWorkspace.ClassModule("First", ["Option Explicit", "Private Sub Class_Initialize()", "    Grow", "End Sub"])),
        ("Last", ModuleWorkspace.ClassModule("Last", ["Option Explicit", "Private Sub Class_Terminate()", "    Grow", "End Sub"])),
    ];

    // elements of two arrays lent at each level of a recursion, after a number: each parameter is its own element, each level's array stays locked until its
    // call returns (error 10, MS-VBAL §5.4.3.3), and neither is locked once all have.
    [TestMethod]
    public async Task ElementsOfTwoArraysLentDownARecursion_AreEachItsOwnParameter_AndLockTheirArraysUntilTheirCallReturns()
    {
        var run = await AssertAlikeAsync(Line + Program(
            "Private A() As TLine",
            "Private B() As TLine",
            "Private Errors As Long",
            "Public Sub Main()",
            "    ReDim A(1 To 3)",
            "    ReDim B(1 To 3)",
            "    Down 3, A(3), B(3)",
            "    Down 1, A(1), A(2)",
            "    Debug.Print Errors & \" \" & A(1).Total & \" \" & A(2).Total & \" \" & A(3).Total & \" \" & B(1).Total & \" \" & B(2).Total & \" \" & B(3).Total",
            "    ReDim A(1 To 4)",
            "    ReDim B(1 To 5)",
            "    Debug.Print UBound(A) & \" \" & UBound(B)",
            "End Sub",
            "Private Sub Down(ByVal N As Long, P As TLine, Q As TLine)",
            "    P.Total = P.Total + N",
            "    Q.Total = Q.Total + 10 * N",
            "    If N > 1 Then Down N - 1, A(N - 1), B(N - 1)",
            "    Errors = Errors + Refused()",
            "End Sub",
            "Private Function Refused() As Long",
            "    On Error Resume Next",
            "    ReDim A(1 To 9)",
            "    Refused = Err.Number",
            "End Function"), "Down", "Down");

        StringAssert.Contains(run.Observed, "| 40 2 12 3 10 20 30 ; 4 5 |");
        AssertCalls(6, (run.Direct, 0));
    }
}
