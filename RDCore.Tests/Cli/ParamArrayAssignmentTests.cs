namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.3.1.5</strong> A param array is a resizable array of <c>Variant</c>: another array is let-assigned to it (<strong>MS-VBAL
/// §5.5.1.2.7</strong>), and a copy of it is a resizable <c>Variant()</c>.
/// </summary>
/// <remarks>
/// Each expected outcome is what MS-VBA printed for the same code, in Excel (64-bit, en-US): oracle paramarray-resizable, the row each case names.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.5 Parameter Lists")]
public sealed class ParamArrayAssignmentTests
{
    // Collect's statements, given the arguments of the call Main makes; what Collect prints is the output.
    private static async Task<string> RunAsync(string body, string arguments)
    {
        var program = string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Private Sub Collect(ParamArray p() As Variant)",
            "    Dim v As Variant",
            "    " + string.Join("\r\n    ", body.Split(" ;; ")),
            "End Sub",
            "Public Sub Main()",
            "    Collect " + arguments,
            "End Sub",
            string.Empty);

        return (await ModuleWorkspace.RunAsync([], program)).Last();
    }

    [TestMethod]
    [DataRow("p = Array(9) ;; Debug.Print UBound(p) & \"|\" & p(0)", "1, 2", "0|9",
        DisplayName = "Excel: oracle paramarray-resizable P1: assigned an array, it is that array")]
    [DataRow("p = Array(7, 8) ;; Debug.Print UBound(p) & \"|\" & p(1)", "", "1|8",
        DisplayName = "assigned an array when given nothing, it is that array")]
    [DataRow("p(0) = 5 ;; Debug.Print p(0) & \"|\" & p(1)", "1, 2", "5|2",
        DisplayName = "Excel: oracle paramarray-resizable P5: an element is written in place")]
    [DataRow("Debug.Print UBound(p) & \"|\" & IsMissing(p)", "", "-1|True",
        DisplayName = "Excel: oracle paramarray-resizable P6a: given nothing, it has no elements and is missing")]
    [DataRow("v = p ;; ReDim Preserve v(3) ;; Debug.Print TypeName(v) & \"|\" & UBound(v) & \"|\" & v(1)", "1, 2", "Variant()|3|2",
        DisplayName = "Excel: oracle paramarray-resizable P8: a copy is a resizable array")]
    public async Task AParamArray_IsAResizableArrayOfVariant(string body, string arguments, string expected)
        => Assert.AreEqual(expected, await RunAsync(body, arguments));
}
