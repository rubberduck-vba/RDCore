using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>String</c> variable read by compiled code (<c>Len</c>, <c>InStr</c>, <c>Mid$</c> statement, <c>&amp;</c>): the text its cell holds, read where each
/// statement needs it, the cell found again after the interpreter ran an instruction. A program runs as it does in the interpreter.
/// </summary>
[TestClass]
public sealed class CompiledStringReadTests
{
    // each read is of the String as it is then: before and after a Mid statement, after an instruction only the interpreter runs (StrPtr, which leaves
    // the cell to be found again) that appends to it, after an append, after a callee assigned the parameter by reference, and of vbNullString.
    [TestMethod]
    public async Task AStringVariableRead_IsTheTextItsCellHoldsThen()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Reads()",
            "End Sub",
            "Private Function Reads() As String",
            "    Dim S As String, N As String, R As String",
            "    S = \"abcdef\"",
            "    R = Len(S) & \",\" & InStr(S, \"d\")",
            "    Mid$(S, 2, 1) = \"Z\"",
            "    R = R & \";\" & InStr(S, \"Z\") & \",\" & Len(S)",
            "    If StrPtr(S) <> 0 Then S = S & \"gh\"",
            "    R = R & \";\" & Len(S) & \",\" & InStr(S, \"gh\")",
            "    S = S & \"!\"",
            "    R = R & \";\" & Len(S)",
            "    Reassign S",
            "    R = R & \";\" & Len(S) & \",\" & InStr(S, \"new\")",
            "    R = R & \";\" & Len(N) & \",\" & Len(vbNullString)",
            "    Reads = R",
            "End Function",
            "Private Sub Reassign(ByRef T As String)",
            "    T = \"a new string\"",
            "End Sub"), expected: "6,4;2,6;8,7;9;12,3;0,0");

        Assert.IsNotNull(compiled["Reads"].Body, string.Join("; ", compiled["Reads"].Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
    }
}
