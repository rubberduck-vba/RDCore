using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// What compiled code gives a call that returns an object (<strong>MS-VBAL §5.3.1.11</strong>): objects that calls return or <c>New</c> makes, and the
/// default of an <c>Optional</c> parameter of an enumeration or of the <c>String</c> type the call leaves out. A program runs as it does in the
/// interpreter: the order the arguments are evaluated in, when each object terminates (<strong>MS-VBAL §5.3.1.10</strong>), what the callee is given, and
/// the error a callee raises.
/// </summary>
[TestClass]
public sealed class CompiledFactoryArgumentTests
{
    // a class whose objects say when they terminate, and one that has a factory.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Thing", ModuleWorkspace.ClassModule("Thing",
            "Option Explicit",
            "Public Name As String",
            "Public Function Pair(ByVal A As Thing, ByVal B As Thing) As Long",
            "    Pair = 1",
            "End Function",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"~\" & Name",
            "End Sub")),
        ("Maker", ModuleWorkspace.ClassModule("Maker",
            "Option Explicit",
            "Public Enum Level",
            "    Low = -2",
            "    Flat = 0",
            "    High = 3",
            "End Enum",
            "Public Function Create(ByVal A As Thing, ByVal B As Thing, Optional ByVal L As Level = High, Optional ByVal Title As String) As Thing",
            "    Debug.Print \"create \" & A.Name & B.Name & L & Len(Title)",
            "    Set Create = B",
            "End Function")),
    ];

    // the module's functions: Tagged says its name when it is called, so that what is printed is the order of the calls.
    private static readonly string[] Functions =
    [
        "Private Function Tagged(ByVal Tag As String) As Thing",
        "    Debug.Print Tag",
        "    Set Tagged = New Thing",
        "    Tagged.Name = Tag",
        "End Function",
        "Private Function Pick(ByVal A As Thing, ByVal B As Thing) As Thing",
        "    Set Pick = A",
        "End Function",
        "Private Function Keeping(ByVal A As Thing, ByVal B As Thing) As Thing",
        "    Set Held = A",
        "    Set Keeping = B",
        "End Function",
        "Private Function Failing(ByVal A As Thing) As Thing",
        "    Err.Raise 5",
        "End Function",
        "Private Function Placed(ByVal X As Long, ByVal Y As Long) As Thing",
        "    Debug.Print \"placed \" & X & \" \" & Y",
        "    Set Placed = New Thing",
        "End Function",
        "Private Function Levelled(ByVal A As Thing, Optional ByVal L As Level = High, Optional ByVal M As Level = Low, Optional ByVal N As Level) As Thing",
        "    Debug.Print \"levels \" & L & \" \" & M & \" \" & N",
        "    Set Levelled = A",
        "End Function",
        "Private Function Titled(ByVal A As Thing, Optional ByVal D As String = \"dflt\", Optional ByVal N As String, Optional ByRef R As String) As Thing",
        "    Debug.Print D & \"|\" & Len(N) & \"|\" & Len(R)",
        "    Debug.Print StrPtr(N) = 0; StrPtr(R) = 0",
        "    N = N & \"x\"",
        "    R = R & \"y\"",
        "    Debug.Print N & R",
        "    Set Titled = A",
        "End Function",
        "Private Function PairOf(ByVal A As Thing, ByVal B As Thing) As Long",
        "    PairOf = 1",
        "End Function",
        "Private Function CountOf(ByVal A As Thing) As Long",
        "    CountOf = 1",
        "End Function",
        "Private Sub Told(ByVal N As Long)",
        "    Debug.Print \"told \" & N",
        "End Sub",
        "Private Sub Noted(ByVal A As Thing)",
        "    Debug.Print \"noted \" & A.Name",
        "End Sub",
    ];

    // the body, its lines apart by " ;; ", in a procedure of its own, which lets go of its variables when it returns.
    private static string Program(string body)
    {
        string[] lines =
        [
            "Option Explicit",
            "Private Type TPoint",
            "    X As Long",
            "    Y As Long",
            "End Type",
            "Private Held As Thing",
            "Public Sub Main()",
            "    Go",
            "    Debug.Print \"end\"",
            "End Sub",
            "Private Sub Go()",
            .. body.Split(" ;; ").Select(static line => "    " + line),
            "End Sub",
            .. Functions,
        ];
        return string.Join("\r\n", lines) + "\r\n";
    }

    // the program run both ways, printing expected when MS-VBA's answer is known; then compiled code makes the statement written as `statement` itself:
    // the interpreter neither steps it nor runs it as a support call. With calls, that many calls were made by Go in compiled code. Under the random
    // walk-back any activation may be handed to the interpreter, which makes the calls after.
    private static async Task AssertMadeAsync(string body, string statement, long? calls = null, string? expected = null)
    {
        var program = Program(body);
        var compiled = await AssertAlikeAsync(program, Classes, expected);
        Assert.IsTrue(compiled.TryGetValue("Go", out var result), "Go was not called");
        var made = result.Body ?? throw new AssertFailedException($"Go: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");

        var line = Array.FindIndex(program.Split("\r\n"), each => each.Trim() == statement);
        Assert.IsGreaterThanOrEqualTo(0, line, $"{statement} is a line of the program");
        var left = result.Stepped.Concat(result.SupportCalls).Where(reason => reason.Location is null || reason.Location.Value.Range.Start.Line == line);
        Assert.AreEqual("", string.Join("; ", left.Select(reason => $"{reason.Kind} {reason.Detail}")), $"{statement} is left to the interpreter");
        if (calls is { } count && !CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(count, made.DirectCalls + made.IndirectCalls, "Go's calls made by compiled code");
        }
    }

    // the calls among the arguments made left to right, those of the target last, and each object let go of when the statement is over: what the calls inside
    // the target were given, then the arguments in the order of the parameters, then the target; what the calls inside an argument were given before what
    // the argument gives (observed in Excel).
    [TestMethod]
    [DataRow("Told Pick(Tagged(\"a\"), Tagged(\"b\")).Pair(Tagged(\"c\"), Tagged(\"d\"))", 7L, "| c ; d ; a ; b ; told 1 ; ~b ; ~c ; ~d ; ~a ; end |",
        DisplayName = "the target of a member call")]
    [DataRow("Told CountOf(Pick(Tagged(\"a\"), Tagged(\"b\")))", 5L, "| a ; b ; told 1 ; ~b ; ~a ; end |", DisplayName = "an argument")]
    [DataRow("Told PairOf(Pick(New Thing, Tagged(\"b\")), New Thing)", 4L, "| b ; told 1 ; ~b ; ~ ; ~ ; end |", DisplayName = "beside a New")]
    public async Task ObjectsGivenToAFactoryInsideAStatement_AreLetGoOfAsMsVbaDoes(string statement, long calls, string expected)
        => await AssertMadeAsync(statement, statement, calls, expected);

    // an object variable Set to what a factory given objects returns: what the factory does not return or keep is let go of when the Set is over.
    [TestMethod]
    [DataRow("Set X = Pick(Tagged(\"a\"), Tagged(\"b\"))", 3L, DisplayName = "two calls, one of whose objects is returned")]
    [DataRow("Set X = Pick(Pick(Tagged(\"a\"), Tagged(\"b\")), Pick(Tagged(\"c\"), Tagged(\"d\")))", 7L, DisplayName = "one level deeper")]
    [DataRow("Set X = Pick(New Thing, Tagged(\"b\"))", 2L, DisplayName = "a New")]
    [DataRow("Set X = Keeping(Tagged(\"a\"), Tagged(\"b\"))", 3L, DisplayName = "an object the factory keeps")]
    public async Task ASetOfWhatAFactoryGivenObjectsReturns_IsCompiled(string statement, long calls)
        => await AssertMadeAsync($"Dim X As Thing ;; {statement} ;; Debug.Print \"set \" & X.Name ;; Set Held = Nothing ;; Debug.Print \"after\"", statement, calls);

    // the variable holds the last reference to an object, given to the factory too: its Class_Terminate runs once the factory returned (observed in Excel).
    [TestMethod]
    public async Task AnObjectTheSetReplaces_TerminatesAfterTheFactoryReturned()
        => await AssertMadeAsync("Dim X As Thing ;; Set X = Tagged(\"x\") ;; Set X = Pick(Tagged(\"a\"), X) ;; Debug.Print X.Name",
            "Set X = Pick(Tagged(\"a\"), X)", expected: "| x ; a ; ~x ; a ; ~a ; end |");

    // references held once, twice, by the variable that is Set, and at the end of the procedure by two variables.
    [TestMethod]
    public async Task VariablesSetToWhatFactoriesReturn_LetGoOfTheirObjectsAsTheInterpreterDoes()
        => await AssertMadeAsync(string.Join(" ;; ",
            "Dim X As Thing, Y As Thing, Z As Thing",
            "Set X = Pick(Tagged(\"a\"), Tagged(\"b\"))",
            "Set Y = X",
            "Set X = Pick(Tagged(\"c\"), Y)",
            "Set X = Pick(X, Tagged(\"d\"))",
            "Set Y = Nothing",
            "Set Z = Pick(Tagged(\"e\"), Tagged(\"f\"))",
            "Debug.Print X.Name & Z.Name"), "Set X = Pick(X, Tagged(\"d\"))");

    // the object a factory given objects returns, as the argument of a call statement and as the object of a With block.
    [TestMethod]
    [DataRow("Noted Pick(Tagged(\"a\"), Tagged(\"b\"))", "Debug.Print \"after\"", 4L, DisplayName = "a call statement")]
    [DataRow("With Pick(Tagged(\"a\"), Tagged(\"b\"))", "Debug.Print .Name ;; End With ;; Debug.Print \"after\"", 3L, DisplayName = "a With block")]
    public async Task WhatAFactoryGivenObjectsReturns_IsGivenToTheStatement(string statement, string then, long calls)
        => await AssertMadeAsync($"{statement} ;; {then}", statement, calls);

    // an error the factory raises once its argument was made: the object is let go of, the variable keeps what it held, and the handler sees the error.
    [TestMethod]
    [DataRow("On Error Resume Next ;; Set X = Failing(Tagged(\"a\")) ;; Debug.Print Err.Number ;; Debug.Print X.Name", DisplayName = "under Resume Next")]
    [DataRow("On Error GoTo Handler ;; Set X = Failing(Tagged(\"a\")) ;; Exit Sub ;; Handler: ;; Debug.Print Err.Number ;; Debug.Print X.Name",
        DisplayName = "with a handler")]
    public async Task AnErrorAFactoryRaises_AfterItsArgumentWasMade_IsTheInterpreters(string statements)
        => await AssertMadeAsync($"Dim X As Thing ;; Set X = Tagged(\"x\") ;; {statements}", "Set X = Failing(Tagged(\"a\"))");

    // an Optional parameter of an enumeration left out is given its declared default, a negative one too, or 0 when it declares none.
    [TestMethod]
    public async Task AFactory_LeavingOutAnOptionalEnum_IsGivenItsDefault()
        => await AssertMadeAsync("Dim X As Thing ;; Set X = Levelled(Tagged(\"a\")) ;; Debug.Print X.Name",
            "Set X = Levelled(Tagged(\"a\"))", calls: 2, expected: "| a ; levels 3 -2 0 ; a ; ~a ; end |");

    // an Optional String left out is given its declared default, or vbNullString when it declares none, by value or by reference; the callee assigns it.
    [TestMethod]
    public async Task AFactory_LeavingOutAnOptionalString_IsGivenItsDefault()
        => await AssertMadeAsync("Dim X As Thing ;; Set X = Titled(Tagged(\"a\")) ;; Set X = Titled(X) ;; Debug.Print X.Name",
            "Set X = Titled(Tagged(\"a\"))", expected: "| a ; dflt|0|0 ;");

    // a factory of an object, given object variables, which leaves out an enumeration and a String.
    [TestMethod]
    public async Task AFactoryOfAnObject_GivenObjects_LeavingOutAnEnumAndAString_IsCompiled()
        => await AssertMadeAsync(
            "Dim M As Maker, A As Thing, B As Thing, X As Thing ;; Set M = New Maker ;; Set A = Tagged(\"a\") ;; Set B = Tagged(\"b\")"
                + " ;; Set X = M.Create(A, B) ;; Debug.Print X.Name",
            "Set X = M.Create(A, B)", calls: 3, expected: "| a ; b ; create ab30 ; b ;");

    // the fields of a record read in the arguments.
    [TestMethod]
    public async Task AFactoryGivenFieldsOfARecord_IsCompiled()
        => await AssertMadeAsync("Dim This As TPoint, A As Long, X As Thing ;; This.X = 3 ;; This.Y = 4 ;; A = 10 ;; Set X = Placed(This.X + A, This.Y + A)",
            "Set X = Placed(This.X + A, This.Y + A)", calls: 1, expected: "| placed 13 14 ;");
}
