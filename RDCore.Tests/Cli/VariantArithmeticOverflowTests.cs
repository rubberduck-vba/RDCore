using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL 5.6.9.3: an arithmetic operation with an operand declared Variant that overflows an Integer or Long effective type is evaluated again, in the
/// narrowest of Integer, Long and Double that holds its value; without a Variant operand the overflow is error 6. A Date operation of a Variant that leaves
/// the range of a Date is a Double.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.9.3 Arithmetic Operators")]
public sealed class VariantArithmeticOverflowTests
{
    private static Task<string[]> RunMainAsync(params string[] lines)
        => RunAsync([], $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n");

    // what lets a Variant accumulate past 2147483647.
    [TestMethod]
    public async Task AVariantLong_ThatOverflows_WidensToADouble()
        => CollectionAssert.AreEqual(new[] { "Double", "2147483648" }, await RunMainAsync(
            "Dim S As Variant",
            "S = 2147483647",
            "S = S + 1",
            "Debug.Print TypeName(S)",
            "Debug.Print S"));

    [TestMethod]
    public async Task AVariantInteger_ThatOverflows_WidensToALong()
        => CollectionAssert.AreEqual(new[] { "Long", "90000" }, await RunMainAsync(
            "Dim V As Variant",
            "V = 300",
            "Debug.Print TypeName(V * 300)",
            "Debug.Print V * 300"));

    [TestMethod]
    public async Task TheNegation_OfAVariantInteger_ThatOverflows_WidensToALong()
        => CollectionAssert.AreEqual(new[] { "Long", "32768" }, await RunMainAsync(
            "Dim V As Variant",
            "V = CInt(-32768)",
            "Debug.Print TypeName(-V)",
            "Debug.Print -V"));

    [TestMethod]
    public async Task ALong_ThatOverflows_WithNoVariantOperand_IsAnOverflow()
        => CollectionAssert.AreEqual(new[] { "6" }, await RunMainAsync(
            "Dim L As Long",
            "L = 2147483647",
            "On Error Resume Next",
            "Debug.Print L + 1",
            "Debug.Print Err.Number"));

    private static Task<string[]> RunMainAsync(VBExecutionEngine engine, params string[] lines)
        => RunAsync([], $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n", engine);

    // expected values observed in Excel 16.0.20625: the Double, where a Long would hold it too; a Date inside the range stays a Date.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ADateOperation_OfAVariant_ThatLeavesTheRangeOfADate_IsADouble(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[]
        {
            "Double 2958466", "Double 2958466", "Double 2958466", "Double 2958466", "Double -2958101", "Double -657435", "Date",
        }, await RunMainAsync(engine,
            "Dim D As Date, I As Integer, V As Variant, N As Variant",
            "D = #12/31/9999#: I = 1: N = 1: V = D",
            "Show D + N",
            "Show V + I",
            "Show I + V",
            "Show V - -1",
            "V = #1/1/9999#",
            "Show -V",
            "V = #1/1/100#",
            "Show V - 1",
            "Debug.Print TypeName(V + 1)",
            "End Sub",
            "Private Sub Show(R As Variant)",
            "Debug.Print TypeName(R) & \" \" & CDbl(R)"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ADateOperation_OfDeclaredTypes_ThatLeavesTheRangeOfADate_IsAnOverflow(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "6", "6", "6", "6", "6" }, await RunMainAsync(engine,
            "Dim D As Date, E As Date, I As Integer, W As Variant",
            "D = #12/31/9999#: I = 1",
            "On Error Resume Next",
            "W = D + 1: Debug.Print Err.Number: Err.Clear",
            "W = D + I: Debug.Print Err.Number: Err.Clear",
            "E = #1/1/9999#: W = -E: Debug.Print Err.Number: Err.Clear",
            "E = #1/1/100#: W = E - 1: Debug.Print Err.Number: Err.Clear",
            "W = #12/31/9999# + 1: Debug.Print Err.Number"));

    // the Double the operation yields is out of a Date's range, so the Date it is assigned to keeps its value. The error number is not asserted here.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ADateOperation_OfAVariant_PastTheLastDay_IsNotStoredInADate(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "True", "0" }, await RunMainAsync(engine,
            "Dim E As Date, V As Variant",
            "V = #12/31/9999#",
            "On Error Resume Next",
            "E = V + 1",
            "Debug.Print Err.Number <> 0",
            "Debug.Print CDbl(E)"));

