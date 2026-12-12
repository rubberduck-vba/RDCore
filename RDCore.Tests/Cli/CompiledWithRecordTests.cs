using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL §5.4.2.21: a <c>With</c> block over a record variable, or a field of one, names that variable: a field read or written through the block is the
/// variable's field, where the variable is, for a local, a <c>ByRef</c> parameter and a module variable alike. A record let to the variable inside the
/// block leaves the block on the variable. A block entered without its <c>With</c> statement running has no record: a member read or written through it
/// raises error 91; so does a block whose <c>End With</c> ran, entered again by a jump, a handler or a <c>Return</c>, where Excel aborts the call with no
/// error a handler sees. Each program runs the same in both engines, and prints what Excel prints wherever Excel prints.
/// </summary>
[TestClass]
public sealed class CompiledWithRecordTests
{
    private static string Program(params string[] lines) => string.Join("\r\n", [
        "Private Type TP", "    X As Long", "    Y As Long", "End Type",
        "Private Type TQ", "    A As Long", "    P As TP", "    D As Long", "End Type",
        "Private Type TD", "    N As Long", "    Dyn() As Long", "End Type",
        "Private G As TP",
        "Private Acc As String",
        "Private Sub Say(ByVal V As Variant)", "    Acc = Acc & CStr(V) & \"|\"", "End Sub",
        .. lines]) + "\r\n";

    private static async Task AssertPrintsAsync(string expected, params string[] lines)
        => await AssertAlikeAsync(Program(lines), expected: expected);

    // the program run both ways, alike, printing expected; and procedure run in compiled code, which runs each of the lines named: the With statement, its
    // End With, and the statements that read or write a field through the block. The interpreter runs none of them alone.
    private static async Task AssertCompiledAsync(string expected, string procedure, string[] compiled, params string[] lines)
    {
        var program = Program(lines);
        var results = await AssertAlikeAsync(program, expected: expected);
        Assert.IsTrue(results.TryGetValue(procedure, out var result), $"{procedure} was not called");
        Assert.IsNotNull(result.Body, $"{procedure}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");

        var source = program.Split("\r\n");
        foreach (var line in compiled)
        {
            var at = Array.IndexOf(source, line);
            Assert.IsTrue(at >= 0, $"the program has no line '{line}'");
            var stepped = result.Stepped.Where(reason => reason.Location?.Range.Start.Line == at).Select(reason => $"{reason.Kind} {reason.Detail}");
            Assert.AreEqual(string.Empty, string.Join("; ", stepped), $"what of '{line.Trim()}' the interpreter runs alone");
        }
    }

    [TestMethod]
    public async Task AFieldOfALocalRecord_ReadAndWrittenThroughTheBlock_IsTheVariablesField()
        => await AssertCompiledAsync("1|3|", "Main", ["    With R", "        .X = 1", "        .Y = .X + 2", "    End With"],
            "Public Sub Main()",
            "    Dim R As TP",
            "    With R",
            "        .X = 1",
            "        .Y = .X + 2",
            "    End With",
            "    Say R.X",
            "    Say R.Y",
            "    Debug.Print Acc",
            "End Sub");

    [TestMethod]
    public async Task AFieldOfAByRefParameter_WrittenThroughTheBlock_IsTheCallersField()
        => await AssertCompiledAsync("6|2|", "Bump", ["    With Q", "        .X = .X + 5", "        .Y = .Y + 2", "    End With"],
            "Public Sub Main()",
            "    Dim R As TP",
            "    R.X = 1",
            "    Bump R",
            "    Say R.X",
            "    Say R.Y",
            "    Debug.Print Acc",
            "End Sub",
            "Private Sub Bump(ByRef Q As TP)",
            "    With Q",
            "        .X = .X + 5",
            "        .Y = .Y + 2",
            "    End With",
            "End Sub");

    [TestMethod]
    public async Task AFieldOfAModuleRecord_WrittenThroughTheBlock_IsTheModulesField()
        => await AssertCompiledAsync("7|", "Set7", ["    With G", "        .X = 7", "    End With"],
            "Public Sub Main()",
            "    Set7",
            "    Say G.X",
            "    Debug.Print Acc",
            "End Sub",
            "Private Sub Set7()",
            "    With G",
            "        .X = 7",
            "    End With",
            "End Sub");

