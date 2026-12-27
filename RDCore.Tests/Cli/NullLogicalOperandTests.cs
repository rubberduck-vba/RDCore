using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>Or</c> and <c>Imp</c> beside a <c>Null</c> give <c>Null</c> when no bit of the result is set (<strong>RD-VBAL §5.6.9.8</strong>), as MS-VBA does:
/// Excel 16.0.20625 is where every expected value here comes from.
/// </summary>
/// <remarks>
/// <c>S</c> shows a value as its type and what it holds, and <c>N</c> for a <c>Null</c>.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.6.9.8 Logical Operators")]
public sealed class NullLogicalOperandTests
{
    private const string Show =
        "Private Function S(ByVal v As Variant) As String\r\n" +
        "    If IsNull(v) Then S = \"N\" Else S = TypeName(v) & \":\" & v\r\n" +
        "End Function\r\n";

    private static async Task AssertInBothEnginesAsync(string body, string expected)
    {
        var program = "Attribute VB_Name = \"Program\"\r\n" + Show + "Public Sub Main()\r\n" +
            string.Join("\r\n", body.Split(";;").Select(line => "    " + line.Trim())) + "\r\nEnd Sub\r\n";

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var output = await RunAsync([], program, engine);
            Assert.AreEqual(expected, string.Join(" | ", output), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow("False", DisplayName = "Boolean")]
    [DataRow("CByte(0)", DisplayName = "Byte")]
    [DataRow("0", DisplayName = "Integer")]
    [DataRow("CLng(0)", DisplayName = "Long")]
    [DataRow("CLngLng(0)", DisplayName = "LongLong")]
    [DataRow("Empty", DisplayName = "Empty")]
    public Task Or_OfZeroAndNull_IsNull(string zero)
        => AssertInBothEnginesAsync(
            $"Debug.Print S({zero} Or Null) & \" \" & S(Null Or {zero}) ;; " +
            $"Dim v As Variant ;; v = Null ;; Debug.Print S({zero} Or v) & \" \" & S(v Or {zero})",
            "N N | N N");

    [TestMethod]
    [DataRow("CSng(0)", "N", "Long:-1", DisplayName = "Single 0")]
    [DataRow("CCur(0)", "N", "Long:-1", DisplayName = "Currency 0")]
    [DataRow("CDec(0)", "N", "Long:-1", DisplayName = "Decimal 0")]
    [DataRow("\"0\"", "N", "Long:-1", DisplayName = "String 0")]
    [DataRow("#12:00:00 AM#", "N", "Long:-1", DisplayName = "Date 0")]
    [DataRow("1.5", "Long:2", "Long:-3", DisplayName = "Double 1.5")]
    public Task AValueTakenAsALong_FollowsTheSameRule(string value, string or, string imp)
        => AssertInBothEnginesAsync($"Debug.Print S({value} Or Null) & \" \" & S({value} Imp Null)", $"{or} {imp}");

    [TestMethod]
    public Task Imp_OfAByte_IsNull_WhenEveryBitIsSet()
        => AssertInBothEnginesAsync(
            "Dim y As Byte ;; y = 255 ;; Debug.Print S(y Imp Null) & \" \" & S(CByte(5) Imp Null) & \" \" & S(Null Imp y)",
            "N Byte:250 Byte:255");

    [TestMethod]
    public Task TypedVariables_FollowTheSameRule()
        => AssertInBothEnginesAsync(
            "Dim b As Boolean, l As Long, q As LongLong ;; q = 5 ;; " +
            "Debug.Print S(b Or Null) & \" \" & S(l Or Null) & \" \" & S(q Or Null) & \" \" & S(Not (b Or Null))",
            "N N LongLong:5 N");

    [TestMethod]
    public Task Constants_FollowTheOperators()
        => AssertInBothEnginesAsync("Const X = False Or Null ;; Debug.Print S(X)", "N");

    [TestMethod]
    public Task TheNull_IsError94InATypedVariable_AndFalseAsACondition()
        => AssertInBothEnginesAsync(
            "Dim b As Boolean, i As Integer ;; b = True ;; i = 7 ;; On Error Resume Next ;; " +
            "b = False Or Null ;; Debug.Print b & \" \" & Err.Number ;; Err.Clear ;; " +
            "i = 0 Or Null ;; Debug.Print i & \" \" & Err.Number ;; " +
            "If False Or Null Then ;; Debug.Print \"then\" ;; Else ;; Debug.Print \"else\" ;; End If ;; " +
            "If Not (False Or Null) Then ;; Debug.Print \"then\" ;; Else ;; Debug.Print \"else\" ;; End If",
            "True 94 | 7 94 | else | else");
}
