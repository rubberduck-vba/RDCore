using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.IO.Abstractions.TestingHelpers;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// How <c>Input #</c> reads a number that is written without quotes (<strong>MS-VBAL §5.4.5.10</strong>): where it ends, the type a <c>Variant</c> gets, and
/// what a text with no number is. Each program writes its file, in memory, and runs in the interpreter and in compiled code alike. The expected values are
/// what MS-VBA gave (recorded in Excel 16.0, build 20625), except where a test says otherwise.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.5.10 Input")]
public sealed class InputNumberTests
{
    [TestMethod]
    public async Task AVariantGetsAWholeNumberInTheSmallestTypeThatHoldsIt()
        => await AssertReadsAsync("Variant", "\"-\"",
            ("7", "Integer 7 0"), (" 7 ", "Integer 7 0"), ("-7", "Integer -7 0"), ("+7", "Integer 7 0"), ("0", "Integer 0 0"), ("-0", "Integer 0 0"),
            ("007", "Integer 7 0"), ("5.", "Integer 5 0"), ("1.0", "Integer 1 0"), ("-32768", "Integer -32768 0"),
            ("32768", "Long 32768 0"), ("-32769", "Long -32769 0"), ("40000", "Long 40000 0"),
            ("2147483648", "Double 2147483648 0"), ("-2147483649", "Double -2147483649 0"), ("999999999999999", "Double 999999999999999 0"),
            ("100000000000000", "Double 100000000000000 0"), ("1000000000000000", "Decimal 1000000000000000 0"),
            ("10000000000000000000", "Decimal 10000000000000000000 0"), ("1000000000000000.0", "Decimal 1000000000000000 0"),
            ("0000000000000000007", "Integer 7 0"), ("1.000000", "Integer 1 0"), ("1.0000000000000000000000000000001", "Integer 1 0"),
            ("79228162514264337593543950335", "Decimal 79228162514264337593543950335 0"),
            ("1234567890123456", "Decimal 1234567890123456 0"), ("9007199254740993", "Decimal 9007199254740993 0"),
            ("9223372036854775808", "Decimal 9223372036854775808 0"), ("99999999999999999999", "Decimal 99999999999999999999 0"),
            ("79228162514264337593543950336", "Double 7.92281625142643E+28 0"));

    [TestMethod]
    public async Task AVariantGetsAFractionAsACurrency_OrAsADecimalWhenACurrencyIsNotExactlyIt()
        => await AssertReadsAsync("Variant", "\"-\"",
            ("1.5", "Currency 1.5 0"), ("1.50", "Currency 1.5 0"), (".5", "Currency 0.5 0"), ("-1.5", "Currency -1.5 0"), ("1.2345", "Currency 1.2345 0"),
            ("123456789012345.67", "Currency 123456789012345.67 0"), ("922337203685477.5", "Currency 922337203685477.5 0"),
            ("922337203685478.5", "Decimal 922337203685478.5 0"), ("1.23456", "Decimal 1.23456 0"), ("0.00001", "Decimal 0.00001 0"),
            ("3.14159265358979", "Decimal 3.14159265358979 0"), ("0.1234567890123456789012", "Decimal 0.1234567890123456789012 0"),
            ("1.50000", "Currency 1.5 0"), ("-922337203685477.5808", "Currency -922337203685477.5808 0"),
            ("922337203685477.5808", "Decimal 922337203685477.5808 0"), ("1000000000000000.5", "Decimal 1000000000000000.5 0"),
            ("12345678901234567890.5", "Decimal 12345678901234567890.5 0"),
            ("0.12345678901234567890123456789012", "Decimal 0.1234567890123456789012345679 0"));

    [TestMethod]
    public async Task AVariantGetsANumberWithAnExponentAsADouble_AndOneNoDoubleHoldsAsText()
        => await AssertReadsAsync("Variant", "\"-\"",
            ("1e3", "Double 1000 0"), ("1d2", "Double 100 0"), ("1E3", "Double 1000 0"), ("1D2", "Double 100 0"), ("1.5e0", "Double 1.5 0"),
            ("1e-2", "Double 0.01 0"), ("1e0", "Double 1 0"), ("0e5", "Double 0 0"), ("1.5d0", "Double 1.5 0"), ("1e-400", "Double 0 0"),
            ("1e400", "String 1e400 0"));