    // MS-VBA 64-bit behaviour, observed in Excel: a product with a Variant LongLong operand is the wrapped LongLong when its Double value is within -2^63
    // and 2^63, and that Double otherwise. The expected values are the ones Excel printed for the same lines.
    [TestMethod]
    public async Task AProduct_WithAVariantLongLongOperand_WrapsWithinTheDoubleLimit_AndOtherwiseIsADouble()
        => CollectionAssert.AreEqual(new[]
        {
            "S1 LongLong -9223372036854775808",
            "S8 Double 1.38350580552822E+19",
            "S6 Double 9.22337203685478E+18",
            "S11 Double 2.12676479325587E+37",
            "S13 LongLong -9223372036854775808",
            "S7 LongLong -9223372036854775806",
            "S12 LongLong -9223372036854775808",
            "P1 LongLong -9223372036854774786",
            "P2 LongLong -9223372036854774784",
            "P3 Double 9.22337203685478E+18",
            "P4 Double 9.22337203685478E+18",
            "P5 LongLong -9223372036854775808",
            "P6 LongLong 9223372036854775806",
            "P7 LongLong 9223372036854774784",
            "P8 Double -9.22337203685478E+18",
            "P9 LongLong -9223372036854775807",
            "P10 LongLong -9223372036854774784",
            "P11 LongLong -9223372036854775808",
            "P12 LongLong -9223372036854775808",
            "P14 Double 9.22337203685478E+18",
        }, await RunAsync([],
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n"
            + "Dim V As Variant, T As LongLong, W As Variant\r\n"
            + "T = 2\r\n"
            + "V = CVar(4611686018427387904^)\r\n"
            + "Show \"S1\", V * 2\r\n"
            + "Show \"S8\", V * 3\r\n"
            + "Show \"S6\", V * CVar(2#)\r\n"
            + "Show \"S11\", V * V\r\n"
            + "Show \"S13\", V * CVar(2&)\r\n"
            + "Show \"S7\", CVar(4611686018427387905^) * 2\r\n"
            + "W = CVar(-4611686018427387904^) * 2\r\n"
            + "Show \"S12\", W * -1\r\n"
            + "Show \"P1\", CVar(4611686018427388415^) * 2\r\n"
            + "Show \"P2\", CVar(4611686018427388416^) * 2\r\n"
            + "Show \"P3\", CVar(4611686018427388417^) * 2\r\n"
            + "Show \"P4\", CVar(4611686018427388928^) * 2\r\n"
            + "Show \"P5\", CVar(-4611686018427387904^) * 2\r\n"
            + "Show \"P6\", CVar(-4611686018427387905^) * 2\r\n"
            + "Show \"P7\", CVar(-4611686018427388416^) * 2\r\n"
            + "Show \"P8\", CVar(-4611686018427388417^) * 2\r\n"
            + "Show \"P9\", CVar(3074457345618258603^) * 3\r\n"
            + "Show \"P10\", CVar(3074457345618258944^) * 3\r\n"
            + "Show \"P11\", V * T\r\n"
            + "Show \"P12\", T * V\r\n"
            + "Show \"P14\", CVar(4611686018427388417^) * CVar(2^)\r\n"
            + "End Sub\r\n"
            + "Private Sub Show(Label As String, R As Variant)\r\n"
            + "Debug.Print Label & \" \" & TypeName(R) & \" \" & R\r\n"
            + "End Sub\r\n"));

    // doubling a LongLong through a Variant, the wrapped product stored back into a LongLong: 2^63 wraps to its lowest value.
    [TestMethod]
    public async Task ThePowersOfTwo_OfAVariantLongLong_WrapAtTheSixtyThird()
        => CollectionAssert.AreEqual(new[] { "8000000000000000", "4000000000000000" }, await RunMainAsync(
            "Dim A(0 To 63) As LongLong, I As Long",
            "A(0) = 1",
            "For I = 1 To 63",
            "A(I) = CVar(A(I - 1)) * 2",
            "Next",
            "Debug.Print Hex$(A(63))",
            "Debug.Print Hex$(A(62))"));

    // a sum or a difference that overflows is a Double, with no wrap; with no Variant operand, a product that overflows is error 6.
    [TestMethod]
    public async Task ASumOrDifference_OfAVariantLongLong_ThatOverflows_IsADouble_AndATypedProductIsAnOverflow()
        => CollectionAssert.AreEqual(new[] { "Double 9.22337203685478E+18", "Double 9.22337203685478E+18", "6" }, await RunMainAsync(
            "Dim T As LongLong, V As Variant",
            "Debug.Print TypeName(CVar(9223372036854775807^) + 1) & \" \" & (CVar(9223372036854775807^) + 1)",
            "Debug.Print TypeName(CVar(9223372036854775807^) - CVar(-1^)) & \" \" & (CVar(9223372036854775807^) - CVar(-1^))",
            "T = 4611686018427387904^",
            "On Error Resume Next",
            "T = T * 2",
            "Debug.Print Err.Number"));
}
