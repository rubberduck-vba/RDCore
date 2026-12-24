using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An object that only the statement using it holds - what a function or a property returned - is there for as long as its value is read: by the
/// <c>Case</c> headers of a <c>Select Case</c>, which are statements of their own, and by the header of any other block. It is let go of once.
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

    // when the object is let go of is not known of MS-VBA: only that it was, once.
    [TestMethod]
    [DataRow("Make(5)", VBExecutionEngine.Interpreter)]
    [DataRow("Make(5)", VBExecutionEngine.Compiled)]
    [DataRow("m.Make(5)", VBExecutionEngine.Interpreter)]
    [DataRow("m.Make(5)", VBExecutionEngine.Compiled)]
    [DataRow("m.Late", VBExecutionEngine.Interpreter)]
    [DataRow("m.Late", VBExecutionEngine.Compiled)]
    public async Task ASelectorOnlyTheSelectCaseHolds_IsComparedWithEachCase_AndLetGoOfOnce(string selector, VBExecutionEngine engine)
        => CollectionAssert.AreEquivalent(new[] { "matched", "terminated" }, await RunLinesAsync(engine,
            $"    Select Case {selector}",
            "    Case \"abc\", 1 To 3, Is > 9: Debug.Print \"wrong\"",
            "    Case 5: Debug.Print \"matched\"",
            "    Case Else: Debug.Print \"else\"",
            "    End Select"));

    [TestMethod]
    [DataRow("    Case Else: Debug.Print \"else\"", "else,else,terminated,terminated", VBExecutionEngine.Interpreter)]
    [DataRow("    Case Else: Debug.Print \"else\"", "else,else,terminated,terminated", VBExecutionEngine.Compiled)]
    [DataRow("", "terminated,terminated", VBExecutionEngine.Interpreter)]
    [DataRow("", "terminated,terminated", VBExecutionEngine.Compiled)]
    public async Task ASelectorNoCaseMatches_IsLetGoOfOnce_EachTimeTheSelectCaseRuns(string otherwise, string expected, VBExecutionEngine engine)
        => CollectionAssert.AreEquivalent(expected.Split(','), await RunLinesAsync(engine,
            "    For i = 1 To 2",
            "    Select Case Make(5)",
            "    Case 6: Debug.Print \"wrong\"",
            "    Case 7: Debug.Print \"wrong\"",
            otherwise,
            "    End Select",
            "    Next"));

    // no Case compares it: it is let go of before the statement after the block, not when the procedure returns.
    [TestMethod]
    [DataRow("    Case Else: Debug.Print \"else\"", "else,terminated", VBExecutionEngine.Interpreter)]
    [DataRow("    Case Else: Debug.Print \"else\"", "else,terminated", VBExecutionEngine.Compiled)]
    [DataRow("", "terminated", VBExecutionEngine.Interpreter)]
    [DataRow("", "terminated", VBExecutionEngine.Compiled)]
    public async Task ASelectorNoCaseCompares_IsLetGoOfBeforeTheStatementAfterTheBlock(string otherwise, string before, VBExecutionEngine engine)
    {
        var lines = await RunLinesAsync(engine, "    Select Case Make(5)", otherwise, "    End Select", "    Debug.Print \"after\"");

        Assert.AreEqual("after", lines[^1], string.Join(", ", lines));
        CollectionAssert.AreEquivalent(before.Split(','), lines[..^1]);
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

    // the first object is let go of when the Select Case is over, and the one the variable is set to when the procedure returns.
    [TestMethod]
    [DataRow("As Object", "SwapObject", VBExecutionEngine.Interpreter)]
    [DataRow("As Object", "SwapObject", VBExecutionEngine.Compiled)]
    [DataRow("As Num", "SwapNum", VBExecutionEngine.Interpreter)]
    [DataRow("As Num", "SwapNum", VBExecutionEngine.Compiled)]
    public async Task ACaseValueThatSetsTheSelectorsVariable_LetsGoOfBothObjects(string declared, string swap, VBExecutionEngine engine)
        => CollectionAssert.AreEquivalent(new[] { "matched", "terminated", "terminated" }, await RunLinesAsync(engine,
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
