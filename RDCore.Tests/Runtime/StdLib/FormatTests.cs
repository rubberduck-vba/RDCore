using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Abstract.StdLib;
using static RDCore.Tests.Runtime.StdLib.StdStringsTestHarness;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Runtime.StdLib;

/// <summary>
/// <strong>MS-VBAL §6.1.2.11.1.8 Format</strong>: "a String containing an expression formatted according to instructions contained in
/// a format expression", named or user-defined, in the regional settings of the session's environment and its calendar.
/// </summary>
/// <remarks>
/// The examples of the Office VBA reference are recorded for en-US (1033), which is what they assume.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.11.1.8 Format")]
[TestCategory("MS-VBAL 6.1.2.11.1.9 Format$")]
public sealed class FormatTests
{
    private const int EnUS = 1033;

    private static VBVariantValue D(int year, int month, int day, int hour = 0, int minute = 0, int second = 0)
        => V(new VBDateValue(new DateTime(year, month, day, hour, minute, second).ToOADate()));

    private static VBVariantValue T(int hour, int minute, int second) => D(1899, 12, 30, hour, minute, second);

    private static string Formatted(VBVariantValue expression, string format, int lcid = EnUS)
        => Spaced(Module(lcid).Format(expression, V(format)));

    // ICU's en-US time patterns put a narrow no-break space before AM and PM, where Windows' put a space.
    private static string Spaced<TValue>(RDCore.SDK.Runtime.Shared.RuntimeSemanticsEvaluationResult<TValue> result)
        where TValue : RDCore.SDK.Model.Values.Abstract.VBTypedValue
        => TextOf(result).Replace('\u202F', ' ');

    [TestMethod]
    [DataRow(5459.4, "##,##0.00", "5,459.40")]
    [DataRow(334.9, "###0.00", "334.90")]
    [DataRow(5d, "0.00%", "500.00%")]
    [DataRow(5551234567d, "(000) 000-0000", "(555) 123-4567")]
    [DataRow(1234567.891, "#,##0.00", "1,234,567.89")]
    [DataRow(1234567d, "#,#", "1,234,567")]
    [DataRow(100000000d, "##0,,", "100")]
    [DataRow(12345d, "0.00E+00", "1.23E+04")]
    [DataRow(0.000123, "0.00E-00", "1.23E-04")]
    [DataRow(12345d, "0.00e+00", "1.23e+04")]
    [DataRow(99.96, "0.0E+00", "1.0E+02")]
    [DataRow(5d, "#.##", "5.")]
    [DataRow(0.5, "#.##", ".5")]
    [DataRow(0.5, "0.##", "0.5")]
    [DataRow(0.5, ".00", ".50")]
    [DataRow(12.5, ".00", "12.50")]
    [DataRow(7d, "000", "007")]
    [DataRow(-5d, "$0", "-$5")]
    [DataRow(5d, "0 \\h\\o\\u\\r\\s", "5 hours")]
    [DataRow(5d, "0 \"items\"", "5 items")]
    // a digit placeholder before a date letter makes the letters literals, as observed in Excel (vb6.exe has
    // "0 u0it0" for the first).
    [DataRow(50d, "0 units", "50 units")]
    [DataRow(5d, "0 units", "5 units")]
    [DataRow(50d, "0 seconds", "50 seconds")]
    [DataRow(50d, "0 minutes", "50 minutes")]
    [DataRow(50d, "0 ni", "50 ni")]
    [DataRow(50d, "0 d", "50 d")]
    [DataRow(50d, "0 yyyy", "50 yyyy")]
    [DataRow(50d, "0yyyy", "50yyyy")]
    [DataRow(50d, "0 hh", "50 hh")]
    [DataRow(50d, "0 AM/PM", "50 AM/PM")]
    [DataRow(50d, "#,##0 n", "50 n")]
    [DataRow(50d, "0.0 d", "50.0 d")]
    [DataRow(50d, "0 h 0", "5 h 0")]
    public void UserDefinedNumberFormats(double number, string format, string expected)
        => Assert.AreEqual(expected, Formatted(V(number), format));

