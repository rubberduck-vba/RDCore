using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL §5.4.2.21: a <c>With</c> block over an element of an array of records, the array a variable (a local, a <c>Static</c>, a module's, a parameter),
/// names the element its <c>With</c> found, once: a field written through the block is the element's, read back by its subscripts after <c>End With</c>.
/// The block locks the array until its <c>End With</c>, or until the procedure returns: <c>ReDim</c>, <c>ReDim Preserve</c> and <c>Erase</c> of a
/// resizable one raise error 10, in the procedure or in one it calls. An element outside the array raises error 9 at the <c>With</c>. Compiled code runs
/// the <c>With</c> of such a block itself, with no support call. Each program runs the same in both engines.
/// </summary>
[TestClass]
public sealed class CompiledWithElementTests
{
    private static string Program(params string[] lines) => string.Join("\r\n", [
        "Private Type TP", "    X As Long", "    D As Double", "    S As String", "    V As Variant", "    O As Object", "    N(1) As Long", "End Type",
        "Private M(1 To 3) As TP",
        "Private MR() As TP",
        "Private MB() As TP",
        "Private RX As Long",
        "Private Acc As String",
        "Private Sub Say(ByVal V As Variant)", "    Acc = Acc & CStr(V) & \"|\"", "End Sub",
        .. lines]) + "\r\n";

    // the program run both ways, alike, printing expected; and procedure compiled.
    private static async Task<CompilationResult> AssertCompiledAsync(string expected, string procedure, params string[] lines)
    {
        var results = await AssertAlikeAsync(Program(lines), expected: expected);
        Assert.IsTrue(results.TryGetValue(procedure, out var result), $"{procedure} was not called");
        Assert.IsNotNull(result.Body, $"{procedure}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        return result;
    }

    // the statements given, in a procedure of their own (Grow) that Main calls under On Error Resume Next: Main prints the error that ended Grow, then MR's
    // upper bound and MR(1).X.
    private static string[] Growing(string block) => [
        "Public Sub Main()",
        "    ReDim MR(1): ReDim MB(1)",
        "    On Error Resume Next",
        "    Grow",
        "    Say Err.Number",
        "    Say UBound(MR) & \":\" & MR(1).X",
        "    Debug.Print Acc",
        "End Sub",
        "Private Sub Grow()",
        "    Dim I As Long",
        "    I = 1",
        .. block.Split(";;").Select(line => "    " + line.Trim()),
        "End Sub",
        "Private Sub Regrow()",
        "    ReDim MR(3)",
        "End Sub",
        "Private Sub Deep(ByVal N As Long)",
        "    If N = 0 Then",
        "        With MR(1)",
        "            .X = 5",
        "            Deep 1",
        "        End With",
        "    Else",
        "        ReDim MR(3)",
        "    End If",
        "End Sub"];

    // every field type written through the block is the element's: the element itself, not a copy of it; the element next to it is left as it was.
    [TestMethod]
    [DataRow("Dim A(1 To 3) As TP", "2", "A(I)", "A(1)", DisplayName = "a local fixed-size array")]
    [DataRow("Dim A() As TP: ReDim A(-1 To 1)", "0", "A(I)", "A(-1)", DisplayName = "a local resizable array, lower bound -1")]
    [DataRow("Static A(2) As TP", "0", "A(I)", "A(1)", DisplayName = "a Static array")]
    [DataRow("", "3", "M(I)", "M(2)", DisplayName = "a module's fixed-size array")]
    [DataRow("ReDim MR(0 To 2)", "1", "MR(I)", "MR(2)", DisplayName = "a module's resizable array")]
    [DataRow("Dim A(1, -1 To 1) As TP", "1", "A(I, -1)", "A(I, 0)", DisplayName = "an array of two dimensions")]
    [DataRow("Dim A(1 To 3) As TP, D As Double: D = 1.5", "1", "A(D)", "A(1)", DisplayName = "a Double subscript, rounded to even")]
    public async Task EveryFieldWrittenThroughTheBlock_IsTheElementsField(string declare, string index, string element, string other)
        => await AssertCompiledAsync("8|2.5|s|v|True|4|9|0|", "Main",
            "Public Sub Main()",
            $"    {declare}",
            "    Dim I As Long",
            $"    I = {index}",
            $"    With {element}",
            "        .X = 7",
            "        .D = 2.5",
            "        .S = \"s\"",
            "        .V = \"v\"",
            "        Set .O = Nothing",
            "        .N(1) = 4",
            "        .X = .X + 1",
            $"        {element}.N(0) = 9",
            "    End With",
            $"    Say {element}.X: Say {element}.D: Say {element}.S: Say {element}.V: Say {element}.O Is Nothing: Say {element}.N(1): Say {element}.N(0)",
            $"    Say {other}.X",
            "    Debug.Print Acc",
            "End Sub");

    // compiled code runs the With itself: a block opened on each of 20 passes makes fewer support calls than there are passes (the interpreter's With
    // would make one each), and writes the same element each time. Count is given MR as P, an array parameter.
    [TestMethod]
    [DataRow("Dim A(1 To 3) As TP", "A(I)", DisplayName = "a local fixed-size array")]
    [DataRow("Dim A() As TP: ReDim A(-1 To 1)", "A(I - 2)", DisplayName = "a local resizable array, lower bound -1")]
    [DataRow("Static A(2) As TP", "A(I)", DisplayName = "a Static array")]
    [DataRow("", "M(I)", DisplayName = "a module's fixed-size array")]
    [DataRow("", "MR(I)", DisplayName = "a module's resizable array")]
    [DataRow("", "P(I)", DisplayName = "an array parameter")]
    [DataRow("Dim A(1, -1 To 1) As TP", "A(I, -1)", DisplayName = "an array of two dimensions")]
    public async Task ABlockOpenedOnEachPass_IsOpenedByCompiledCode(string declare, string element)
    {
        const long Passes = 20;
        var result = await AssertCompiledAsync($"{Passes}|", "Count",
            "Public Sub Main()",
            "    ReDim MR(1)",
            "    Count MR",
            "    Say RX",
            "    Debug.Print Acc",
            "End Sub",
            "Private Sub Count(P() As TP)",
            $"    {declare}",
            "    Dim I As Long, K As Long",
            "    I = 1",
            $"    For K = 1 To {Passes}",
            $"        With {element}",
            "            .X = .X + 1",
            "        End With",
            "    Next",
            $"    RX = {element}.X",
            "End Sub");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsLessThan(Passes, result.Body!.SupportCallsMade,
                $"Count's support calls: {string.Join("; ", result.SupportCalls.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        }
    }

    // a block opened on each pass of a loop names each element in turn, and the array is let go of at each End With.
    [TestMethod]
    public async Task ABlockOpenedOnEachElement_NamesEachInTurn()
        => await AssertCompiledAsync("6|3|0|5|", "Main",
            "Public Sub Main()",
            "    Dim A() As TP, I As Long, T As Long",
            "    ReDim A(1 To 3)",
            "    For I = 1 To 3",
            "        With A(I)",
            "            .X = I",
            "            T = T + .X",
            "        End With",
            "    Next",
            "    Say T",
            "    Say A(3).X",
            "    ReDim A(5)",
            "    Say A(3).X",
            "    Say UBound(A)",
            "    Debug.Print Acc",
            "End Sub");

    // MS-VBAL §5.4.2.21: the array the block subscripts is locked until its End With - in the procedure, in one it calls, and in a later activation of the
    // same procedure - and only that array; a fixed-size one, whose elements stay where they are, is not (observed in Excel, WithBlockArrayLockTests).
    [TestMethod]
    [DataRow("With MR(I) ;; .X = 5 ;; ReDim MR(3) ;; End With", "10|1:5|", DisplayName = "ReDim of the array")]
    [DataRow("With MR(I) ;; .X = 5 ;; ReDim Preserve MR(3) ;; End With", "10|1:5|", DisplayName = "ReDim Preserve of the array")]
    [DataRow("With MR(I) ;; .X = 5 ;; Erase MR ;; End With", "10|1:5|", DisplayName = "Erase of the array")]
    [DataRow("With MR(I) ;; .X = 5 ;; Regrow ;; End With", "10|1:5|", DisplayName = "ReDim of the array in a procedure the block calls")]
    [DataRow("Deep 0", "10|1:5|", DisplayName = "ReDim of the array in a later activation of the procedure")]
    [DataRow("With MB(I) ;; With MR(I) ;; .X = 5 ;; End With ;; ReDim MB(3) ;; End With", "10|1:5|", DisplayName = "the outer block's array, after the inner's End With")]
    [DataRow("With MR(I) ;; .X = 5 ;; End With ;; ReDim Preserve MR(3)", "0|3:5|", DisplayName = "the array, after End With")]
    [DataRow("With MB(I) ;; MR(I).X = 5 ;; ReDim Preserve MR(3) ;; End With", "0|3:5|", DisplayName = "an array the block does not subscript")]
    [DataRow("With MR(I) ;; .X = 5 ;; GoTo Out ;; End With ;; Out: ;; ReDim Preserve MR(3)", "10|1:5|", DisplayName = "a block left by GoTo")]
    [DataRow("Dim A() As TP ;; ReDim A(1) ;; With A(I) ;; ReDim A(3) ;; End With", "10|1:0|", DisplayName = "a local array")]
    [DataRow("Dim A(1) As TP ;; A(1).X = 4 ;; With A(I) ;; Erase A ;; MR(1).X = .X + 2 ;; .X = 3 ;; End With ;; MR(1).X = MR(1).X * 10 + A(1).X", "0|1:23|",
        DisplayName = "a local fixed-size array, cleared in place")]
    public async Task AnArrayTheBlockSubscripts_IsLockedUntilItsEndWith(string block, string expected)
        => await AssertCompiledAsync(expected, "Grow", Growing(block));

    // the With statement evaluates its subscript once: a call in the block that changes the variable does not move the block to another element.
    [TestMethod]
    public async Task ASubscriptChangedByACallInTheBlock_LeavesTheBlockOnTheElementItsWithFound()
        => await AssertCompiledAsync("7|0|2|", "Main",
            "Public Sub Main()",
            "    Dim I As Long",
            "    ReDim MR(2)",
            "    I = 1",
            "    With MR(I)",
            "        Bump I",
            "        .X = 7",
            "    End With",
            "    Say MR(1).X",
            "    Say MR(2).X",
            "    Say I",
            "    Debug.Print Acc",
            "End Sub",
            "Private Sub Bump(ByRef I As Long)",
            "    I = I + 1",
            "End Sub");

    // MS-VBAL §5.6.13.1: an element outside its array raises error 9 at the With; under On Error Resume Next the block has no record, and a field of it
    // raises error 91.
    [TestMethod]
    [DataRow("With MR(I + 4) ;; .X = 5 ;; End With", "9|1:0|", DisplayName = "the error ends the procedure")]
    [DataRow("On Error Resume Next ;; With MR(I + 4) ;; Say Err.Number ;; Err.Clear ;; .X = 5 ;; Say Err.Number ;; End With", "9|91|",
        DisplayName = "resumed past")]
    public async Task AnElementOutsideItsArray_RaisesError9AtTheWith(string block, string expected)
        => await AssertCompiledAsync(expected, "Grow", Growing(block));

    // MS-VBA evaluates the subscripts of an element before it reads the array: a subscript that resizes the array names the element of the array after the
    // call, whether ReDim Preserve kept the element (Grown) or ReDim made another array, whose element 1 holds 40 (Fresh); the element written before the
    // statement, or not (observed in Excel, oracle with-subscript-resizes, rows A to E). The other rows are the same order where the element is read, let
    // whole or passed ByRef, its subscript evaluated once.
    [TestMethod]
    [DataRow("", "MR(Grown()).X = 77", "3|77|", DisplayName = "A: written, the array kept")]
    [DataRow("MR(1).X = 4", "With MR(Grown()) ;; .X = .X + 10 ;; End With", "3|14|", DisplayName = "B: a With, the array kept")]
    [DataRow("", "MR(Fresh()).X = 77", "3|77|", DisplayName = "C: written, another array")]
    [DataRow("MR(1).X = 4", "Say MR(Grown()).X", "4|3|4|", DisplayName = "D: read, the array kept")]
    [DataRow("MR(1).X = 4", "With MR(Fresh()) ;; .X = .X + 10 ;; End With", "3|50|", DisplayName = "E: a With, another array")]
    [DataRow("MR(1).X = 4", "Say MR(Fresh()).X", "40|3|40|", DisplayName = "read, another array")]
    [DataRow("", "Dim T As TP ;; T.X = 99 ;; MR(Counted()) = T ;; Say RX", "1|3|99|", DisplayName = "the whole element let, the subscript evaluated once")]
    [DataRow("", "BumpAll MR(Grown())", "3|10|", DisplayName = "the element passed ByRef")]
    [DataRow("", "Bump MR(Grown()).X", "3|10|", DisplayName = "a field of the element passed ByRef")]
    public async Task ASubscriptThatResizesTheArray_NamesTheElementOfTheArrayAfterTheCall(string before, string statement, string expected)
        => await AssertAlikeAsync(Program([
            "Public Sub Main()",
            "    ReDim MR(1)",
            $"    {before}",
            "    Touch",
            "    Debug.Print Acc",
            "End Sub",
            "Private Sub Touch()",
            .. statement.Split(";;").Select(line => "    " + line.Trim()),
            "    Say UBound(MR)",
            "    Say MR(1).X",
            "End Sub",
            "Private Function Grown() As Long",
            "    ReDim Preserve MR(3)",
            "    Grown = 1",
            "End Function",
            "Private Function Fresh() As Long",
            "    ReDim MR(3)",
            "    MR(1).X = 40",
            "    Fresh = 1",
            "End Function",
            "Private Function Counted() As Long",
            "    RX = RX + 1",
            "    Counted = Grown()",
            "End Function",
            "Private Sub Bump(ByRef V As Long)",
            "    V = V + 10",
            "End Sub",
            "Private Sub BumpAll(ByRef R As TP)",
            "    R.X = R.X + 10",
            "End Sub"]), expected: expected);

    // a block left by Exit For or GoTo is opened again on the next pass, on the element of that pass.
    [TestMethod]
    public async Task ABlockLeftByAJump_IsOpenedAgainOnTheNextElement()
        => await AssertCompiledAsync("10|11|0|", "Main",
            "Public Sub Main()",
            "    Dim I As Long",
            "    ReDim MR(2)",
            "    For I = 0 To 2",
            "        With MR(I)",
            "            .X = .X + 10 + I",
            "            If I = 0 Then GoTo Skip",
            "            Exit For",
            "        End With",
            "Skip:",
            "    Next",
            "    Say MR(0).X",
            "    Say MR(1).X",
            "    Say MR(2).X",
            "    Debug.Print Acc",
            "End Sub");

    // a block of an element nested in the block of a record variable: `.X` is the element's in it, and the variable's again after its End With.
    [TestMethod]
    public async Task ABlockNestedInARecordVariablesBlock_NamesTheElement_ThenTheVariableAgain()
        => await AssertCompiledAsync("11|2|", "Main",
            "Public Sub Main()",
            "    Dim R As TP, I As Long",
            "    ReDim MR(1)",
            "    I = 1",
            "    With R",
            "        .X = 1",
            "        With MR(I)",
            "            .X = 2",
            "        End With",
            "        .X = .X + 10",
            "    End With",
            "    Say R.X",
            "    Say MR(1).X",
            "    Debug.Print Acc",
            "End Sub");

    // the classes whose code runs in a block of the tests below: Ending's Class_Terminate and Grow and Starting's Class_Initialize try to resize MR (TryGrow
    // prints the error); Source raises an event in a block of its own array, which its handler in Sink tries to resize.
    private static readonly (string Name, string Source)[] Growers =
    [
        ("Ending", ModuleWorkspace.ClassModule("Ending", "Private Sub Class_Terminate()", "    TryGrow", "End Sub", "Public Sub Grow()", "    TryGrow", "End Sub")),
        ("Starting", ModuleWorkspace.ClassModule("Starting", "Private Sub Class_Initialize()", "    TryGrow", "End Sub")),
        ("Source", ModuleWorkspace.ClassModule("Source", "Private Type TI", "    X As Long", "End Type",
            "Public Event Grown()", "Private Items() As TI", "Public Sub Fire()",
            "    ReDim Items(1)", "    Dim I As Long", "    I = 1", "    With Items(I)", "        .X = 5", "        RaiseEvent Grown", "        .X = .X + 1",
            "    End With", "    RaiseEvent Grown", "    Note Items(1).X", "End Sub",
            "Public Sub Grow()", "    On Error Resume Next", "    ReDim Preserve Items(3)", "    Note Err.Number", "End Sub")),
        ("Sink", ModuleWorkspace.ClassModule("Sink", "Public WithEvents Of1 As Source", "Private Sub Of1_Grown()", "    Of1.Grow", "End Sub")),
    ];

    private static string[] Calling(string before, string statement, string called = "Block") => [
        "Public Sub Main()",
        "    ReDim MR(1)",
        "    " + called,
        "    TryGrow",
        "    Say MR(1).X",
        "    Debug.Print Acc",
        "End Sub",
        "Private Sub Block()",
        "    Dim I As Long, N As Long",
        "    I = 1",
        .. before.Split(";;").Select(line => "    " + line.Trim()),
        "    With MR(I)",
        "        .X = 5",
        .. statement.Split(";;").Select(line => "        " + line.Trim()),
        "        .X = .X + 1",
        "    End With",
        "    TryGrow",
        "End Sub",
        "Public Sub Note(ByVal V As Long)", "    Say V", "End Sub",
        "Public Sub TryGrow()", "    On Error Resume Next", "    ReDim Preserve MR(UBound(MR) + 1)", "    Say Err.Number", "End Sub",
        "Private Sub Twice()", "    TryGrow", "End Sub",
        "Private Function Grew() As Long", "    TryGrow", "    Grew = 1", "End Function"];

    // MS-VBAL §5.4.2.21: whatever runs the program's code inside the block finds the array locked, and the block's fields are the element's after it; once
    // the block ended, the array is resized. Compiled code runs each of these statements itself, or leaves it to the interpreter.
    [TestMethod]
    [DataRow("", "TryGrow", DisplayName = "a call")]
    [DataRow("", "Twice", DisplayName = "a call two deep")]
    [DataRow("", "N = Grew() + 1", DisplayName = "a function in an expression")]
    [DataRow("", "Dim S As Starting ;; Set S = New Starting", DisplayName = "a Class_Initialize")]
    [DataRow("Dim R As TP, Q As TP ;; Set R.O = New Ending", "R = Q", DisplayName = "a Class_Terminate, a record let over its object")]
    [DataRow("Dim V As Variant, C As New Collection ;; C.Add \"s\" ;; Set V = New Ending", "V = C.Item(1)", DisplayName = "a Class_Terminate, a Variant let what a Collection holds")]
    [DataRow("Dim H As Ending ;; Set H = New Ending", "Set H = Nothing", DisplayName = "a Class_Terminate, the last reference Set to Nothing")]
    public async Task WhateverRunsTheProgramsCodeInTheBlock_FindsTheArrayLocked(string before, string statement)
        => Assert.IsNotNull((await AssertAlikeAsync(Program(Calling(before, statement)), Growers, "10|0|0|6|"))["Block"].Body, "Block is compiled");

    // CallByName is the interpreter's: the object's own Class_Terminate runs after the block's procedure let go of the array.
    [TestMethod]
    public async Task AMemberCalledByItsNameInTheBlock_FindsTheArrayLocked()
        => Assert.IsNotNull((await AssertAlikeAsync(Program(Calling("Dim H As Ending ;; Set H = New Ending", "CallByName H, \"Grow\", 1")), Growers,
            "10|0|0|0|6|"))["Block"].Body, "Block is compiled");

    // an event raised in the block: its handler, in another class, resizes the array the source holds.
    [TestMethod]
    public async Task AnEventRaisedInTheBlock_FindsTheArrayLocked()
        => Assert.IsNotNull((await AssertAlikeAsync(Program([
            "Public Sub Main()",
            "    Dim K As New Sink",
            "    Set K.Of1 = New Source",
            "    K.Of1.Fire",
            "    Debug.Print Acc",
            "End Sub",
            "Public Sub TryGrow()", "End Sub",
            "Public Sub Note(ByVal V As Long)", "    Say V", "End Sub"]), Growers, "10|0|6|"))["Fire"].Body, "Fire is compiled");

    // a block left with no End With keeps the array locked until its procedure returned: for what the procedure runs after it, and for the Class_Terminate of
    // what the procedure lets go of as it returns.
    [TestMethod]
    [DataRow("Dim H As Ending ;; Set H = New Ending ;; With MR(I) ;; .X = 5 ;; If I = 1 Then Exit Sub ;; End With", "10|0|5|", DisplayName = "left by Exit Sub, an object let go of")]
    [DataRow("Dim V As Variant ;; Set V = New Ending ;; With MR(I) ;; .X = 5 ;; If I = 1 Then Exit Sub ;; End With", "10|0|5|",
        DisplayName = "left by Exit Sub, an object of a Variant let go of")]
    [DataRow("With New Ending ;; With MR(I) ;; .X = 5 ;; If I = 1 Then Exit Sub ;; End With ;; End With", "10|0|5|",
        DisplayName = "left by Exit Sub, the object of the outer block let go of")]
    [DataRow("For N = 1 To 2 ;; With MR(I) ;; .X = 5 ;; Exit For ;; End With ;; Next ;; TryGrow", "10|0|5|", DisplayName = "left by Exit For, then a call")]
    [DataRow("Dim V As Variant, C As New Collection ;; C.Add New Ending ;; For Each V In C ;; C.Remove 1 ;; For N = 1 To 2 ;; With MR(I) ;; .X = 5"
        + " ;; Exit For ;; End With ;; Next ;; N = 0 ;; Next ;; Say \"next\"", "10|next|0|5|",
        DisplayName = "left by Exit For, then a For Each's Next that lets go of an object")]
    public async Task ABlockLeftWithNoEndWith_LocksTheArrayUntilItsProcedureReturns(string body, string expected)
        => Assert.IsNotNull((await AssertAlikeAsync(Program([
            .. Calling("", "", called: "Leaving"),
            "Public Sub Leaving()",
            "    Dim I As Long, N As Long",
            "    I = 1",
            .. body.Split(";;").Select(line => "    " + line.Trim()),
            "End Sub"]), Growers, expected))["Leaving"].Body, "Leaving is compiled");

    // compiled code leaves the block unopened until a statement of it is the interpreter's (Array), which reads the element the With found, whatever the
    // block did to the subscript: also the outer of two blocks of one array.
    [TestMethod]
    public async Task ABlockAStatementTheInterpreterRunsReads_IsTheElementsItsWithFound()
        => await AssertCompiledAsync("7|5|", "Main",
            "Public Sub Main()",
            "    Dim I As Long",
            "    ReDim MR(2)",
            "    I = 1",
            "    With MR(I)",
            "        .X = 5",
            "        I = 2",
            "        With MR(I)",
            "            .X = 7",
            "            I = 0",
            "            Say Array(.X)(0)",
            "        End With",
            "        Say Array(.X)(0)",
            "    End With",
            "    Debug.Print Acc",
            "End Sub");

    // a block opened by a statement of the interpreter's and left by GoTo is entered again on another element: that element is the one the next such statement
    // reads, and the array is let go of at the End With, also of a pass in which no such statement ran.
    [TestMethod]
    public async Task ABlockLeftOpenByAJump_EnteredAgain_NamesTheNewElement_AndLetsGoOfTheArrayAtItsEndWith()
        => await AssertCompiledAsync("10|20|0|5|", "Main",
            "Public Sub Main()",
            "    ReDim MR(3)",
            "    Again",
            "    Debug.Print Acc",
            "End Sub",
            "Private Sub Again()",
            "    Dim I As Long",
            "    I = 1",
            "Back:",
            "    With MR(I)",
            "        .X = 10 * I",
            "        If I < 3 Then",
            "            Say Array(.X)(0)",
            "            I = I + 1",
            "            GoTo Back",
            "        End If",
            "    End With",
            "    Resize",
            "    Say UBound(MR)",
            "End Sub",
            "Private Sub Resize()",
            "    On Error Resume Next",
            "    ReDim MR(5)",
            "    Say Err.Number",
            "End Sub");

    // an extension's procedure called in the block, which can call the program back, finds the block open on the stack, whichever engine runs it.
    [TestMethod]
    [DataRow(VBExecutionEngine.Compiled)]
    [DataRow(VBExecutionEngine.Interpreter)]
    public async Task AnExtensionsProcedureCalledInTheBlock_FindsTheBlockOpen(VBExecutionEngine engine)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var probe = new ProbeLibrary();
        var open = new List<int>();
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([], Program(
            "Public Sub Main()",
            "    Dim I As Long",
            "    I = 1",
            "    Probe.CallBack",
            "    With M(I)",
            "        .X = 5",
            "        Probe.CallBack",
            "    End With",
            "    Probe.CallBack",
            "End Sub"), async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            probe.CalledBack = () => open.Add(provider.Session.CallStack.Frames.OfType<CallStackFrame>().Sum(frame
                => Enumerable.Range(0, 20).Count(offset => frame.TryGetBlockState(offset, out _))));
            Assert.AreEqual(ExecutionOutcome.Completed, (await runAgain()).Outcome);
        }, libraries: probe.Libraries, engine: engine);
        CollectionAssert.AreEqual(new[] { 0, 1, 0 }, open);
    }

    // a block nothing looks at is not opened, and its activation is given no frame: 10,000 of them allocate no more than a few do.
    [TestMethod]
    public async Task ABlockNothingLooksAt_AllocatesNothing()
    {
        CompiledExecutionTests.RequirePayloads();
        var marks = new List<long>(4);
        var probe = new ProbeLibrary { CalledBack = () => marks.Add(GC.GetAllocatedBytesForCurrentThread()) };
        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync([], Program(
            "Public Sub Main()",
            "    ReDim MR(1 To 3)",
            "    Passes",
            "    Passes",
            "End Sub",
            "Private Sub Passes()",
            "    Dim I As Long, K As Long",
            "    Probe.CallBack",
            "    For K = 1 To 10000",
            "        I = K Mod 3 + 1",
            "        With MR(I)",
            "            .X = .X + 1",
            "        End With",
            "    Next",
            "    Probe.CallBack",
            "End Sub"), (_, _, _) => Task.CompletedTask, libraries: probe.Libraries, engine: VBExecutionEngine.Compiled);

        Assert.HasCount(4, marks, "Passes ran to its end, twice");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsLessThan(4_000L, marks[3] - marks[2], "the bytes the second Passes allocated");
        }
    }
}