    // a suffix whose type doesn't hold the number, or not exactly, leaves it text; what follows a suffix is ignored.
    [TestMethod]
    public async Task AVariantGetsTheTypeASuffixSays()
        => await AssertReadsAsync("Variant", "\"-\"",
            ("5%", "Integer 5 0"), ("5&", "Long 5 0"), ("5!", "Single 5 0"), ("5#", "Double 5 0"), ("5@", "Currency 5 0"), ("5^", "LongLong 5 0"),
            ("1.5!", "Single 1.5 0"), ("1e3!", "Single 1000 0"), ("1e3&", "Long 1000 0"), ("5%%", "Integer 5 0"), ("5&7", "Long 5 0"),
            ("40000%", "String 40000% 0"), ("3000000000&", "String 3000000000& 0"), ("1.5%", "String 1.5% 0"), ("1.5&", "String 1.5& 0"),
            ("1.5^", "String 1.5^ 0"), ("1.23456@", "String 1.23456@ 0"));

    // &HFFFFFFFF is an Integer, as its value is, and &H123456789 the Integer of its low 16 bits.
    [TestMethod]
    public async Task AVariantGetsAHexadecimalOrOctalNumber_AsAnIntegerOrALong()
        => await AssertReadsAsync("Variant", "\"-\"",
            ("&H1F", "Integer 31 0"), ("&hff", "Integer 255 0"), ("&O17", "Integer 15 0"), ("&HFFFF", "Integer -1 0"), ("&HFFFFFFFF", "Integer -1 0"),
            ("&H12345", "Long 74565 0"), ("&H80000000", "Long -2147483648 0"), ("&H123456789", "Integer 26505 0"),
            ("&HFFFFFFFFFFFFFFFFF", "String &HFFFFFFFFFFFFFFFFF 0"), ("&HFG", "Integer 15 0"), ("&O18", "Integer 1 0"), ("-&H1F", "String -&H1F 0"),
            ("&H1F%", "Integer 31 0"), ("&HFFFF%", "Integer -1 0"), ("&HFFFF&", "Long 65535 0"), ("&HFFFF!", "Single 65535 0"),
            ("&HFFFF^", "LongLong 65535 0"));

    // error 13 when the suffix's type doesn't hold the number exactly, and 6 when it is out of its range.
    [TestMethod]
    public async Task ALongGetsTheNumberOfTheSuffixsType_Converted()
        => await AssertReadsAsync("Long", "-5",
            ("40000%", "Long -5 6"), ("3000000000&", "Long -5 6"), ("1.5%", "Long -5 13"), ("1.5&", "Long -5 13"), ("1.5^", "Long -5 13"),
            ("1.23456@", "Long -5 13"), ("1.5!", "Long 2 0"), ("1e3&", "Long 1000 0"), ("1e3!", "Long 1000 0"), ("5%%", "Long 5 0"), ("5&7", "Long 5 0"));

    // &HFFFF is the Integer -1 and &HFFFF& the Long 65535, as in code.
    [TestMethod]
    public async Task ALongGetsAHexadecimalOrOctalNumber_AsValReadsIt()
        => await AssertReadsAsync("Long", "-5",
            ("&HFFFF", "Long -1 0"), ("&HFFFF%", "Long -1 0"), ("&H1F%", "Long 31 0"), ("&HFFFF!", "Long 65535 0"), ("&HFFFF^", "Long 65535 0"),
            ("&H12345", "Long 74565 0"), ("&H80000000", "Long -2147483648 0"), ("&H123456789", "Long 591751049 0"),
            ("&HFFFFFFFFFFFFFFFFF", "Long -5 6"), ("&HFG", "Long 15 0"), ("&O18", "Long 1 0"), ("&hff", "Long 255 0"), ("-&H1F", "Long 0 0"),
            ("&H", "Long 0 0"));