    // Excel 16.0 build 20625.
    [TestMethod]
    [DataRow(50d, "0 e", "50 ")]
    [DataRow(50d, "0 E", "50 ")]
    [DataRow(50d, "0e", "50")]
    [DataRow(50d, "# e", "50 ")]
    [DataRow(50d, "0.0 e", "50.0 ")]
    [DataRow(50d, "0 ee", "50 e")]
    [DataRow(50d, "0 e.", "50 e.")]
    [DataRow(50d, "e 0", "e 50")]
    [DataRow(50d, "0 e 0", "5 e 0")]
    [DataRow(50d, "0 euros", "50 euros")]
    [DataRow(50d, "0 \\e", "50 e")]
    [DataRow(50d, "0 \"e\"", "50 e")]
    [DataRow(50d, "0 e;0 e;0 e", "50 e")]
    [DataRow(-50d, "0 e;0 e;0 e", "50 e")]
    [DataRow(0d, "0 e;0 e;0 e", "0 ")]
    [DataRow(50d, "0e+0", "5e+1")]
    [DataRow(50d, "0 e+0", "5 e+1")]
    public void ALoneE_ThatEndsTheFormat_IsNotWritten(double number, string format, string expected)
        => Assert.AreEqual(expected, Formatted(V(number), format));

    // Excel 16.0 build 20625.
    [TestMethod]
    [DataRow(50d, "0 e+", "5 e+1")]
    [DataRow(50d, "0 E+", "5 E+1")]
    [DataRow(50d, "0e+", "5e+1")]
    [DataRow(50d, "0 e+ x", "5 e+1 x")]
    [DataRow(50d, "0 e- x", "5 e1 x")]
    [DataRow(50d, "0 e+\"x\"", "5 e+1x")]
    [DataRow(50d, "0 e+.", "5 e+1.")]
    [DataRow(50d, "0 e+e", "5 e+1e")]
    [DataRow(50d, "0 e+e+", "5 e+1e+")]
    [DataRow(50d, "0 e+;0 e-", "5 e+1")]
    [DataRow(50d, "0.00e+", "5.00e+1")]
    [DataRow(50d, "00e+", "50e+0")]
    [DataRow(50d, "#,##0e+", "5,000e-2")]
    [DataRow(50d, "0%e+", "5%e+3")]
    [DataRow(50d, "e+", "e+")]
    [DataRow(50d, "x e+", "x e+")]
    [DataRow(50d, "0 e+x0", "5 e+1x0")]
    [DataRow(12345d, "0 e+", "1 e+4")]
    [DataRow(0.05, "0 e+", "5 e-2")]
    [DataRow(0d, "0 e+", "0 e+0")]
    [DataRow(-50d, "0 e+", "-5 e+1")]
    [DataRow(99.96, "0 e+", "1 e+2")]
    [DataRow(12345d, "0 e-", "1 e4")]
    [DataRow(0.05, "0 e-", "5 e-2")]
    [DataRow(0d, "0 e-", "0 e0")]
    [DataRow(-50d, "0 e-", "-5 e1")]
    [DataRow(99.96, "0 e-", "1 e2")]
    [DataRow(-50d, "0 e+;0 e-", "5 e1")]
    [DataRow(-50d, "0 e+;0 e+ x", "5 e+1 x")]
    public void AnExponent_NeedsNoDigitPlaceholderAfterItsSign(double number, string format, string expected)
        => Assert.AreEqual(expected, Formatted(V(number), format));

    // Excel 16.0 build 20625.
    [TestMethod]
    [DataRow(0d, "0;-0;\"z\"", "z")]
    [DataRow(0d, "0;-0;none", "non")]
    [DataRow(0d, "0;-0;zero", "zero")]
    [DataRow(0d, "0;-0;nil", "nil")]
    [DataRow(0d, "0;-0;Nothing", "Nothing")]
    [DataRow(5d, "0;-0;none", "5")]
    [DataRow(-5d, "0;-0;none", "-5")]
    [DataRow(-5d, "0;minus", "minus")]
    [DataRow(5d, "0 days", "5 days")]
    [DataRow(5d, "0 items", "5 items")]
    [DataRow(5d, "0.0 hours", "5.0 hours")]
    [DataRow(5d, "0 m", "5 m")]
    [DataRow(5d, "0 pcs", "5 pcs")]
    [DataRow(0d, "0;-0;n 0", "n 0")]
    [DataRow(0d, "0;-0;hh:nn", "hh:nn")]
    [DataRow(0d, "0;-0;yyyy", "yyyy")]
    [DataRow(0d, "0;-0;AM/PM", "AM/PM")]
    [DataRow(0d, "0;-0;@", "@")]
    [DataRow(0d, "0;-0;>abc", ">abc")]
    [DataRow(0d, "\"a\";-0;none", "non")]
    [DataRow(-5d, "0;hh:nn", "hh:nn")]
    [DataRow(-5d, "0;d 0", "d 5")]
    [DataRow(-5d, "0;@@@", "@@@")]
    public void DateAndTextSymbols_AfterANumberOrLiteralsSection_ArePlainText(double number, string format, string expected)
        => Assert.AreEqual(expected, Formatted(V(number), format));

