using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.5.1.2.7</strong> An array of an <c>Enum</c> and a <c>Long()</c> are let-assigned to each other, and so are the arrays of two <c>Enum</c>s,
/// as MS-VBA assigns them (recorded in Excel).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.5.1.2.7 Let-coercion to and from non-Byte arrays")]
public sealed class EnumArrayLetTests
{
    private static string Program(string body) => StandardModule("Program",
        ["Public Enum E", "    eA = 1", "    eB = 2", "End Enum", "Public Enum F", "    fA = 1", "End Enum",
         "Private Function Make() As E()", "    Dim r() As E", "    ReDim r(1)", "    r(0) = 7", "    Make = r", "End Function",
         "Public Sub Main()", .. body.Split(";;"), "End Sub"]);

    [TestMethod]
    [DataRow("Dim a() As E, b() As Long ;; ReDim a(1) ;; a(0) = 7 ;; b = a ;; Debug.Print b(0) ;; b(0) = 3 ;; Debug.Print a(0)", "7 7",
        DisplayName = "an Enum() to a Long(), a copy")]
    [DataRow("Dim a() As Long, b() As E ;; ReDim a(1) ;; a(0) = 7 ;; b = a ;; Debug.Print b(0)", "7", DisplayName = "a Long() to an Enum()")]
    [DataRow("Dim a() As E, b() As F ;; ReDim a(1) ;; a(0) = 7 ;; b = a ;; Debug.Print b(0)", "7", DisplayName = "an Enum() to another Enum()")]
    [DataRow("Dim a() As E, b() As Long, v As Variant ;; ReDim a(1) ;; a(0) = 7 ;; v = a ;; b = v ;; Debug.Print b(0)", "7",
        DisplayName = "a Variant holding an Enum() to a Long()")]
    [DataRow("Dim b() As Long, c() As E, v As Variant ;; ReDim b(1) ;; b(0) = 7 ;; v = b ;; c = v ;; Debug.Print c(0)", "7",
        DisplayName = "a Variant holding a Long() to an Enum()")]
    [DataRow("Dim b() As Long ;; b = Make() ;; Debug.Print b(0)", "7", DisplayName = "a function's Enum() to a Long()")]
    public async Task AnArrayOfAnEnumOrLong_LetToAnother_IsCopied(string body, string expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([], Program(body), engine);

            Assert.AreEqual(expected, string.Join(" ", printed), engine.ToString());
        }
    }

    [TestMethod]
    public async Task AnArrayOfAnEnum_LetToAnIntegerArray_IsATypeMismatch()
        => StringAssert.Contains(
            string.Join(" | ", await LoadErrorsAsync([], Program("Dim a(1) As E, b() As Integer ;; b = a"))),
            "Type mismatch");
}