    // the number is the one CDbl and CSng make of the text.
    [TestMethod]
    public async Task ADoubleAndASingleGetTheNumberTheConversionFunctionsMake()
        => await AssertPrintsAsync(string.Concat(Enumerable.Repeat("True True 0;", 12)),
            "    Dim d As Double, f As Single, k As Variant, r As String",
            "    For Each k In Array(\"0.1\", \"1.23456\", \"3.14159265358979\", \"0.30000000000000004\", \"1.7976931348623157\", \"9007199254740993\","
                + " \"1234567890.12345678\", \"4.35e2\", \"3e-1\", \"1.005\", \"16777217\", \"0.1234567890123456789\")",
            "        Open P For Output As #1: Print #1, k: Print #1, k: Close #1",
            "        Open P For Input As #1: Input #1, d, f: Close #1",
            "        r = r & (d = CDbl(k)) & \" \" & (f = CSng(k)) & \" \" & (d - CDbl(k)) & \";\"",
            "    Next",
            "    Debug.Print r");

    [TestMethod]
    public async Task AVariantGetsTheNumberItsTextStartsWith_AndAllOfATextThatStartsWithNone()
        => await AssertReadsAsync("Variant", "\"-\"",
            ("12abc,7", "Integer 12 0"), ("1-", "Integer 1 0"), ("-5-6", "Integer -5 0"), ("1.2.3", "Currency 1.2 0"), ("1e", "Integer 1 0"),
            ("1e+", "Integer 1 0"), ("1d", "Integer 1 0"), ("12/31/1999", "Integer 12 0"), ("10:30", "Integer 10 0"), ("1'000", "Integer 1 0"),
            ("1_000", "Integer 1 0"), ("5 %", "Integer 5 0"), ("1 2", "Integer 1 0"), ("7\t", "Integer 7 0"), ("\t7", "Integer 7 0"), ("7\tx", "Integer 7 0"),
            ("abc", "String abc 0"), ("True", "String True 0"), ("$5", "String $5 0"), ("(5)", "String (5) 0"), ("&H", "String &H 0"), (".", "String . 0"),
            ("+", "String + 0"), ("-", "String - 0"), ("..5", "String ..5 0"), ("- 5", "String - 5 0"), ("e5,7", "String e5 0"), ("\"7\"", "String 7 0"));

    // a blank ends the item of a numeric variable, and the next item starts after it; other text after the number is dropped.
    [TestMethod]
    public async Task ANumericVariablesItemEndsAtABlank()
    {
        await AssertLeavesAsync("Double",
            ("1 2", "1 [2]"), ("12abc,7", "12 [7]"), ("1e3 5", "1000 [5]"), ("1d2 5", "100 [5]"), ("-5-6", "-5 nothing"), ("+5 6", "5 [6]"),
            ("1.2.3", "1.2 nothing"), ("- 5", "0 [5]"), ("e5,7", "0 [7]"), ("&H1F 5", "31 [5]"), ("5% 6", "5 [6]"));
        await AssertLeavesAsync("Long",
            ("abc def,9", "0 [def,9]"), ("12abc def,9", "12 [def,9]"), ("5 %,9", "5 [%,9]"), ("7\t8,9", "7 [8,9]"), ("- 5,9", "0 [5,9]"),
            ("1e400 5,9", "-9 6 [5,9]"), ("$5 6,9", "0 [6,9]"), ("7 ,9", "7 [9]"), ("abc ,9", "0 [9]"));
    }

    // so does the item of a Variant that starts with a number; one that doesn't goes on to its comma.
    [TestMethod]
    public async Task AVariantsItemEndsAtABlankWhenItStartsWithANumber_AndAtItsCommaOtherwise()
        => await AssertLeavesAsync("Variant",
            ("abc def,9", "abc def [9]"), ("12abc def,9", "12 [def,9]"), ("5 %,9", "5 [%,9]"), ("7\t8,9", "7 [8,9]"), ("- 5,9", "- 5 [9]"),
            ("1e400 5,9", "1e400 5 [9]"), ("$5 6,9", "$5 6 [9]"), ("7 ,9", "7 [9]"), ("abc ,9", "abc [9]"));