    [TestMethod]
    public void AfterAFirstSectionOfLiterals_DateLettersMakeADateFormat_WhichWritesNoNull()
        => Assert.AreEqual(string.Empty, Formatted(VNull, "\\a;;;n"));

    // Excel 16.0 build 20625.
    [TestMethod]
    [DataRow("\"a\";@", "abc", "aabc")]
    [DataRow("\"a\";@", "", " ")]
    [DataRow(";@", "", " ")]
    [DataRow("[Red]@", "abc", "abc")]
    public void AString_InAFormatThatIsAStringFormat_IsWrittenByItsSection(string format, string text, string expected)
        => Assert.AreEqual(expected, Formatted(V(text), format));

    [TestMethod]
    public void ANullByAFormatOfLiteralsAndANumber_IsWrittenByItsFourthSection()
        => Assert.AreEqual("non", Formatted(VNull, "\\a;0;0;none"));

    // Excel 16.0 build 20625.
    [TestMethod]
    [DataRow("0;-0;z;null", "null")]
    [DataRow("0;-0;z;hh:nn", "hh:nn")]
    public void ANull_IsWrittenByAFourthSectionOfDateLetters_AsText(string format, string expected)
        => Assert.AreEqual(expected, Formatted(VNull, format));

    // Excel 16.0 build 20625.
    [TestMethod]
    [DataRow(0d, "0;-0;n/a", "n/a")]
    [DataRow(0d, "0;-0;N/A", "N/A")]
    [DataRow(0d, "0;-0;n.a.", "n.a.")]
    [DataRow(-5d, "0;n/a", "n/a")]
    [DataRow(-5d, "0;n.a.", "n5.a.")]
    [DataRow(0d, "0.00;-0.00;n/a", "n/a")]
    [DataRow(0d, "0;-0;\"n/a\"", "n/a")]
    [DataRow(0d, "0;-0;-", "-")]
    [DataRow(0d, "0;-0;1/2", "1/2")]
    [DataRow(0d, "0;-0;&&", "&&")]
    [DataRow(0d, "0;-0;<abc", "<abc")]
    [DataRow(0d, "0;-0;!abc", "!abc")]
    [DataRow(-5d, "0;&&&", "&&&")]
    [DataRow(-5d, "0;<", "<")]
    [DataRow(-5d, "#,##0;[Red]-#,##0", "-5")]
    [DataRow(0d, "#,##0;[Red]-#,##0;[Blue]0", "0")]
    [DataRow(0d, "0%;-0%;n/a", "n/a")]
    [DataRow(0d, "#,##0;(#,##0);-", "-")]
    [DataRow(5d, "yyyy-mm-dd;@", "1900-01-04")]
    [DataRow(-5d, "\"a\";none", "a")]
    [DataRow(5d, "\"a\";none", "a")]
    [DataRow(-5d, "\"a\";0", "5")]
    [DataRow(-5d, "\"a\";\"b\"", "b")]
    [DataRow(5d, ";@", "5")]
    [DataRow(-5d, ";@", "-5")]
    [DataRow(0d, ";@", "0")]
    [DataRow(5d, ";hh:nn", "")]
    [DataRow(-5d, ";hh:nn", "")]
    [DataRow(0d, ";;none", "")]
    [DataRow(0d, "hh;-0;0", "00")]
    [DataRow(-5d, "yyyy;0", "1899")]
    [DataRow(5d, "\"a\";@", "a5")]
    [DataRow(-5d, "\"a\";@", "a-5")]
    [DataRow(5d, "\"a\";-0;none", "a")]
    [DataRow(0d, "True;True;False", "True")]
    [DataRow(-1d, "True;True;False", "True")]
    [DataRow(-5d, "\"a\";-0;@", "-5")]
    [DataRow(0d, "dd/mm/yyyy;;\"none\"", "30/12/1899")]
    [DataRow(-5d, "dd/mm/yyyy;\"none\"", "25/12/1899")]
    [DataRow(5d, "dd/mm/yyyy;;", "04/01/1900")]
    [DataRow(5d, "[Blue]0;[Red]-0", "5")]
    [DataRow(5d, "[Green]#,##0;[Red]-#,##0", "5")]
    [DataRow(-5d, ";[Red]-0", "-5")]
    [DataRow(-5d, "0;[Green]-0", "-5")]
    [DataRow(-5d, "0;[Color5]-0", "-5")]
    [DataRow(-5d, "0;[Other]-0", "-5")]
    [DataRow(-5d, "0;[>100]-0", "-5")]
    [DataRow(0.5, "[Red]hh:nn", "12:00")]
    [DataRow(5d, "[h]:nn", ":00")]
    [DataRow(5d, "0[Red]", "5")]
    [DataRow(5d, "[Red]0", "5")]
    public void TheFirstSections_SayWhatTheLaterOnesAre(double number, string format, string expected)
        => Assert.AreEqual(expected, Formatted(V(number), format));

