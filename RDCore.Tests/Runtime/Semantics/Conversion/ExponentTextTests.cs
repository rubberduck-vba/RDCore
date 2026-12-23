using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using System.Globalization;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Runtime.Semantics.Conversion;

/// <summary>
/// <strong>MS-VBAL §5.5.1.2.4</strong> a <c>String</c> written with an exponent, Let-coerced to a number: the nearest <c>Double</c> to the number it writes,
/// and every digit of it to a <c>Decimal</c>, a <c>Currency</c> or a <c>LongLong</c>. The values of a Double and of a Decimal are those recorded in Excel
/// (64-bit), and each other way of writing 4.35e2 gives its Double; a zero with a large exponent differs from Excel.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.5.1.2.4 Let-coercion to and from String")]
public sealed class ExponentTextTests
{
    private static ValueConversionResult Converted(string text, VBNumericType destination, RegionalSettings? regional = null)
        => ValueConversions.ToNumeric(new VBStringValue(text), destination, regional);

    private static string DoubleBitsOf(string text, RegionalSettings? regional = null)
        => Converted(text, VBDoubleType.TypeInfo, regional) is { IsSuccess: true, Value: VBDoubleValue number }
            ? BitConverter.DoubleToInt64Bits(number.Value).ToString("X16", CultureInfo.InvariantCulture)
            : "error";

    [TestMethod]
    [DataRow("4.35e2", "407B300000000000")]
    [DataRow("3e-1", "3FD3333333333333")]
    [DataRow("1.1e-5", "3EE711947CFA26A2")]
    [DataRow("8.41e21", "447C7E83209E90B2")]
    [DataRow("9.007199254740993e15", "4340000000000000")]
    [DataRow("2.2250738585072014e-308", "0010000000000000")]
    [DataRow("1.7976931348623157e308", "7FEFFFFFFFFFFFFF")]
    [DataRow("5e-324", "0000000000000001")]
    [DataRow("0.001e310", "7FAC7B1F3CAC7433", DisplayName = "0.001e310, whose power of ten no Double holds")]
    [DataRow("1e-400", "0000000000000000")]
    public void ANumberWithAnExponent_IsTheNearestDouble(string text, string bits)
        => Assert.AreEqual(bits, DoubleBitsOf(text));

    [TestMethod]
    [DataRow("1e999")]
    [DataRow("0.001e312")]
    public void ANumberWithAnExponentPastTheRangeOfADouble_IsAnOverflow(string text)
    {
        Assert.AreEqual(VBRuntimeErrorId.Overflow, Converted(text, VBDoubleType.TypeInfo).Error);
        Assert.AreEqual(VBRuntimeErrorId.Overflow, Converted(text, VBCurrencyType.TypeInfo).Error);
        Assert.IsFalse(ValueConversions.IsNumber(text, RegionalSettings.Default));
    }

    // a zero is zero in every type, whatever its exponent. MS-VBA is not consistent (recorded in Excel, 64-bit), and RD-VBA differs from it: the row's name
    // says what Excel gives where it is not 0.
    [TestMethod]
    [DataRow("0E-40")]
    [DataRow("0E20", DisplayName = "0E20: Excel raises 6 to a Byte, an Integer, a Long, a LongLong and a Currency")]
    [DataRow("0.0E29", DisplayName = "0.0E29: Excel raises 6 to a Long, a LongLong and a Currency")]
    [DataRow("0E29", DisplayName = "0E29: Excel raises 6 to a Decimal too")]
    [DataRow("0E308", DisplayName = "0E308: Excel gives the Double 1.28822975391943E-231, 0 to a Single, and raises 6 to the other numeric types")]
    [DataRow("0E309", DisplayName = "0E309: Excel raises 6 to every numeric type")]
    [DataRow("0E400", DisplayName = "0E400: Excel raises 6 to every numeric type")]
    [DataRow("0E99999999999", DisplayName = "0E99999999999: an exponent no Long holds, not recorded in Excel")]
    [DataRow("($0,0.00 e +400)", DisplayName = "($0,0.00 e +400): with what may be around it, not recorded in Excel")]
    public void AZeroWithAnExponent_IsZeroInEveryType(string text)
    {
        VBNumericType[] destinations = [VBByteType.TypeInfo, VBIntegerType.TypeInfo, VBLongType.TypeInfo, VBLongLongType.TypeInfo, VBSingleType.TypeInfo,
            VBDoubleType.TypeInfo, VBCurrencyType.TypeInfo, VBDecimalType.TypeInfo];
        foreach (var destination in destinations)
        {
            var result = Converted(text, destination);
            Assert.IsTrue(result.IsSuccess, $"{destination.Name}: {result.Error}");
            Assert.AreEqual(0d, ((VBNumericTypedValue)result.Value!).AsDouble, destination.Name);
        }

        Assert.IsTrue(ValueConversions.IsNumber(text, RegionalSettings.Default));
    }