    [TestMethod]
    public async Task NumbersSeparatedBySpaces_AreSuccessiveItems()
        => await AssertPrintsAsync("1 2 Integer 1 Integer 2",
            "    Dim x As Long, y As Long, v As Variant, w As Variant",
            "    Open P For Output As #1: Print #1, \" 1  2 \": Close #1",
            "    Open P For Input As #1: Input #1, x, y: Close #1",
            "    Open P For Input As #1: Input #1, v, w: Close #1",
            "    Debug.Print x & \" \" & y & \" \" & TypeName(v) & \" \" & v & \" \" & TypeName(w) & \" \" & w");

    [TestMethod]
    public async Task ANumericVariableGetsTheNumberConverted_ZeroForATextWithNone_AndError6WhenItIsTooLarge()
    {
        await AssertReadsAsync("Integer", "-5",
            ("7", "Integer 7 0"), ("1.5", "Integer 2 0"), ("2.5", "Integer 2 0"), ("abc", "Integer 0 0"), ("40000", "Integer -5 6"),
            ("&HFFFF", "Integer -1 0"));
        await AssertReadsAsync("Byte", "5", ("7", "Byte 7 0"), ("-1", "Byte 5 6"), ("300", "Byte 5 6"), ("abc", "Byte 0 0"));
        await AssertReadsAsync("Currency", "-5",
            ("1.23456", "Currency 1.2346 0"), ("922337203685477.5807", "Currency 922337203685477.5807 0"));
        await AssertReadsAsync("LongLong", "-5", ("9007199254740993", "LongLong 9007199254740993 0"));
        await AssertReadsAsync("Long", "-1", ("3000000000", "Long -1 6"), ("12abc", "Long 12 0"));
        await AssertReadsAsync("Double", "-1",
            ("1e400", "Double -1 6"), ("1.5", "Double 1.5 0"), ("$5", "Double 0 0"), ("(5)", "Double 0 0"), ("\"$5\"", "Double 0 0"), ("&H10", "Double 16 0"));
    }

    // 1 and 0 included: only #TRUE# and a number with a suffix or a radix make a Boolean True.
    [TestMethod]
    public async Task ABooleanRefusesADecimalNumber_AndConvertsOneWithASuffixOrARadix()
    {
        await AssertReadsAsync("Boolean", "True",
            ("#TRUE#", "Boolean True 0"), ("#FALSE#", "Boolean False 0"), ("1", "Boolean True 6"), ("0", "Boolean True 6"), ("-1", "Boolean True 6"),
            ("1.5", "Boolean True 6"), ("1e2", "Boolean True 6"), ("12abc", "Boolean True 6"), ("&H1", "Boolean True 0"), ("5%", "Boolean True 0"),
            ("abc", "Boolean False 0"), ("$5", "Boolean False 0"), ("- 5", "Boolean False 0"), ("True", "Boolean False 0"), ("TRUE", "Boolean False 0"));
        await AssertReadsAsync("Boolean", "False",
            ("1", "Boolean False 6"), ("0", "Boolean False 6"), ("-1", "Boolean False 6"), ("1.5", "Boolean False 6"), ("1e2", "Boolean False 6"),
            ("12abc", "Boolean False 6"), ("&H1", "Boolean True 0"), ("5%", "Boolean True 0"), ("abc", "Boolean False 0"), ("True", "Boolean False 0"));
    }

    // every kind of target reads a number the same way: an Enum is a Long, and a LongPtr the type it is an alias of. Follows from the types above.
    [TestMethod]
    public async Task EveryKindOfTargetReadsTheNumberAnItemStartsWith()
        => await AssertPrintsAsync("12 12 12 Integer Integer", [
                "Private Enum TColor", "    Red = 1", "End Enum",
                "Private Type TRec", "    N As Long", "    V As Variant", "End Type"],
            "    Dim e As TColor, q As LongPtr, t As TRec, a(1) As Variant",
            "    Open P For Output As #1: Print #1, \"12abc,12abc,12abc,12abc,12abc\": Close #1",
            "    Open P For Input As #1: Input #1, e, q, t.N, t.V, a(1): Close #1",
            "    Debug.Print e & \" \" & q & \" \" & t.N & \" \" & TypeName(t.V) & \" \" & TypeName(a(1))");