    // Excel 16.0 build 20625.
    [TestMethod]
    [DataRow("0;-0;@")]
    [DataRow("0;@")]
    [DataRow("@;none")]
    public void AStringThatIsNoNumber_IsWrittenAsItIs(string format)
        => Assert.AreEqual("abc", Formatted(V("abc"), format));

    // the converse: a date letter before the digit placeholder makes a date format, whose "0" is a literal (observed in Excel).
    [TestMethod]
    public void ADateLetterBeforeADigitPlaceholder_IsADateFormat()
        => Assert.AreEqual("00 0", Formatted(V(50d), "hh 0"));

    [TestMethod]
    [DataRow(2.5, "0", "3")]
    [DataRow(-2.5, "0", "-3")]
    [DataRow(0.125, "0.00", "0.13")]
    [DataRow(1.005, "0.00", "1.01")]
    [DataRow(0.6, "#", "1")]
    [DataRow(9.995, "0.00", "10.00")]
    public void ANumber_RoundsHalfAwayFromZero_OnItsFifteenSignificantDigits(double number, string format, string expected)
        => Assert.AreEqual(expected, Formatted(V(number), format));

    [TestMethod]
    public void AFixedPointOrWholeNumber_KeepsEveryDigit()
    {
        Assert.AreEqual("123,456,789,012,345,678", Formatted(V(new VBDecimalValue(123456789012345678m)), "#,##0"));
        Assert.AreEqual("9223372036854775807", Formatted(V(new VBLongLongValue(long.MaxValue)), "0"));
        Assert.AreEqual("-9223372036854775808", Formatted(V(new VBLongLongValue(long.MinValue)), "0"));
        Assert.AreEqual("922,337,203,685,477.5807", Formatted(V(new VBCurrencyValue(922337203685477.5807m)), "#,##0.0000"));
        Assert.AreEqual("0.10000", Formatted(V(new VBSingleValue(0.1f)), "0.00000"), "a Single is its 7 significant digits");
    }

    // Excel 16.0 build 20625.
    [TestMethod]
    [DataRow(-0.001, "0.00", "0.00")]
    [DataRow(-0.4, "0;(0)", "0")]
    [DataRow(-0.4, "0;(0);z", "z")]
    [DataRow(-0.4, "0;;z", "z")]
    [DataRow(-0.004, "0%", "0%")]
    [DataRow(-0.001, "$0.00", "$0.00")]
    [DataRow(-0.4, "\\a0", "a0")]
    [DataRow(-0.001, "Fixed", "0.00")]
    [DataRow(-0.001, "Standard", "0.00")]
    [DataRow(-0.001, "Currency", "$0.00")]
    [DataRow(-0.00001, "Percent", "0.00%")]
    [DataRow(-0.006, "0.00", "-0.01")]
    [DataRow(-0.4, "0E+0", "-4E-1")]
    [DataRow(-400d, "#,##0,;(#,##0,);0", "0")]
    [DataRow(-0.4, "0;(0);0.00", "0.00")]
    [DataRow(-0.4, "0.0;(0)", "0.0")]
    [DataRow(-400d, "#,##0,;(#,##0,)", "0")]
    [DataRow(-400d, "0,", "0")]
    [DataRow(-600d, "0,", "-1")]
    [DataRow(400d, "#,##0,;(#,##0,);z", "z")]
    [DataRow(0.4, "0;(0);z", "z")]
    [DataRow(0.5, "0", "1")]
    [DataRow(-0.5, "0;(0);z", "(1)")]
    [DataRow(-0.4, "0;(0.0);z", "(0.4)")]
    [DataRow(-0.4, "0;minus;z", "minus")]
    [DataRow(-0.4, "\"a\";(0)", "a")]
    [DataRow(-0.004, "0%;(0%);z", "z")]
    [DataRow(-0.4, "0;(0E+0);z", "(4E-1)")]
    [DataRow(-0.4, "#", "")]
    [DataRow(-0.4, "#;(#);z", "z")]
    public void ANumber_ThatItsSectionRoundsToZero_IsZero(double number, string format, string expected)
        => Assert.AreEqual(expected, Formatted(V(number), format));

