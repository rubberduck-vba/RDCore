using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An object that only the statement using it holds - what a function or a property returned - is there for as long as its value is read: by the
/// <c>Select Case</c> statement itself, which reads it once, before the first <c>Case</c> (observed in Excel), and by the header of any other block. It is let
/// go of once.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.2.10 Select Case Statement")]
public sealed class SelectCaseHeldObjectTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Num", ClassModule("Num", "Public Held As Variant",
            "Public Property Get V() As Variant", "Attribute V.VB_UserMemId = 0", "    V = Held", "End Property",
            "Private Sub Class_Terminate()", "    Debug.Print \"terminated\"", "End Sub")),
        ("Maker", ClassModule("Maker",
            "Public Function Make(ByVal held As Variant) As Num", "    Set Make = New Num", "    Make.Held = held", "End Function",
            "Public Property Get Late() As Object", "    Set Late = Make(5)", "End Property")),
    ];

    private static Task<string[]> RunLinesAsync(VBExecutionEngine engine, params string[] lines)
        => RunAsync(Classes, StandardModule("Program",
        [
            "Private Function Make(ByVal held As Variant) As Num", "    Set Make = New Num", "    Make.Held = held", "End Function",
            "Private Function SwapObject(ByRef o As Object) As Long", "    Set o = Make(5)", "    SwapObject = 99", "End Function",
            "Private Function SwapNum(ByRef o As Num) As Long", "    Set o = Make(5)", "    SwapNum = 99", "End Function",
            "Public Sub Main()", "    Dim m As New Maker, i As Long, n As Long", .. lines, "End Sub",
        ]), engine);

    // observed in Excel: the object ends right after its value is read, before the first Case.
    [TestMethod]
    [DataRow("Make(5)", VBExecutionEngine.Interpreter)]
    [DataRow("Make(5)", VBExecutionEngine.Compiled)]
    [DataRow("m.Make(5)", VBExecutionEngine.Interpreter)]
    [DataRow("m.Make(5)", VBExecutionEngine.Compiled)]
    [DataRow("m.Late", VBExecutionEngine.Interpreter)]
    [DataRow("m.Late", VBExecutionEngine.Compiled)]
    public async Task ASelectorOnlyTheSelectCaseHolds_IsLetGoOfOnce_BeforeTheFirstCase(string selector, VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "terminated", "matched" }, await RunLinesAsync(engine,
            $"    Select Case {selector}",
            "    Case \"abc\", 1 To 3, Is > 9: Debug.Print \"wrong\"",
            "    Case 5: Debug.Print \"matched\"",
            "    Case Else: Debug.Print \"else\"",
            "    End Select"));

    [TestMethod]
    [DataRow("    Case Else: Debug.Print \"else\"", "terminated,else,terminated,else", VBExecutionEngine.Interpreter)]
    [DataRow("    Case Else: Debug.Print \"else\"", "terminated,else,terminated,else", VBExecutionEngine.Compiled)]
    [DataRow("", "terminated,terminated", VBExecutionEngine.Interpreter)]
    [DataRow("", "terminated,terminated", VBExecutionEngine.Compiled)]
    public async Task ASelectorNoCaseMatches_IsLetGoOfOnce_EachTimeTheSelectCaseRuns(string otherwise, string expected, VBExecutionEngine engine)
        => CollectionAssert.AreEqual(expected.Split(','), await RunLinesAsync(engine,
            "    For i = 1 To 2",
            "    Select Case Make(5)",
            "    Case 6: Debug.Print \"wrong\"",
            "    Case 7: Debug.Print \"wrong\"",
            otherwise,
            "    End Select",
            "    Next"));

    // no Case compares it: it is let go of before the statement after the block, not when the procedure returns.
    [TestMethod]
    [DataRow("    Case Else: Debug.Print \"else\"", "terminated,else", VBExecutionEngine.Interpreter)]
    [DataRow("    Case Else: Debug.Print \"else\"", "terminated,else", VBExecutionEngine.Compiled)]
    [DataRow("", "terminated", VBExecutionEngine.Interpreter)]
    [DataRow("", "terminated", VBExecutionEngine.Compiled)]
    public async Task ASelectorNoCaseCompares_IsLetGoOfBeforeTheStatementAfterTheBlock(string otherwise, string before, VBExecutionEngine engine)
    {
        var lines = await RunLinesAsync(engine, "    Select Case Make(5)", otherwise, "    End Select", "    Debug.Print \"after\"");

        Assert.AreEqual("after", lines[^1], string.Join(", ", lines));
        CollectionAssert.AreEqual(before.Split(','), lines[..^1]);
    }

    // each row is the block and what surrounds it, a statement between bars, how many objects it makes, and the line each is let go of before: the
    // statement after the block prints "after", the caller that handles an error "caught", and the caller of the procedure "returned". An error in the
    // value of a Case leaves the block without a match, and its object is let go of when the procedure returns at the latest.
    private static readonly (string Name, string Block, int Objects, string Before)[] Exits =
    [
        ("the end of a Case", "Select Case Make(5)|Case 5: i = 1|End Select|Debug.Print \"after\"", 1, "after"),
        ("Case Else, after a Case", "Select Case Make(5)|Case 6: i = 1|Case Else: i = 2|End Select|Debug.Print \"after\"", 1, "after"),
        ("no match", "Select Case Make(5)|Case 6: i = 1|End Select|Debug.Print \"after\"", 1, "after"),
        ("no Case", "Select Case Make(5)|End Select|Debug.Print \"after\"", 1, "after"),
        ("Exit Sub", "Select Case Make(5)|Case 5: Exit Sub|End Select", 1, "returned"),
        ("Exit For around it", "For i = 1 To 3|Select Case Make(5)|Case 5: Exit For|End Select|Next|Debug.Print \"after\"", 1, "after"),
        ("GoTo out of it", "Select Case Make(5)|Case 5: GoTo Done|End Select|Done:|Debug.Print \"after\"", 1, "after"),
        ("GoTo above it", "Again:|Select Case Make(5)|Case 5: i = i + 1: If i < 3 Then GoTo Again|End Select|Debug.Print \"after\"", 3, "after"),
        ("GoTo back into it", "Select Case Make(5)|Case 5|Inside:|i = i + 1|End Select|If i < 3 Then GoTo Inside|Debug.Print \"after\"", 1, "after"),
        ("a loop", "For i = 1 To 3|Select Case Make(i)|Case 1: n = 1|Case 2: n = 2|End Select|Next|Debug.Print \"after\"", 3, "after"),
        ("one in another", "Select Case Make(5)|Case 5|Select Case Make(6)|Case 7|Case 6: Exit Sub|End Select|End Select", 2, "returned"),
        ("an error in a Case, handled",
            "On Error GoTo Handler|Select Case Make(5)|Case 5: Err.Raise 5|End Select|Exit Sub|Handler:|Debug.Print \"after\"", 1, "after"),
        ("an error in a Case, Resume Next", "On Error Resume Next|Select Case Make(5)|Case 5: Err.Raise 5|End Select|Debug.Print \"after\"", 1, "after"),
        ("an error in a Case, the caller's", "Select Case Make(5)|Case 5: Err.Raise 5|End Select", 1, "caught"),
        ("an error in a Case value, handled",
            "On Error GoTo Handler|Select Case Make(5)|Case FailOnce(n): i = 1|End Select|Exit Sub|Handler:|i = 2", 1, "returned"),
        ("an error in a Case value, Resume",
            "On Error GoTo Handler|Select Case Make(5)|Case FailOnce(n): i = 1|Case 5: i = 2|End Select|Debug.Print \"after\"|Exit Sub|Handler:|Resume",
            1, "after"),
        ("an error in a Case value, Resume Next", "On Error Resume Next|Select Case Make(5)|Case FailOnce(n): i = 1|Case 5: i = 2|End Select", 1, "returned"),
        ("an error in a Case value, handled above it",
            "On Error GoTo Handler|Again:|Select Case Make(5)|Case FailOnce(n): i = 1|Case 5: i = 2|End Select|Debug.Print \"after\"|Exit Sub|" +
            "Handler:|Resume Again", 2, "after"),
        ("an error in a Case value, the caller's", "Select Case Make(5)|Case FailOnce(n): i = 1|End Select", 1, "caught"),
        ("a Case value that sets the variable",
            "Dim o As Object|Set o = Make(5)|Select Case o|Case SwapObject(o): i = 1|Case 5: i = 2|End Select", 2, "returned"),
    ];

    public static IEnumerable<object[]> ExitNames()
        => from exit in Exits
           from engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled }
           select new object[] { exit.Name, engine };

    [TestMethod]
    [DynamicData(nameof(ExitNames))]
    public async Task EachWayOutOfTheBlock_LetsGoOfTheSelectorOnce(string name, VBExecutionEngine engine)
    {
        var (_, block, objects, before) = Exits.Single(exit => exit.Name == name);
        var program = StandardModule("Program",
        [
            "Private Function Make(ByVal held As Variant) As Num", "    Set Make = New Num", "    Make.Held = held", "End Function",
            "Private Function SwapObject(ByRef o As Object) As Long", "    Set o = Make(5)", "    SwapObject = 99", "End Function",
            "Private Function FailOnce(ByRef calls As Long) As Long",
            "    calls = calls + 1", "    If calls = 1 Then Err.Raise 5", "    FailOnce = 99", "End Function",
            "Private Sub Leave()", "    Dim i As Long, n As Long", .. block.Split('|'), "End Sub",
            "Public Sub Main()", "    On Error Resume Next", "    Leave",
            "    If Err.Number <> 0 Then Debug.Print \"caught\"", "    Debug.Print \"returned\"", "End Sub",
        ]);

        var lines = await RunAsync(Classes, program, engine);

        var printed = string.Join(", ", lines);
        CollectionAssert.Contains(lines, before, printed);
        Assert.AreEqual(objects, lines.TakeWhile(line => line != before).Count(line => line == "terminated"), printed);
        Assert.AreEqual(objects, lines.Count(line => line == "terminated"), printed);
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ACaseThatLeavesTheLoop_LetsGoOfTheSelectorOnce(VBExecutionEngine engine)
        => CollectionAssert.AreEquivalent(new[] { "terminated", "1" }, await RunLinesAsync(engine,
            "    For i = 1 To 3",
            "    Select Case Make(5)",
            "    Case 5: Exit For",
            "    End Select",
            "    Next",
            "    Debug.Print i"));

    // the first object is let go of when the Case sets the variable, and the one it is set to when the procedure returns.
    [TestMethod]
    [DataRow("As Object", "SwapObject", VBExecutionEngine.Interpreter)]
    [DataRow("As Object", "SwapObject", VBExecutionEngine.Compiled)]
    [DataRow("As Num", "SwapNum", VBExecutionEngine.Interpreter)]
    [DataRow("As Num", "SwapNum", VBExecutionEngine.Compiled)]
    public async Task ACaseValueThatSetsTheSelectorsVariable_LetsGoOfBothObjects(string declared, string swap, VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "terminated", "matched", "terminated" }, await RunLinesAsync(engine,
            $"    Dim o {declared}",
            "    Set o = Make(5)",
            "    Select Case o",
            $"    Case {swap}(o): Debug.Print \"wrong\"",
            "    Case 5: Debug.Print \"matched\"",
            "    End Select"));

    // the other headers read the object in the statement that made it.
    [TestMethod]
    [DataRow("For i = 1 To Make(3): n = n + 1: Next", "3", VBExecutionEngine.Interpreter)]
    [DataRow("For i = 1 To Make(3): n = n + 1: Next", "3", VBExecutionEngine.Compiled)]
    [DataRow("Do While n < 2 And Make(1) = 1: n = n + 1: Loop", "2", VBExecutionEngine.Interpreter)]
    [DataRow("Do While n < 2 And Make(1) = 1: n = n + 1: Loop", "2", VBExecutionEngine.Compiled)]
    [DataRow("With Make(4): n = .Held: n = n + .V: End With", "8", VBExecutionEngine.Interpreter)]
    [DataRow("With Make(4): n = .Held: n = n + .V: End With", "8", VBExecutionEngine.Compiled)]
    public async Task AnObjectOnlyABlockHeaderHolds_IsReadByIt(string statement, string expected, VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { expected }, (await RunLinesAsync(engine, $"    {statement}", "    Debug.Print n"))
            .Where(line => line != "terminated").ToArray());
}