    [TestMethod]
    public async Task AFieldOfARecordField_WrittenThroughTheBlock_IsTheFieldOfTheVariable()
        => await AssertCompiledAsync("0|4|5|0|", "Main", ["    With R.P", "        .X = 4", "        .Y = .X + 1", "    End With"],
            "Public Sub Main()",
            "    Dim R As TQ",
            "    With R.P",
            "        .X = 4",
            "        .Y = .X + 1",
            "    End With",
            "    Say R.A",
            "    Say R.P.X",
            "    Say R.P.Y",
            "    Say R.D",
            "    Debug.Print Acc",
            "End Sub");

    // Excel writes .Y through RtlMoveMemory after r = q in With r.P, and finds it in r: the block stays on r's field, which now holds q's.
    [TestMethod]
    public async Task ARecordLetToTheVariableInsideTheBlock_LeavesTheBlockOnTheVariable()
        => await AssertCompiledAsync("11|12|70|14|", "Main", ["    With R.P", "        .Y = 70", "    End With"],
            "Public Sub Main()",
            "    Dim R As TQ, Q As TQ",
            "    R.A = 1: R.P.X = 2: R.P.Y = 3: R.D = 4",
            "    Q.A = 11: Q.P.X = 12: Q.P.Y = 13: Q.D = 14",
            "    With R.P",
            "        R = Q",
            "        .Y = 70",
            "    End With",
            "    Say R.A",
            "    Say R.P.X",
            "    Say R.P.Y",
            "    Say R.D",
            "    Debug.Print Acc",
            "End Sub");

    [TestMethod]
    public async Task ForBoundsReadThroughTheBlock_AreTheVariablesFields()
        => await AssertCompiledAsync("2|3|4|9|", "Main", ["    With R", "        For I = .X To .Y", "    End With"],
            "Public Sub Main()",
            "    Dim R As TP, I As Long, S As Long",
            "    R.X = 2: R.Y = 4",
            "    With R",
            "        For I = .X To .Y",
            "            Say I",
            "            S = S + I",
            "        Next",
            "    End With",
            "    Say S",
            "    Debug.Print Acc",
            "End Sub");

    // the With statement goes past; its field is never read nor written.
    [TestMethod]
    public async Task ABlockJumpedIntoPastItsWithStatement_RaisesNinetyOneForAMember()
        => await AssertPrintsAsync("read91:-1|write91|after5|",
            "Public Sub Main()",
            "    Dim R As TP, V As Long",
            "    On Error Resume Next",
            "    R.X = 5",
            "    V = -1",
            "    GoTo Inside",
            "    With R",
            "        .X = 1",
            "Inside:",
            "        V = .X",
            "        Say \"read\" & Err.Number & \":\" & V",
            "        Err.Clear",
            "        .X = 2",
            "        Say \"write\" & Err.Number",
            "    End With",
            "    Say \"after\" & R.X",
            "    Debug.Print Acc",
            "End Sub");

    // Excel aborts the call on the second pass's .X = .X + 1, with no error any handler sees; RD-VBA raises 91, as for a block jumped into past its With
    // statement, and as Excel does for an object block jumped back into.
    [TestMethod]
    public async Task ABlockJumpedBackIntoPastItsEndWith_RaisesNinetyOneForAMember()
        => await AssertPrintsAsync("pass0:0|pass1:91|after1|",
            "Public Sub Main()",
            "    Dim R As TP, I As Long",
            "    On Error Resume Next",
            "    With R",
            "Inside:",
            "        .X = .X + 1",
            "        Say \"pass\" & I & \":\" & Err.Number",
            "        Err.Clear",
            "    End With",
            "    I = I + 1",
            "    If I < 2 Then GoTo Inside",
            "    Say \"after\" & R.X",
            "    Debug.Print Acc",
            "End Sub");

    [TestMethod]
    public async Task ABlockOnAByRefParameterJumpedInto_RaisesNinetyOne_AndLeavesTheCallersRecord()
        => await AssertPrintsAsync("byref91|after0|",
            "Public Sub Main()",
            "    Dim R As TP",
            "    Into R",
            "    Say \"after\" & R.X",
            "    Debug.Print Acc",
            "End Sub",
            "Private Sub Into(ByRef Q As TP)",
            "    On Error Resume Next",
            "    GoTo Inside",
            "    With Q",
            "Inside:",
            "        .X = 7",
            "        Say \"byref\" & Err.Number",
            "    End With",
            "End Sub");

