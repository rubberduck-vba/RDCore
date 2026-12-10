using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.4.2</strong> A <c>Resume</c> resumes the error an <c>On Error GoTo</c> handler is handling, and only that: an error
/// <c>On Error Resume Next</c> went on past was never handled, so a <c>Resume</c> finds no error to resume and raises 20, "Resume without error".
/// </summary>
/// <remarks>
/// The lines of the <c>GoSub</c> row are what vb6.exe printed for the same code, native and p-code (HexIDE's desk, 2026-12-09).
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.4.4.2 Resume Statement")]
public sealed class ResumeAfterResumeNextTests
{
    private static async Task AssertInBothEnginesAsync(string expected, params string[] lines)
    {
        var program = string.Join("\r\n", lines) + "\r\n";
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var output = await RunAsync([], program, engine);
            Assert.AreEqual(expected, string.Join(" | ", output), engine.ToString());
        }
    }

    // vb6.exe: the Resume Next after the GoSub returns has no error to resume (20), which On Error Resume Next goes on past.
    [TestMethod]
    public Task AResumeNext_AfterAGoSubWhoseErrorWasWentOnPast_RaisesTwenty()
        => AssertInBothEnginesAsync("A after 5 | back 5 | after 20 | caller 20",
            "Sub Q2()",
            "    On Error Resume Next",
            "    GoSub A",
            "    Debug.Print \"back \" & Err.Number",
            "    Resume Next",
            "    Debug.Print \"after \" & Err.Number",
            "    Exit Sub",
            "A:",
            "    Err.Raise 5",
            "    Debug.Print \"A after \" & Err.Number",
            "    Return",
            "End Sub",
            "Sub Caller()",
            "    On Error Resume Next",
            "    Q2",
            "    If Err.Number <> 0 Then Debug.Print \"caller \" & Err.Number",
            "End Sub",
            "Public Sub Main()",
            "    Caller",
            "End Sub");

    [TestMethod]
    [DataRow("Resume Next", "a 5 | b 20 | done", DisplayName = "Resume Next")]
    // plain Resume: main already printed these lines too (a pin; it was not traced why), the fix keeps them.
    [DataRow("Resume", "a 5 | b 20 | done", DisplayName = "Resume")]
    [DataRow("Resume Done", "a 5 | b 20 | done", DisplayName = "Resume <label>")]
    public Task AResume_AfterAnErrorWentOnPast_RaisesTwenty(string resume, string expected)
        => AssertInBothEnginesAsync(expected,
            "Public Sub Main()",
            "    On Error Resume Next",
            "    Err.Raise 5",
            "    Debug.Print \"a \" & Err.Number",
            "    " + resume,
            "    Debug.Print \"b \" & Err.Number",
            "Done:",
            "    If Err.Number = 20 Then Debug.Print \"done\"",
            "End Sub");

    // the control: the error an On Error GoTo handler is handling is resumed, as before.
    [TestMethod]
    public Task AResumeNext_InAnOnErrorGoToHandler_Resumes()
        => AssertInBothEnginesAsync("h 5 | after",
            "Public Sub Main()",
            "    On Error GoTo H",
            "    Err.Raise 5",
            "    Debug.Print \"after\"",
            "    Exit Sub",
            "H:",
            "    Debug.Print \"h \" & Err.Number",
            "    Resume Next",
            "End Sub");

    // pins today's behaviour (main prints 0 too), no Excel row yet: an Exit Sub in a handler that ran On Error Resume Next clears Err for the caller.
    [TestMethod]
    public Task PinsTodaysBehaviour_ExitSubInAHandlerThatRanOnErrorResumeNext_ClearsErr()
        => AssertInBothEnginesAsync("err 0",
            "Private Sub Inner()",
            "    On Error GoTo H",
            "    Err.Raise 5",
            "    Exit Sub",
            "H:",
            "    On Error Resume Next",
            "    Exit Sub",
            "End Sub",
            "Public Sub Main()",
            "    Inner",
            "    Debug.Print \"err \" & Err.Number",
            "End Sub");
}
