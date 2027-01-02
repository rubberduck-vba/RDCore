using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>Err.Clear</c> (MS-VBAL §6.1.3.2.1.1) in compiled code: the session's error object cleared where the session holds it, as its own member clears it. A
/// program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledErrClearTests
{
    private static string Program(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // the statement is compiled code's, however it is written, and the next error is caught as the first was. The recoveries are the two errors.
    [TestMethod]
    [DataRow("Err.Clear", DisplayName = "Err.Clear")]
    [DataRow("Call Err.Clear", DisplayName = "Call")]
    [DataRow("VBA.Err.Clear", DisplayName = "qualified")]
    public async Task ErrClear_IsCompiledCodes(string statement)
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Cleared()",
            "End Sub",
            "Private Function Cleared() As Long",
            "    Dim I As Long, X As Long",
            "    On Error Resume Next",
            "    For I = 0 To 3",
            "        X = 10 \\ (I Mod 2)",
            "        If Err.Number = 11 Then Cleared = Cleared + 1",
            $"        {statement}",
            "        If Err.Number <> 0 Then Cleared = Cleared + 100",
            "    Next",
            "End Function"), "Cleared", recoveries: 2, expected: "| 2 |");
        Assert.IsEmpty(result.Stepped.Concat(result.SupportCalls), "the interpreter runs a statement");
    }

    // the clear is alone in its procedure, all of it compiled code's. A procedure that clears nothing leaves the error as it is.
    [TestMethod]
    [DataRow("Err.Clear", "(00)", DisplayName = "cleared")]
    [DataRow("", "(513MineBadhelp7)", DisplayName = "left")]
    public async Task ErrClear_ClearsEveryPropertyOfTheError(string statement, string expected)
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    On Error Resume Next",
            "    Err.Raise 513, \"Mine\", \"Bad\", \"help\", 7",
            "    Tidy",
            "    Debug.Print \"(\" & Err.Number & Err.Source & Err.Description & Err.HelpFile & Err.HelpContext & \")\"",
            "End Sub",
            "Private Sub Tidy()",
            $"    {statement}",
            "End Sub"), "Tidy", recoveries: 0, expected: expected);
        Assert.IsEmpty(result.Stepped.Concat(result.SupportCalls), "the interpreter runs a statement");
    }

    // in a procedure a handler calls, the session's error is the one cleared, and the handler goes on handling.
    [TestMethod]
    public async Task ErrClear_InAProcedureAHandlerCalls_LeavesTheHandlerToResume()
    {
        var result = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Ratio(0)",
            "End Sub",
            "Private Sub Tidy()",
            "    Err.Clear",
            "End Sub",
            "Private Function Ratio(ByVal B As Long) As Long",
            "    On Error GoTo Failed",
            "    Ratio = 12 \\ B",
            "    Exit Function",
            "Failed:",
            "    Tidy",
            "    B = 4 + Err.Number",
            "    Resume",
            "End Function"), "Tidy", recoveries: 0, expected: "| 3 |");
        Assert.IsEmpty(result.Stepped.Concat(result.SupportCalls), "the interpreter runs a statement");
    }

    // in a handler, the handler goes on handling: Resume resumes at the statement that raised the error (MS-VBAL §5.4.4.2). The Resume is the
    // interpreter's always, and no reason is given for it: what is asserted is the rest.
    [TestMethod]
    public async Task ErrClear_InAHandler_LeavesTheHandlerToResume()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Ratio(0)",
            "End Sub",
            "Private Function Ratio(ByVal B As Long) As Long",
            "    On Error GoTo Failed",
            "    Ratio = 12 \\ B",
            "    Exit Function",
            "Failed:",
            "    Err.Clear",
            "    B = 4 + Err.Number",
            "    Resume",
            "End Function"), expected: "| 3 |");
        var ratio = compiled["Ratio"];
        Assert.IsNotNull(ratio.Body, "Ratio is not compiled");
        Assert.IsEmpty(ratio.Stepped.Concat(ratio.SupportCalls), "the interpreter runs more than the Resume");
    }

    // a function of the workspace named Err, whose object has a Clear of its own.
    [TestMethod]
    public async Task ClearOfAnErrOfTheWorkspace_IsItsOwn()
        => await AssertAlikeAsync(Program(
            "Public Function Err() As Cleaner",
            "    Set Err = New Cleaner",
            "End Function",
            "Public Sub Main()",
            "    On Error Resume Next",
            "    VBA.Err.Raise 5",
            "    Err.Clear",
            "    Debug.Print VBA.Err.Number",
            "End Sub"),
            [("Cleaner", ModuleWorkspace.ClassModule("Cleaner", "Public Sub Clear()", "    Debug.Print \"mine\"", "End Sub"))],
            expected: "mine ; 5");
}