    // Excel 16.0 build 20625.
    [TestMethod]
    public void ANegativeAmount_ThatRoundsToZero_HasNoSignWhateverItsType()
    {
        Assert.AreEqual("0.00", Formatted(V(new VBCurrencyValue(-0.001m)), "0.00"));
        Assert.AreEqual("0.00", Formatted(V(new VBDecimalValue(-0.001m)), "0.00"));
        Assert.AreEqual("0.00", Formatted(V("-0.001"), "0.00"));
    }

    [TestMethod]
    public void TheSection_IsChosenByTheSignOfTheRoundedNumber()
    {
        Assert.AreEqual("($1,235)", Formatted(V(-1234.5), "$#,##0;($#,##0)"));
        Assert.AreEqual("$1,235", Formatted(V(1234.5), "$#,##0;($#,##0)"));
        Assert.AreEqual("Zero", Formatted(V(0), "$#,##0;;\\Z\\e\\r\\o"));
        Assert.AreEqual("-$5", Formatted(V(-5), "$#,##0;;\\Z\\e\\r\\o"), "an empty section is the first one's");
        Assert.AreEqual("0.00", Formatted(V(-0.001), "0.00"), "zero has no sign");
        Assert.AreEqual("0.00", Formatted(V(-0.001), "0.00;(0.00)"), "rounded before the section is chosen");
        Assert.AreEqual("zero", Formatted(V(0.001), "0.00;(0.00);\"zero\""));
    }

    // Excel 16.0 build 20625. Empty and Null give the first result, a zero-length String and vbNullString the second.
    [TestMethod]
    [DataRow("0.00", "", "")]
    [DataRow("0;-0", "", "")]
    [DataRow("0;-0;z", "", "")]
    [DataRow("0;-0;z;n", "n", "")]
    [DataRow("0;-0;;n", "n", "")]
    [DataRow("0;-0;z;none", "non", "")]
    [DataRow("0;-0;z;", "", "")]
    [DataRow("\\a\\b\\c", "", "")]
    [DataRow("yyyy", "", "")]
    [DataRow("yyyy;;;n", "", "")]
    [DataRow("@@", "", "")]
    [DataRow("@@;t", "t", "t")]
    [DataRow("@;", "", "")]
    [DataRow(">", "", "")]
    [DataRow("Currency", "", "")]
    [DataRow("Fixed", "", "")]
    [DataRow("True/False", "", "")]
    [DataRow("General Date", "", "")]
    [DataRow("Short Date", "", "")]
    [DataRow("", "", "")]
    [DataRow("yyyy-mm-dd", "", "")]
    [DataRow("Yes/No", "", "")]
    [DataRow("General Number", "", "")]
    public void NoValue_IsWrittenByItsSection_OrIsZeroLength(string format, string noValue, string noText)
    {
        Assert.AreEqual(noValue, Formatted(VEmpty, format), "Empty");
        Assert.AreEqual(noValue, Formatted(VNull, format), "Null");
        Assert.AreEqual(noText, Formatted(V(string.Empty), format), "a zero-length String");
        Assert.AreEqual(noText, Formatted(V(VBStringValue.VBNullString), format), "vbNullString");
    }

    [TestMethod]
    public void WithoutAFormat_ANullOrAnEmpty_IsZeroLength_FromSource()
        => CollectionAssert.AreEqual(new[] { "[] String", "[]", "[]", "[]" }, Run(
            "Debug.Print \"[\" & Format(Null) & \"] \" & TypeName(Format(Null))",
            "Debug.Print \"[\" & Format$(Null) & \"]\"",
            "Debug.Print \"[\" & FormatNumber(V) & \"]\"",
            "Debug.Print \"[\" & Format(V, \"0.00\") & \"]\""));

