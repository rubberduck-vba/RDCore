using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.4.2</strong> A <c>Resume</c> resumes the error an <c>On Error GoTo</c> handler is handling, and only that: an error
/// <c>On Error Resume Next</c> went on past was never handled, so a <c>Resume</c> finds no error to resume and raises 20, "Resume without error".
/// </summary>
/// <remarks>
/// The lines of the <c>GoSub</c> row are observed in VB6, native and p-code.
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

    // observed in VB6: the Resume Next after the GoSub returns has no error to resume (20), which On Error Resume Next goes on past.
    [TestMethod]
    public Task AResumeNext_AfterAGoSubWhoseErrorWasPassedOver_RaisesTwenty()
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
    // plain Resume prints the same lines as the other two forms.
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

    // the control: the error an On Error GoTo handler is handling is resumed.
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

    // Excel row D7 (64-bit, build 20625; vba-probe-desk-2026-12-09):
    // the Exit Sub that leaves a GoTo handler which ran On Error Resume Next clears Err, so the caller prints 0.
    // A pin: main already does this, so no red check can exist.
    [TestMethod]
    public Task ExitSubLeavingAGoToHandlerThatRanResumeNext_ClearsErrForTheCaller()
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
            "    On Error Resume Next",
            "    Inner",
            "    Debug.Print \"err \" & Err.Number",
            "End Sub");
}