    // the error after End With goes to the handler, inside the block: Excel aborts the call on its .X = 2, with no error any handler sees; RD-VBA raises
    // 91, which leaves the procedure, as its handler is running.
    [TestMethod]
    public async Task AHandlerInsideTheBlock_EnteredAfterItsEndWith_RaisesNinetyOneForAMember()
        => await AssertPrintsAsync("h5|main91|0|",
            "Public Sub Main()",
            "    Dim R As TP",
            "    On Error Resume Next",
            "    Say \"r\" & Handled(R)",
            "    Say \"main\" & Err.Number",
            "    Say R.X",
            "    Debug.Print Acc",
            "End Sub",
            "Private Function Handled(ByRef R As TP) As String",
            "    Dim Pass As Long",
            "    On Error GoTo H",
            "    With R",
            "        .X = 1",
            "        If Pass > 0 Then",
            "H:",
            "            Say \"h\" & Err.Number",
            "            .X = 2",
            "            Say \"w\" & Err.Number",
            "            Exit Function",
            "        End If",
            "    End With",
            "    R.X = 0",
            "    Pass = 1",
            "    Err.Raise 5",
            "End Function");

    // GoSub into the block, on through End With, and Return back into it: Excel aborts the call on .X = 1, with no error any handler sees; RD-VBA raises 91.
    [TestMethod]
    public async Task AReturnBackIntoTheBlock_AfterItsEndWithRan_RaisesNinetyOneForAMember()
        => await AssertPrintsAsync("s0:2|back91:0|s91:2|",
            "Public Sub Main()",
            "    Dim R As TP, Passes As Long",
            "    On Error Resume Next",
            "    With R",
            "        GoSub S",
            "        .X = 1",
            "        Say \"back\" & Err.Number & \":\" & R.X",
            "        Err.Clear",
            "S:",
            "        .Y = .Y + 2",
            "        Say \"s\" & Err.Number & \":\" & R.Y",
            "        Err.Clear",
            "    End With",
            "    Passes = Passes + 1",
            "    If Passes = 1 Then Return",
            "    Debug.Print Acc",
            "End Sub");

    [TestMethod]
    public async Task AReturnIntoTheBlock_WhileItIsOpen_StillNamesItsRecord()
        => await AssertPrintsAsync("s0|back0:1|",
            "Public Sub Main()",
            "    Dim R As TP",
            "    On Error Resume Next",
            "    With R",
            "        GoSub S",
            "        .X = 1",
            "        Say \"back\" & Err.Number & \":\" & R.X",
            "        Err.Clear",
            "    End With",
            "    Debug.Print Acc",
            "    Exit Sub",
            "S:",
            "    Say \"s\" & R.X",
            "    Return",
            "End Sub");

    // the handler opens and ends a block of its own on the same record; Resume Next lands inside the first block, whose With ran.
    [TestMethod]
    public async Task AResumeNextIntoTheBlock_FromAHandlerBeforeIt_StillNamesItsRecord()
        => await AssertPrintsAsync("h5|in0:4:3|",
            "Public Sub Main()",
            "    Dim R As TP",
            "    On Error GoTo H",
            "    GoTo Start",
            "H:",
            "    Say \"h\" & Err.Number",
            "    With R",
            "        .Y = 3",
            "    End With",
            "    Resume Next",
            "Start:",
            "    With R",
            "        Err.Raise 5",
            "        .X = 4",
            "        Say \"in\" & Err.Number & \":\" & R.X & \":\" & R.Y",
            "    End With",
            "    Debug.Print Acc",
            "End Sub");

    [TestMethod]
    public async Task ARecordLetToTheVariable_ReplacesAnArrayFieldReadThroughTheBlock()
        => await AssertCompiledAsync("2:95|96|", "Main", ["    With D", "    End With"],
            "Public Sub Main()",
            "    Dim D As TD, R As TD",
            "    ReDim D.Dyn(1): D.Dyn(1) = 5",
            "    ReDim R.Dyn(2): R.Dyn(1) = 95",
            "    With D",
            "        D = R",
            "        Say UBound(.Dyn) & \":\" & .Dyn(1)",
            "        .Dyn(1) = 96",
            "    End With",
            "    Say D.Dyn(1)",
            "    Debug.Print Acc",
            "End Sub");

    // the With statement ran: a handler's Resume Next goes back into the block, which still names the record.
    [TestMethod]
    public async Task ABlockResumedIntoFromAHandler_StillNamesItsRecord()
        => await AssertPrintsAsync("h5|in11|after11|",
            "Public Sub Main()",
            "    Dim R As TP",
            "    On Error GoTo H",
            "    With R",
            "        .X = 1",
            "        Err.Raise 5",
            "        .X = .X + 10",
            "        Say \"in\" & .X",
            "    End With",
            "    Say \"after\" & R.X",
            "    Debug.Print Acc",
            "    Exit Sub",
            "H:",
            "    Say \"h\" & Err.Number",
            "    Resume Next",
            "End Sub");
}
