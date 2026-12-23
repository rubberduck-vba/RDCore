using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.5.1.2.7</strong> A <c>Long()</c> is let-assigned an array of an <c>Enum</c>, as MS-VBA assigns it (recorded in Excel).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.5.1.2.7 Let-coercion to and from non-Byte arrays")]
public sealed class EnumArrayLetTests
{
    private static string Program(params string[] body) => StandardModule("Program",
        ["Public Enum E", "    eA = 1", "    eB = 2", "End Enum", "Public Sub Main()", .. body, "End Sub"]);

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnArrayOfAnEnum_LetToALongArray_IsCopied(VBExecutionEngine engine)
    {
        var printed = await RunAsync([], Program(
            "Dim a() As E",
            "Dim b() As Long",
            "ReDim a(1) As E",
            "a(0) = eB",
            "b = a",
            "Debug.Print Err.Number",
            "Debug.Print UBound(b)",
            "Debug.Print b(0)",
            "b(0) = 7",
            "Debug.Print a(0)"), engine);

        CollectionAssert.AreEqual(new[] { "0", "1", "2", "2" }, printed, string.Join(" | ", printed));
    }

    [TestMethod]
    public async Task AnArrayOfAnEnum_LetToAnIntegerArray_IsATypeMismatch()
        => StringAssert.Contains(
            string.Join(" | ", await LoadErrorsAsync([], Program("Dim a(1) As E", "Dim b() As Integer", "b = a"))),
            "Type mismatch");
}