    [TestMethod]
    public async Task AProgramReadsAZeroWithAnExponent_AsZero()
        => await Cli.CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Typed(\"0E400\")",
            "    Debug.Print Held(\"0E400\")",
            "End Sub",
            "Private Function Typed(ByVal S As String) As String",
            "    Dim D As Double, L As Long, M As Currency",
            "    Typed = CDbl(S) & \" \" & CSng(S) & \" \" & CDec(S) & \" \" & CCur(S) & \" \" & CLng(S) & \" \" & CLngLng(S) & \" \" & CInt(S) & \" \" & CByte(S)",
            "    D = 1: L = 1: M = 1",
            "    D = S: L = S: M = S",
            "    Typed = Typed & \" \" & D & \" \" & L & \" \" & M",
            "End Function",
            "Private Function Held(ByVal S As Variant) As String",
            "    Dim D As Double, L As Long, M As Currency",
            "    Held = CDbl(S) & \" \" & CSng(S) & \" \" & CDec(S) & \" \" & CCur(S) & \" \" & CLng(S) & \" \" & CLngLng(S) & \" \" & CInt(S) & \" \" & CByte(S)",
            "    D = 1: L = 1: M = 1",
            "    D = S: L = S: M = S",
            "    Held = Held & \" \" & D & \" \" & L & \" \" & M",
            "End Function"),
            expected: "0 0 0 0 0 0 0 0 0 0 0 ; 0 0 0 0 0 0 0 0 0 0 0");

    // what may be around the exponent: a sign after the number, white space, a plus sign, leading zeros, the letter d, grouping and a currency symbol.
    [TestMethod]
    [DataRow("4.35 e +2")]
    [DataRow("4.35d2")]
    [DataRow("4.35E0002")]
    [DataRow("0,0004.35e2")]
    [DataRow("$4.35e2")]
    [DataRow("43500e-2")]
    public void ANumberWithAnExponent_IsReadWithWhatIsAroundIt(string text)
    {
        Assert.AreEqual("407B300000000000", DoubleBitsOf(text));
        Assert.AreEqual("C07B300000000000", DoubleBitsOf(text + "-"), "negative");
    }

    [TestMethod]
    public void ANumberWithAnExponent_IsWrittenByTheRegionalSettings()
        => Assert.AreEqual("407B300000000000", DoubleBitsOf("4,35e2", new RegionalSettings(",", ".", "€", 2049)));

    // the same through the library's functions given a String, which compiled code calls in their typed form, and given a Variant; and assigned.
    [TestMethod]
    public async Task AProgramReadsANumberWithAnExponent_AsTheNearestDouble()
        => await Cli.CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Typed(\"4.35e2\", \"1.255e2\")",
            "    Debug.Print Held(\"4.35e2\", \"1.255e2\")",
            "End Sub",
            "Private Function Typed(ByVal S As String, ByVal T As String) As String",
            "    Dim D As Double, F As Single, L As Long, I As Integer, M As Currency, W As Date",
            "    D = CDbl(S): F = CSng(S): L = CLng(T): I = CInt(T): M = CCur(T): W = CDate(S)",
            "    Typed = (D = 435) & \" \" & (F = 435) & \" \" & L & \" \" & I & \" \" & M & \" \" & (CDbl(W) = 435)",
            "    D = 0: L = 0",
            "    D = S: L = T",
            "    Typed = Typed & \" \" & (D = 435) & \" \" & L",
            "End Function",
            "Private Function Held(ByVal S As Variant, ByVal T As Variant) As String",
            "    Dim D As Double, F As Single, L As Long, I As Integer, M As Currency, W As Date",
            "    D = CDbl(S): F = CSng(S): L = CLng(T): I = CInt(T): M = CCur(T): W = CDate(S)",
            "    Held = (D = 435) & \" \" & (F = 435) & \" \" & L & \" \" & I & \" \" & M & \" \" & (CDbl(W) = 435)",
            "    D = 0: L = 0",
            "    D = S: L = T",
            "    Held = Held & \" \" & (D = 435) & \" \" & L",
            "End Function"),
            expected: "True True 126 126 125.5 True True 126 ; True True 126 126 125.5 True True 126");

    // a text with no exponent, and one with an exponent, are read on the stack.
    [TestMethod]
    [DataRow("1234.5", 1234.5)]
    [DataRow("4.35e2", 435d)]
    public void ReadingAText_AllocatesNothing(string text, double expected)
    {
        _ = AllocatedReading(text, out _);
        var allocated = AllocatedReading(text, out var read);
        Assert.AreEqual(expected, read);
        Assert.AreEqual(0, allocated);
    }

    private static long AllocatedReading(string text, out double read)
    {
        read = 0;
        var destination = VBDoubleType.TypeInfo;
        var regional = RegionalSettings.Default;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            _ = ValueConversions.TextToNumber(text, destination, regional, out _, out read);
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [TestMethod]
    [DataRow("1.2345678901234567890123E5", "123456.78901234567890123")]
    [DataRow("7.9228162514264337593543950335E28", "79228162514264337593543950335")]
    [DataRow("7.9228162514264337593543950336E28", "Overflow", DisplayName = "one past the greatest Decimal")]
    [DataRow("1.5E-28", "0.0000000000000000000000000002", DisplayName = "a tie of the 28th decimal, to the even one above")]
    [DataRow("2.5E-28", "0.0000000000000000000000000002", DisplayName = "a tie of the 28th decimal, to the even one below")]
    [DataRow("1E-30", "0")]
    [DataRow("4.35e2", "435")]
    public void ANumberWithAnExponent_IsEveryDigitOfItAsADecimal(string text, string expected)
    {
        var result = Converted(text, VBDecimalType.TypeInfo);
        Assert.AreEqual(expected, result.IsSuccess
            ? ((VBDecimalValue)result.Value!).Value.ToString("0.############################", CultureInfo.InvariantCulture)
            : result.Error.ToString());
    }

    [TestMethod]
    public async Task AProgramReadsANumberWithAnExponent_AsEveryDigitOfACurrencyADecimalAndALongLong()
        => await Cli.CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Typed(\"1.234567890123456789E14\", \"9.223372036854775807E18\", \"1.2345678901234567890123E5\")",
            "    Debug.Print Held(\"1.234567890123456789E14\", \"9.223372036854775807E18\", \"1.2345678901234567890123E5\")",
            "End Sub",
            "Private Function Typed(ByVal C As String, ByVal Q As String, ByVal E As String) As String",
            "    Dim M As Currency, N As LongLong",
            "    M = CCur(C): N = CLngLng(Q)",
            "    Typed = M & \" \" & N & \" \" & CDec(E)",
            "    M = 0: N = 0",
            "    M = C: N = Q",
            "    Typed = Typed & \" \" & M & \" \" & N",
            "End Function",
            "Private Function Held(ByVal C As Variant, ByVal Q As Variant, ByVal E As Variant) As String",
            "    Dim M As Currency, N As LongLong",
            "    M = CCur(C): N = CLngLng(Q)",
            "    Held = M & \" \" & N & \" \" & CDec(E)",
            "    M = 0: N = 0",
            "    M = C: N = Q",
            "    Held = Held & \" \" & M & \" \" & N",
            "End Function"),
            expected: "123456789012345.6789 9223372036854775807 123456.78901234567890123 123456789012345.6789 9223372036854775807 ; "
                + "123456789012345.6789 9223372036854775807 123456.78901234567890123 123456789012345.6789 9223372036854775807");
}