    [TestMethod]
    public void ANull_IsWrittenByItsSection_OrIsZeroLength()
    {
        Assert.AreEqual("nil", TextOf(Module().Format(VNull, V("0;-0;0;\"nil\""))));
        Assert.AreEqual("nil", TextOf(Module().Format(VNull, V("@;\"nil\""))));
        Assert.AreEqual(string.Empty, TextOf(Module().Format(VNull)));
        Assert.AreEqual(string.Empty, TextOf(Module().Format(VNull, V("w"), (VBDayOfWeek)9)), "Null comes before the values' checks");
    }

    [TestMethod]
    public void WithoutAFormat_TheValueIsWrittenAsALetCoercionWritesIt()
    {
        Assert.AreEqual("23", TextOf(Module(EnUS).Format(V(23))));
        Assert.AreEqual("1.5", TextOf(Module(EnUS).Format(V(1.5))));
        Assert.AreEqual("1,5", TextOf(Module(1036, regional: German).Format(V(1.5))));
        Assert.AreEqual("True", TextOf(Module(EnUS).Format(V(true))));
        Assert.AreEqual(string.Empty, TextOf(Module(EnUS).Format(VEmpty)));
        Assert.AreEqual("23", TextOf(Module(EnUS).Format(V(23), V(string.Empty))), "a zero-length format is none");
    }

    [TestMethod]
    public void AString_IsANumberOrADateIfItReadsAsOne_AndElseItself()
    {
        Assert.AreEqual("12.00", Formatted(V("12"), "0.00"));
        Assert.AreEqual("1,234.50", Formatted(V("1234.5"), "#,##0.00"));
        Assert.AreEqual("2020", Formatted(V("1/2/2020"), "yyyy"));
        Assert.AreEqual("abc", Formatted(V("abc"), "0.00"));
        Assert.AreEqual("abc", Formatted(V("abc"), "Short Date"));
        Assert.AreEqual("abc", Formatted(V("abc"), "Fixed"));
    }

    [TestMethod]
    public void ADateOrABoolean_IsTheNumberItIs()
    {
        Assert.AreEqual("43831.00", Formatted(D(2020, 1, 1), "0.00"));
        Assert.AreEqual("-1", Formatted(V(true), "0"));
        Assert.AreEqual("2023-03-15", Formatted(V(45000), "yyyy-mm-dd"));
    }

    [TestMethod]
    [DataRow("General Number", 1234.5, "1234.5")]
    [DataRow("Currency", 1234.5, "$1,234.50")]
    [DataRow("Currency", -1234.5, "-$1,234.50")]
    [DataRow("Fixed", 1234.5, "1234.50")]
    [DataRow("Standard", 1234.5, "1,234.50")]
    [DataRow("Percent", 0.1234, "12.34%")]
    [DataRow("Scientific", 1234.5, "1.23E+03")]
    [DataRow("Yes/No", 0d, "No")]
    [DataRow("Yes/No", 2d, "Yes")]
    [DataRow("True/False", -3d, "True")]
    [DataRow("On/Off", 0d, "Off")]
    [DataRow("standard", 1234.5, "1,234.50")]
    public void NamedNumberFormats(string format, double number, string expected)
        => Assert.AreEqual(expected, Formatted(V(number), format));

    [TestMethod]
    [DataRow("General Date", "3/15/2024 5:45:30 PM")]
    [DataRow("Long Date", "Friday, March 15, 2024")]
    [DataRow("Medium Date", "15-Mar-24")]
    [DataRow("Short Date", "3/15/2024")]
    [DataRow("Long Time", "5:45:30 PM")]
    [DataRow("Medium Time", "05:45 PM")]
    [DataRow("Short Time", "17:45")]
    [DataRow("SHORT DATE", "3/15/2024")]
    public void NamedDateFormats(string format, string expected)
        => Assert.AreEqual(expected, Formatted(D(2024, 3, 15, 17, 45, 30), format));

    [TestMethod]
    public void TheOfficeReferenceDateExamples()
    {
        Assert.AreEqual("17:4:23", Formatted(T(17, 4, 23), "h:m:s"));
        Assert.AreEqual("05:04:23 pm", Formatted(T(17, 4, 23), "hh:mm:ss am/pm"));
        Assert.AreEqual("05:04:23 PM", Formatted(T(17, 4, 23), "hh:mm:ss AM/PM"));
        Assert.AreEqual("Wednesday, Jan 27 1993", Formatted(D(1993, 1, 27), "dddd, mmm d yyyy"));
    }