    // Write # writes a point whatever the settings, and Input # reads one.
    [TestMethod]
    public async Task ThePointIsTheDecimalSign_WhateverTheRegionalSettings()
        => await AssertPrintsAsync("True Currency True", [],
            RegionalSettings.Default with { DecimalSymbol = ",", DigitGroupingSymbol = "." },
            "    Dim d As Double, v As Variant",
            "    Open P For Output As #1: Print #1, \"1.5 1.5\": Close #1",
            "    Open P For Input As #1: Input #1, d, v: Close #1",
            "    Debug.Print (d = 3 / 2) & \" \" & TypeName(v) & \" \" & (v = 3 / 2)");

    // the low 16 bits with their sign, or the low 32 bits, converted to the variable's type.
    [TestMethod]
    [DataRow("Double", "591751049", DisplayName = "Double")]
    [DataRow("Single", "5.91751E+08", DisplayName = "Single")]
    [DataRow("Currency", "591751049", DisplayName = "Currency")]
    [DataRow("LongLong", "591751049", DisplayName = "LongLong")]
    [DataRow("LongPtr", "591751049", DisplayName = "LongPtr")]
    [DataRow("Integer", "-9 6", DisplayName = "Integer: 32 bits are too large")]
    public async Task AHexadecimalNumber_IsTheIntegerOrTheLongItsLowBitsAre(string type, string low32Bits)
        => await AssertLeavesAsync(type,
            ("&HFFFF", "-1 nothing"), ("&H1F", "31 nothing"), ("&H8000", "-32768 nothing"), ("&H123456789", $"{low32Bits} nothing"),
            ("&HFFFFFFFF", "-1 nothing"));

    [TestMethod]
    public async Task AByteRefusesAHexadecimalNumberThatIsNegativeOrTooLarge()
        => await AssertReadsAsync("Byte", "5",
            ("&HFFFF", "Byte 5 6"), ("&H1F", "Byte 31 0"), ("&H8000", "Byte 5 6"), ("&H123456789", "Byte 5 6"), ("&HFFFFFFFF", "Byte 5 6"));

    // the error is the suffix's, whatever the variable's type.
    [TestMethod]
    [DataRow("Double", "1.5 nothing", "65535 nothing", DisplayName = "Double")]
    [DataRow("Integer", "2 nothing", "-9 6 nothing", DisplayName = "Integer")]
    [DataRow("Currency", "1.5 nothing", "65535 nothing", DisplayName = "Currency")]
    public async Task ANumberWithASuffix_IsReadAsItsTypeAndThenConverted(string type, string single, string longNumber)
        => await AssertLeavesAsync(type,
            ("40000%", "-9 6 nothing"), ("3000000000&", "-9 6 nothing"), ("1.5%", "-9 13 nothing"), ("1.23456@", "-9 13 nothing"), ("1.5!", single),
            ("1e3&", "1000 nothing"), ("&HFFFF%", "-1 nothing"), ("&HFFFF&", longNumber));

    [TestMethod]
    [DataRow("Double")]
    [DataRow("Integer")]
    [DataRow("Currency")]
    public async Task AnExponentTooLargeForTheType_IsError6_AndOneTooLongToRead_MakesTheNumberZero(string type)
        => await AssertLeavesAsync(type,
            ("1e400", "-9 6 nothing"), ("1e-400", "0 nothing"), ("1e99999999999", "0 nothing"), ("1e-99999999999", "0 nothing"));

