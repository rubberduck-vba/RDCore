using RDCore.Tests.Cli;

namespace RDCore.Tests.Semantics.Flow;

/// <summary>
/// Whether a procedure leaves errors unhandled: the host states it of every procedure when it loads the code, a handler or not.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL 5.0.3 Semantic Analysis")]
public sealed class UnhandledErrorsAnalysisTests
{
    private static async Task<bool> FactAsync(string body)
    {
        var program = ModuleWorkspace.StandardModule(
            "Program", "Option Explicit",
            "Public Sub Work(Cancel As Integer, CloseMode As Integer, Ready As Boolean, a As Long, b As Long, v As Variant)", body, "End Sub",
            "Private Function Check() As Long", "End Function");

        var payload = await ModuleWorkspace.SemanticsAsync([], program);

        return payload.Modules.Single().Procedures.Single(procedure => procedure.Procedure.Fragment.EndsWith(".Work", StringComparison.Ordinal))
            .LeavesErrorsUnhandled;
    }

    [TestMethod]
    [DataRow("    Debug.Print 1", true, DisplayName = "no On Error")]
    [DataRow("    On Error Resume Next\r\n    Debug.Print 1", false, DisplayName = "On Error Resume Next")]
    public async Task TheFact_IsStatedOfAnyProcedure(string body, bool expected)
        => Assert.AreEqual(expected, await FactAsync(body));

    [TestMethod]
    [DataRow("    If CloseMode = 0 Then Cancel = True", DisplayName = "a comparison with a literal")]
    [DataRow("    If Ready Then Ready = False", DisplayName = "a Boolean variable")]
    [DataRow("    a = b", DisplayName = "a copy of a Long")]
    [DataRow("    If Not Ready And (a < b Or (a) <> -1) Then\r\n    ElseIf Ready Then\r\n    End If", DisplayName = "Not, And, Or, parentheses and ElseIf")]
    [DataRow("    Do While Not Ready\r\n    Loop\r\n    Do\r\n    Loop Until 0 = CloseMode", DisplayName = "loop conditions")]
    public async Task ASimpleConditionOrCopy_CannotFail(string body)
        => Assert.IsFalse(await FactAsync(body));

    [TestMethod]
    [DataRow("    If v = 0 Then Cancel = True", DisplayName = "a Variant in the condition")]
    [DataRow("    If Check() = 0 Then Cancel = True", DisplayName = "a call in the condition")]
    [DataRow("    a = b + 1", DisplayName = "arithmetic")]
    [DataRow("    Cancel = a", DisplayName = "a copy into a narrower type")]
    [DataRow("    If Ready And a Then Ready = False", DisplayName = "a number joined by And")]
    public async Task AnythingElse_IsTakenToFail(string body)
        => Assert.IsTrue(await FactAsync(body));
}