    [TestMethod]
    [DataRow("d dd ddd dddd", "5 05 Tue Tuesday")]
    [DataRow("m mm mmm mmmm", "3 03 Mar March")]
    [DataRow("y yy yyyy q", "65 24 2024 1")]
    [DataRow("h:nn:ss", "9:07:08")]
    [DataRow("hh:mm", "09:07")]
    [DataRow("mm:ss", "03:08")]
    [DataRow("hh \"h\" mm", "09 h 07")]
    [DataRow("h A/P", "9 A")]
    [DataRow("h a/p AMPM", "9 a AM")]
    [DataRow("Am/pM", "Am")]
    [DataRow("ddddd", "3/5/2024")]
    [DataRow("dddddd", "Tuesday, March 5, 2024")]
    [DataRow("ttttt", "9:07:08 AM")]
    [DataRow("c", "3/5/2024 9:07:08 AM")]
    [DataRow("DD/MM/YYYY", "05/03/2024")]
    [DataRow("yyy", "2465")]
    public void UserDefinedDateFormats(string format, string expected)
        => Assert.AreEqual(expected, Formatted(D(2024, 3, 5, 9, 7, 8), format));

    [TestMethod]
    public void C_WritesOnlyWhatTheDateHas()
    {
        Assert.AreEqual("3/5/2024", Formatted(D(2024, 3, 5), "c"));
        Assert.AreEqual("9:07:08 AM", Formatted(T(9, 7, 8), "c"));
    }

    [TestMethod]
    public void TheHoursOfASectionWithAnAmPmSymbol_AreOfATwelveHourClock()
    {
        Assert.AreEqual("12 AM", Formatted(T(0, 0, 0), "h AM/PM"));
        Assert.AreEqual("12 PM", Formatted(T(12, 0, 0), "h AM/PM"));
        Assert.AreEqual("0", Formatted(T(0, 0, 0), "h"));
    }

    [TestMethod]
    public void ADate_IsWrittenToTheNearestSecond()
        => Assert.AreEqual("00:00:01", Formatted(V(new VBDateValue(0.6 / 86400)), "hh:nn:ss"));

    [TestMethod]
    public void TheWeek_CountsByFirstDayOfWeekAndFirstWeekOfYear()
    {
        var friday = D(2024, 3, 15);
        Assert.AreEqual("6", TextOf(Module().Format(friday, V("w"))));
        Assert.AreEqual("5", TextOf(Module().Format(friday, V("w"), VBDayOfWeek.VBMonday)));
        Assert.AreEqual("1", TextOf(Module().Format(D(2021, 1, 1), V("ww"))));
        Assert.AreEqual("53", TextOf(Module().Format(D(2021, 1, 1), V("ww"), VBDayOfWeek.VBMonday, VBFirstWeekOfYear.VBFirstFourDays)));
        Assert.AreEqual("5", TextOf(Module(1036).Format(friday, V("w"), VBDayOfWeek.VBUseSystemDayOfWeek)), "fr-FR's week begins on Monday");
    }

    [TestMethod]
    [DataRow("@@@@@", "abc", "  abc")]
    [DataRow("&&&&&", "abc", "abc")]
    [DataRow("!@@@@@", "abc", "abc  ")]
    [DataRow("@@", "abcdef", "abcdef")]
    [DataRow("!@@", "abcdef", "abcdef")]
    [DataRow("@@@-@@@-@@@@", "5551234567", "555-123-4567")]
    [DataRow("<", "HELLO", "hello")]
    [DataRow(">", "This is it", "THIS IS IT")]
    [DataRow(">@@@", "abc", "ABC")]
    [DataRow("\"[\"@\"]\"", "x", "[x]")]
    public void UserDefinedStringFormats(string format, string text, string expected)
        => Assert.AreEqual(expected, Formatted(V(text), format));

    [TestMethod]
    public void AStringFormat_WritesAnyValueAsItsString_AndAZeroLengthOneByItsSecondSection()
    {
        Assert.AreEqual("12.5", Formatted(V(12.5), "@"));
        Assert.AreEqual("empty", Formatted(V(string.Empty), "@;\"empty\""));
        Assert.AreEqual("empty", Formatted(VEmpty, "@;\"empty\""));
    }