    // each text, on a line of its own file, read into a variable of the type that holds the initial value: the type and the value it has then, and the error.
    private static Task AssertReadsAsync(string type, string initial, params (string Text, string Expected)[] rows)
        => AssertPrintsAsync(string.Concat(rows.Select(row => $"{{{Shown(row.Text)}}} {row.Expected};")),
            $"    Dim t As {type}, k As Variant, e As Long, r As String",
            "    On Error Resume Next",
            $"    For Each k In Array({string.Join(", ", rows.Select(row => Literal(row.Text)))})",
            "        Open P For Output As #1: Print #1, k: Close #1",
            $"        t = {initial}: Err.Clear",
            "        Open P For Input As #1: Input #1, t: e = Err.Number: Close #1",
            "        r = r & \"{\" & Replace(k, vbTab, \"<TAB>\") & \"} \" & TypeName(t) & \" \" & t & \" \" & e & \";\"",
            "    Next",
            "    Debug.Print r");

    // the value, the error when there is one, and what is left of the line for the next statement that reads the file.
    private static Task AssertLeavesAsync(string type, params (string Text, string Expected)[] rows)
        => AssertPrintsAsync(string.Concat(rows.Select(row => $"{{{Shown(row.Text)}}} {row.Expected};")),
            $"    Dim t As {type}, k As Variant, e As String, l As String, r As String",
            "    On Error Resume Next",
            $"    For Each k In Array({string.Join(", ", rows.Select(row => Literal(row.Text)))})",
            "        Open P For Output As #1: Print #1, k: Close #1",
            "        t = -9: e = \"\": Err.Clear",
            "        Open P For Input As #1: Input #1, t",
            "        If Err.Number <> 0 Then e = \" \" & Err.Number",
            "        If EOF(1) Then",
            "            l = \"nothing\"",
            "        Else",
            "            Line Input #1, l: l = \"[\" & l & \"]\"",
            "        End If",
            "        Close #1",
            "        r = r & \"{\" & Replace(k, vbTab, \"<TAB>\") & \"} \" & t & e & \" \" & l & \";\"",
            "    Next",
            "    Debug.Print r");

    private static string Shown(string text) => text.Replace("\t", "<TAB>");

    // the text as a VBA expression.
    private static string Literal(string text) => $"\"{text.Replace("\"", "\"\"").Replace("\t", "\" & vbTab & \"")}\"";

    private static Task AssertPrintsAsync(string expected, params string[] body) => AssertPrintsAsync(expected, [], null, body);

    private static Task AssertPrintsAsync(string expected, string[] declarations, params string[] body)
        => AssertPrintsAsync(expected, declarations, null, body);

    // the body of Main run in both engines, the name of its file being the constant P: what each prints, or how it ends, is in the message of a failure.
    private static async Task AssertPrintsAsync(string expected, string[] declarations, RegionalSettings? regional, params string[] body)
    {
        var source = Program(["Private Const P As String = \"input-number.dat\"", .. declarations, "Public Sub Main()", .. body, "End Sub"]);
        var interpreted = await RunAsync(source, VBExecutionEngine.Interpreter, regional ?? RegionalSettings.Default);
        CompiledExecutionTests.RequirePayloads();
        var compiled = await RunAsync(source, VBExecutionEngine.Compiled, regional ?? RegionalSettings.Default);

        var message = $"expected: {expected}; interpreter: {interpreted}; compiled: {compiled}";
        StringAssert.Contains(interpreted, $"Completed | {expected} |", message);
        StringAssert.Contains(compiled, $"Completed | {expected} |", message);
    }

    private static async Task<string> RunAsync(string program, VBExecutionEngine engine, RegionalSettings regional)
    {
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        // the program's file is in memory, in a directory of its own that is the session's current one.
        var disk = new MockFileSystem(new Dictionary<string, MockFileData>(), OperatingSystem.IsWindows() ? @"C:\" : "/");
        await ModuleWorkspace.InspectAsync([], program, (_, run, _) =>
        {
            observed = Observed(run);
            return Task.CompletedTask;
        }, engine: engine, environment: profile => profile with { RegionalSettings = regional }, sessionFileSystem: disk);
        return observed;
    }
}
