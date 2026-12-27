using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A block a <c>#If</c> branch splits is read from the lines that are live (<strong>MS-VBAL §3.4</strong>): conditional compilation is applied to the lines
/// before the syntax is read, so a block opened in one branch and closed after <c>#End If</c> is the block of the live lines, whichever the constants are.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 3.4 Conditional Compilation")]
public sealed class SplitBlockRunTests
{
    private static string Program(bool c, params string[] body)
        => string.Join("\r\n", ["Attribute VB_Name = \"Program\"", $"#Const C = {(c ? "True" : "False")}", "Public Sub Main()", .. body, "End Sub", ""]);

    private static async Task<ExecuteResult> RunAsync(bool c, params string[] body)
        => await ModuleWorkspace.RunWithSyntaxErrorsAsync(Program(c, body));

    private static void AssertRan(ExecuteResult result, params string[] printed)
    {
        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, $"{result.ErrorMessage} {string.Join("; ", result.Diagnostics ?? [])}");
        CollectionAssert.AreEqual(printed, result.Output.ToArray());
    }

    // the opener of the block is in a branch each; the live one's is the block.
    [TestMethod]
    [DataRow(true, new[] { "yes", "after" }, DisplayName = "the first branch is live: a = 1 holds")]
    [DataRow(false, new[] { "after" }, DisplayName = "the second branch is live: a = 2 does not hold")]
    public async Task ABlockIf_OpenedInEachBranch_IsTheLiveBranchs(bool c, string[] printed)
    {
        var result = await RunAsync(c,
            "    Dim a As Variant: a = 1",
            "#If C Then",
            "    If a = 1 Then",
            "#Else",
            "    If a = 2 Then",
            "#End If",
            "        Debug.Print \"yes\"",
            "    End If",
            "    Debug.Print \"after\"");

        AssertRan(result, printed);
    }

    [TestMethod]
    [DataRow(true, new[] { "one" }, DisplayName = "the first branch is live")]
    [DataRow(false, new[] { "two" }, DisplayName = "the second branch is live")]
    public async Task ASelectCase_OpenedInEachBranch_IsTheLiveBranchs(bool c, string[] printed)
    {
        var result = await RunAsync(c,
            "    Dim a As Long, b As Long: a = 1: b = 2",
            "#If C Then",
            "    Select Case a",
            "#Else",
            "    Select Case b",
            "#End If",
            "    Case 1: Debug.Print \"one\"",
            "    Case 2: Debug.Print \"two\"",
            "    End Select");

        AssertRan(result, printed);
    }

    [TestMethod]
    [DataRow(true, new[] { "x" }, DisplayName = "the first branch is live")]
    [DataRow(false, new[] { "y" }, DisplayName = "the second branch is live")]
    public async Task AWith_OpenedInEachBranch_IsTheLiveBranchs(bool c, string[] printed)
    {
        var result = await RunAsync(c,
            "    Dim x As New Collection, y As New Collection",
            "    x.Add \"x\": y.Add \"y\"",
            "#If C Then",
            "    With x",
            "#Else",
            "    With y",
            "#End If",
            "        Debug.Print .Item(1)",
            "    End With");

        AssertRan(result, printed);
    }

    // the closer is written once in each branch, and the one that is not live is no line: the block is closed by the live one, and the lines after it run.
    [TestMethod]
    [DataRow(true, DisplayName = "the first closer is live")]
    [DataRow(false, DisplayName = "the second closer is live")]
    public async Task ABlockIf_WhoseEndIfIsWrittenInEachBranch_IsClosedByTheLiveOne_AndTheLinesAfterItRun(bool c)
    {
        var result = await RunAsync(c,
            "    Dim x As Boolean: x = True",
            "    If x Then",
            "        Debug.Print \"in\"",
            "#If C Then",
            "    End If",
            "#Else",
            "    End If",
            "#End If",
            "    Debug.Print \"after\"");

        AssertRan(result, "in", "after");
    }

    [TestMethod]
    [DataRow("For i = 1 To 1", "Next", DisplayName = "a For and its Next")]
    [DataRow("Do", "Loop While False", DisplayName = "a Do and its Loop")]
    [DataRow("With New Collection", "End With", DisplayName = "a With and its End With")]
    public async Task AnyBlockWhoseEndIsWrittenInEachBranch_IsClosedByTheLiveOne(string opener, string closer)
    {
        var result = await RunAsync(true,
            "    Dim i As Long",
            "    " + opener,
            "        Debug.Print \"in\"",
            "#If C Then",
            "    " + closer,
            "#Else",
            "    " + closer,
            "#End If",
            "    Debug.Print \"after\"");

        AssertRan(result, "in", "after");
    }

    // a lone End If in live lines is MS-VBA's error, at the End If, as in a module with no branch at all; the split block elsewhere does not change it.
    [TestMethod]
    [DataRow("End If", "End If without block If", DisplayName = "End If")]
    [DataRow("Next", "Next without For", DisplayName = "Next")]
    [DataRow("Loop", "Loop without Do", DisplayName = "Loop")]
    [DataRow("End With", "End With without With", DisplayName = "End With")]
    public async Task ALoneCloser_InAModuleThatTakesTheLiveLines_IsMSVBAsError(string closer, string description)
    {
        var result = await RunAsync(true,
            "    Dim a As Variant",
            "#If C Then",
            "    If a Then",
            "#Else",
            "    If a Then",
            "#End If",
            "    End If",
            "    " + closer);

        Assert.AreEqual(ExecutionOutcome.SyntaxError, result.Outcome, result.ErrorMessage);
        Assert.IsTrue(result.Diagnostics!.Any(error => error.StartsWith(description, StringComparison.Ordinal)), string.Join("; ", result.Diagnostics!));
    }

    // the directives' own errors stay (MS-VBA refuses a stray #End If): a legal split block plus one elsewhere is refused by the directive, not by the block.
    [TestMethod]
    public async Task ALegalSplitBlock_WithAStrayEndIfDirective_IsRefusedWithTheDirectivesError()
    {
        var result = await RunAsync(true,
            "    Dim a As Variant: a = 1",
            "#If C Then",
            "    If a = 1 Then",
            "#Else",
            "    If a = 2 Then",
            "#End If",
            "        Debug.Print \"yes\"",
            "    End If",
            "#End If");

        Assert.AreEqual(ExecutionOutcome.SyntaxError, result.Outcome, result.ErrorMessage);
        Assert.IsFalse(result.Output.Any(), "nothing ran");
        Assert.IsFalse(
            result.Diagnostics!.Any(error => error.StartsWith("End If without block If", StringComparison.Ordinal)), string.Join("; ", result.Diagnostics!));
    }

    // a real syntax error of a split block's member is its own, said once; the block's is not said in its place.
    [TestMethod]
    public async Task ASplitBlocksMemberWithARealSyntaxError_IsRefusedWithThatError()
    {
        var result = await RunAsync(true,
            "    Dim a As Variant",
            "#If C Then",
            "    If a Then",
            "#Else",
            "    If a Then",
            "#End If",
            "    End If",
            "    a = = 1");

        Assert.AreEqual(ExecutionOutcome.SyntaxError, result.Outcome, result.ErrorMessage);
        Assert.IsFalse(
            result.Diagnostics!.Any(error => error.StartsWith("End If without block If", StringComparison.Ordinal)), string.Join("; ", result.Diagnostics!));
    }

    // a dead unbalanced End If is no line, and a live Next closes no For: MS-VBA's error at the Next. Without any split block elsewhere nothing changes.
    [TestMethod]
    public async Task ADeadUnbalancedEndIf_IsNoLine_AndALiveNextWithoutAFor_IsRefusedAtTheNext()
    {
        var result = await RunAsync(false,
            "#If C Then",
            "    End If",
            "#End If",
            "    Next");

        Assert.AreEqual(ExecutionOutcome.SyntaxError, result.Outcome, result.ErrorMessage);
        Assert.IsTrue(
            result.Diagnostics!.Any(error => error.StartsWith("Next without For", StringComparison.Ordinal)), string.Join("; ", result.Diagnostics!));
        Assert.IsFalse(
            result.Diagnostics!.Any(error => error.StartsWith("End If without block If", StringComparison.Ordinal)), string.Join("; ", result.Diagnostics!));
    }

    // a continued statement of the dead branch is blanked with its lines, which keep their places: the lines after them are not joined to one another.
    [TestMethod]
    public async Task AContinuedStatementOfTheDeadBranch_IsBlankedWithItsLines()
    {
        var result = await RunAsync(false,
            "    Dim a As Variant: a = 1",
            "#If C Then",
            "    If a = 1 Then",
            "    Debug.Print \"dead\" & _",
            "        \"more\"",
            "#Else",
            "    If a = 1 Then",
            "#End If",
            "        Debug.Print \"yes\"",
            "    End If");

        AssertRan(result, "yes");
    }

    // positions after the blanked lines do not move, with a carriage return alone as the line end, and with U+2028 in a dead branch.
    [TestMethod]
    [DataRow("\r", DisplayName = "a carriage return alone ends the lines")]
    [DataRow("\r\n", DisplayName = "a carriage return and a line feed")]
    public async Task APositionAfterABlankedLine_IsWhereTheTextWritesIt(string newLine)
    {
        var program = string.Join(newLine,
            "Attribute VB_Name = \"Program\"", "#Const C = False", "Public Sub Main()", "    Dim a As Variant: a = 1",
            "#If C Then", "    If a = 1 Then", "#Else", "    If a = 1 Then", "#End If", "        Debug.Print \"yes\"", "    End If", "End Sub", "");

        var result = await ModuleWorkspace.RunWithSyntaxErrorsAsync(program);

        AssertRan(result, "yes");
    }

    [TestMethod]
    public async Task ASelectWithNoCase_InADeadBranch_StopsNothing()
        => AssertRan(await RunAsync(false, "#If C Then", "    Select x", "#End If", "    Debug.Print \"after\""), "after");

    [TestMethod]
    public async Task AU2028InADeadBranch_MovesNoPositionAfterIt()
    {
        var result = await RunAsync(false,
            "    Dim a As Variant: a = 1",
            "#If C Then",
            "    Debug.Print \"a" + (char)0x2028 + "b\"",
            "    If a = 1 Then",
            "#Else",
            "    If a = 1 Then",
            "#End If",
            "        Debug.Print \"yes\"",
            "    End If");

        AssertRan(result, "yes");
    }
}
