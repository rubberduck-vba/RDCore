using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.5.1.2.7</strong> An array of an <c>Enum</c> and a <c>Long()</c> are let-assigned to each other, and so are the arrays of two <c>Enum</c>s,
/// as MS-VBA assigns them; an array parameter given one follows <strong>§5.3.1.11</strong>, a <c>Property Let</c>'s too (recorded in Excel).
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
    public async Task AnEnumArray_GivenLateBoundToAByRefLongArray_IsTheArrayItself()
    {
        var filler = ClassModule("Filler", "Public Sub Fill(ByRef v() As Long)", "    v(0) = 9", "End Sub");
        var program = Program("Dim a() As E, o As Object ;; ReDim a(1) ;; a(0) = 7 ;; Set o = New Filler ;; o.Fill a ;; Debug.Print a(0)");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([("Filler", filler)], program, engine);

            Assert.AreEqual("9", string.Join(" ", printed), engine.ToString());
        }
    }

    [TestMethod]
    public async Task AnEnumArray_GivenToAPropertyLetOfALongArray_IsACompileError()
        => StringAssert.Contains(
            string.Join(" | ", await LoadErrorsAsync([], StandardModule("Program",
                "Public Enum E", "    eA = 1", "End Enum",
                "Private Property Let Take(ByRef v() As Long)", "End Property",
                "Public Sub Main()", "    Dim a() As E", "    Take = a", "End Sub"))),
            "Type mismatch: array or user-defined type expected");

    // not recorded in Excel: a parameter is not given what would have to be copied into another Enum's array.
    [TestMethod]
    [DataRow("Take = a", DisplayName = "to a Property Let")]
    [DataRow("Takes Make()", DisplayName = "a function's result")]
    public async Task AnEnumArray_GivenToAParameterOfAnotherEnumsArray_IsACompileError(string statement)
        => StringAssert.Contains(
            string.Join(" | ", await LoadErrorsAsync([], StandardModule("Program",
                "Public Enum E", "    eA = 1", "End Enum", "Public Enum F", "    fA = 1", "End Enum",
                "Private Function Make() As E()", "End Function",
                "Private Property Let Take(ByRef v() As F)", "End Property",
                "Private Sub Takes(ByRef v() As F)", "End Sub",
                "Public Sub Main()", "    Dim a() As E", "    " + statement, "End Sub"))),
            "Type mismatch");

    // not recorded in Excel.
    [TestMethod]
    public async Task AVariantHoldingAnEnumArray_GivenLateBoundToAnotherEnumsArray_IsATypeMismatch()
    {
        var filler = ClassModule("Filler", "Public Enum G", "    gA = 1", "End Enum", "Public Sub Fill(ByRef v() As G)", "End Sub");
        var program = Program("Dim a() As E, v As Variant, o As Object ;; ReDim a(1) ;; v = a ;; Set o = New Filler ;; "
            + "On Error Resume Next ;; o.Fill v ;; Debug.Print Err.Number");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunAsync([("Filler", filler)], program, engine);

            Assert.AreEqual("13", string.Join(" ", printed), engine.ToString());
        }
    }

    [TestMethod]
    public async Task AnArrayOfAnEnum_LetToAnIntegerArray_IsATypeMismatch()
        => StringAssert.Contains(
            string.Join(" | ", await LoadErrorsAsync([], Program("Dim a(1) As E, b() As Integer ;; b = a"))),
            "Type mismatch");
}