    [TestMethod]
    public void TheRegionalSettings_AreTheEnvironments()
    {
        Assert.AreEqual("1 234 567,89", Formatted(V(1234567.891), "#,##0.00", lcid: 1036).Replace('\u202F', ' ').Replace('\u00A0', ' '));
        Assert.AreEqual("1.234.567,89", Formatted(V(1234567.891), "#,##0.00", lcid: 1031));
        Assert.AreEqual("15.03.2024", Formatted(D(2024, 3, 15), "dd/mm/yyyy", lcid: 1031));
        Assert.AreEqual("März", Formatted(D(2024, 3, 15), "mmmm", lcid: 1031));
        Assert.AreEqual("12,34,567", Formatted(V(1234567), "#,##0", lcid: 1081), "hi-IN groups by 3 then 2");
        Assert.AreEqual("2024", Formatted(D(2024, 3, 15), "yyyy", lcid: 1054), "th-TH writes its dates in the Gregorian calendar");
    }

    [TestMethod]
    public void UnderTheHijriCalendar_TheDateSymbolsCountInIt()
    {
        var session = RuntimeSessionComposer.Compose(new RuntimeEnvironmentProfile(Is64Bit: true, EnUS, 1252, SupportsOptionCompareDatabase: false), new NoSymbols());
        session.Clock.Calendar = VBCalendar.VBCalHijri;
        var module = new StdStrings(session);
        var date = D(2024, 3, 15);

        Assert.AreEqual("6/9/1445", TextOf(module.Format(date, V("d/m/yyyy"))));
        var month = TextOf(module.Format(date, V("mmm")));
        Assert.AreEqual(month, TextOf(module.Format(date, V("mmmm"))), "Hijri month names have no abbreviations");
        Assert.AreEqual("3/15/2024", TextOf(module.Format(date)), "without a format, a Let-coercion's Gregorian date");
        Assert.AreEqual((int)VBRuntimeErrorId.InvalidProcedureCallOrArgument, ErrorOf(module.Format(D(600, 1, 1), V("yyyy"))));
    }

    [TestMethod]
    public void Errors()
    {
        Assert.AreEqual((int)VBRuntimeErrorId.InvalidUseOfNull, ErrorOf(Module().Format(V(1), VNull)));
        Assert.AreEqual((int)VBRuntimeErrorId.Overflow, ErrorOf(Module().Format(V(1e10), V("yyyy"))));
        Assert.AreEqual((int)VBRuntimeErrorId.InvalidProcedureCallOrArgument, ErrorOf(Module().Format(V(1), V("0"), (VBDayOfWeek)8)));
        Assert.AreEqual((int)VBRuntimeErrorId.InvalidProcedureCallOrArgument, ErrorOf(Module().Format(V(1), V("0"), VBDayOfWeek.VBSunday, (VBFirstWeekOfYear)4)));
        Assert.AreEqual((int)VBRuntimeErrorId.TypeMismatch, ErrorOf(Module().Format(VMissing, V("0"))));
        Assert.AreEqual((int)VBRuntimeErrorId.TypeMismatch, ErrorOf(Module().Format(V(new VBErrorValue(5)), V("0"))));
        Assert.AreEqual("10000000000", Formatted(V(1e10), "0"), "a number section takes any number");
    }

    [TestMethod]
    public void AFormat_IsCutTo257Characters()
        => Assert.AreEqual(new string('x', 256) + "5", Formatted(V(5), new string('x', 256) + "0yyyy"), "the year symbols past the cut would make it a date format");

    [TestMethod]
    public void FormatString_OfNull_IsAString()
    {
        Assert.AreEqual(string.Empty, Module().FormatString(VNull, V("0")).Result!.Value);
        Assert.AreEqual("nil", Module().FormatString(VNull, V("0;0;0;\"nil\"")).Result!.Value);
    }

    [TestMethod]
    public void Format_FromSource()
    {
        CollectionAssert.AreEqual(new[] { "1,234.50", "", "007", "HELLO", "2024-03-05" }, Run(
            "Debug.Print Format(1234.5, \"#,##0.00\")",
            "Debug.Print Format(Null, \"0\")",
            "Debug.Print Format$(7, \"000\")",
            "Debug.Print Format(\"hello\", \">\")",
            "Debug.Print Format(#3/5/2024#, \"yyyy-mm-dd\", vbMonday, vbFirstFourDays)"));
    }

    private sealed class NoSymbols : ISymbolProvider
    {
        public IEnumerable<Symbol> ProvideSymbols() => [];
    }
}
