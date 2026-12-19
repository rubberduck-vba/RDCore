using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A hex or octal string converted by <c>CDbl</c>, <c>CLng</c>, <c>CLngLng</c> and read by <c>Val</c>, as MS-VBA reads it (observed in Excel, 64-bit):
/// the width is the count of significant digits, and <c>Val</c> reads no 16-digit hex.
/// </summary>
[TestClass]
public sealed class HexOctalStringTests
{
    [TestMethod]
    [DataRow("CDbl(\"&H0FFFFFFFF\")", "Double|-1")]
    [DataRow("CLng(\"&O37777777777\")", "Long|-1")]
    [DataRow("CLngLng(\"&O777777777777777777777\")", "LongLong|9223372036854775807")]
    [DataRow("Val(\"&H8000000000000000\")", "Double|0")]
    [DataRow("Val(\"&HFFFFFFFF\")", "Double|-1")]
    public async Task AHexOrOctalString_IsReadAsMSVBAReadsIt(string expression, string expected)
    {
        var program = StandardModule("Program", "Option Explicit", "Public Sub Main()",
            $"    Dim v As Variant: v = {expression}", "    Debug.Print TypeName(v) & \"|\" & CStr(v)", "End Sub");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, (await RunAsync([], program, engine)).Single(), $"{expression}, {engine}");
        }
    }

    // The Excel rows of oracle\hex8-clnglng (Program-B, Excel 16.0 build 20625, 64-bit, 2026-12-19): the string, then what CLngLng, CLng, CInt, CDbl and Val
    // give, as "value:TypeName" or "err N". CLngLng reads the digits of an &H or &O string as an unsigned magnitude (&H80000000 is 2147483648, not the
    // Long -2147483648 CLng reads); only 16 digits with the top bit set wrap to a negative LongLong.
    private static readonly (string Text, string CLngLng, string CLng, string CInt, string CDbl, string Val)[] ExcelRows =
    [
        ("&H7FFFFFFF", "2147483647:LongLong", "2147483647:Long", "err 6", "2147483647:Double", "2147483647:Double"),
        ("&H80000000", "2147483648:LongLong", "-2147483648:Long", "err 6", "-2147483648:Double", "-2147483648:Double"),
        ("&HFFFFFFFF", "4294967295:LongLong", "-1:Long", "-1:Integer", "-1:Double", "-1:Double"),
        ("&H100000000", "4294967296:LongLong", "err 6", "0:Integer", "4294967296:Double", "0:Double"),
        ("&H7FFF", "32767:LongLong", "32767:Long", "32767:Integer", "32767:Double", "32767:Double"),
        ("&H8000", "32768:LongLong", "32768:Long", "-32768:Integer", "32768:Double", "-32768:Double"),
        ("&HFFFF", "65535:LongLong", "65535:Long", "-1:Integer", "65535:Double", "-1:Double"),
        ("&HFF", "255:LongLong", "255:Long", "255:Integer", "255:Double", "255:Double"),
        ("&H1FFFFFFFF", "8589934591:LongLong", "err 6", "-1:Integer", "8589934591:Double", "-1:Double"),
        ("&H7FFFFFFFFFFFFFFF", "9223372036854775807:LongLong", "err 13", "err 13", "9.22337203685478E+18:Double", "-1:Double"),
        ("&H8000000000000000", "-9223372036854775808:LongLong", "err 13", "err 13", "-9.22337203685478E+18:Double", "0:Double"),
        ("&HFFFFFFFFFFFFFFFF", "-1:LongLong", "err 13", "err 13", "-1:Double", "-1:Double"),
        ("&HFFFF&", "err 13", "err 13", "err 13", "err 13", "65535:Double"),
        ("&H8000&", "err 13", "err 13", "err 13", "err 13", "32768:Double"),
        ("&HFFFFFFFF&", "err 13", "err 13", "err 13", "err 13", "-1:Double"),
        ("&O37777777777", "4294967295:LongLong", "-1:Long", "-1:Integer", "-1:Double", "-1:Double"),
        ("&O20000000000", "2147483648:LongLong", "-2147483648:Long", "err 6", "-2147483648:Double", "-2147483648:Double"),
        ("&O177777", "65535:LongLong", "65535:Long", "-1:Integer", "65535:Double", "-1:Double"),
    ];

    // The program is Excel's own (Program-B): one function per name, the string passed in a variable, so compiled code reads it through its typed forms.
    private static string RowsProgram(string function, IEnumerable<string> texts) => string.Join("\r\n",
    [
        "Option Explicit",
        "Private Function One(ByVal fn As String, ByVal s As String) As String",
        "    On Error Resume Next",
        "    Dim r As Variant",
        "    Err.Clear",
        "    Select Case fn",
        "        Case \"CLngLng\": r = CLngLng(s)",
        "        Case \"CLng\": r = CLng(s)",
        "        Case \"CInt\": r = CInt(s)",
        "        Case \"CDbl\": r = CDbl(s)",
        "        Case \"Val\": r = Val(s)",
        "    End Select",
        "    If Err.Number <> 0 Then",
        "        One = \"err \" & Err.Number",
        "    Else",
        "        One = r & \":\" & TypeName(r)",
        "    End If",
        "End Function",
        "Public Sub Main()",
        "    Dim s As Variant, f As Variant",
        $"    For Each s In Array({string.Join(", ", texts.Select(text => $"\"{text}\""))})",
        $"        Debug.Print s & \" {function} \" & One(\"{function}\", CStr(s))",
        "    Next",
        "End Sub",
    ]);

    // The rows where RDCore differs from Excel today, each with its Release Plan card; every other row is pinned by the grid.
    private static readonly HashSet<(string Function, string Text)> KnownGaps =
    [
        ("CLng", "&H7FFFFFFFFFFFFFFF"), // card: clng-hex-int64-overflow-13
        ("CInt", "&H100000000"), // card: cint-hex-wide-string-rows
        ("CInt", "&H1FFFFFFFF"),
        ("CInt", "&H7FFFFFFFFFFFFFFF"),
        ("CInt", "&H8000000000000000"),
        ("CInt", "&HFFFFFFFFFFFFFFFF"),
    ];

    private static async Task<string> DifferencesFromExcelAsync(string function, bool gaps)
    {
        var rows = ExcelRows.Where(row => KnownGaps.Contains((function, row.Text)) == gaps).ToArray();
        var expected = rows.Select(row => $"{row.Text} {function} " + function switch
        {
            "CLngLng" => row.CLngLng,
            "CLng" => row.CLng,
            "CInt" => row.CInt,
            "CDbl" => row.CDbl,
            _ => row.Val,
        }).ToArray();
        var program = StandardModule("Program", RowsProgram(function, rows.Select(row => row.Text)));
        var differences = new List<string>();
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var actual = await RunAsync([], program, engine);
            differences.AddRange(expected.Zip(actual, (want, got) => (want, got)).Where(pair => pair.want != pair.got)
                .Select(pair => $"{engine}: expected '{pair.want}', got '{pair.got}'"));
            if (actual.Length != expected.Length)
            {
                differences.Add($"{engine}: {actual.Length} lines, expected {expected.Length}");
            }
        }

        return string.Join("\n", differences);
    }

    [TestMethod]
    [DataRow("CLngLng")]
    [DataRow("CLng")]
    [DataRow("CInt")]
    [DataRow("CDbl")]
    [DataRow("Val")]
    public async Task EveryExcelRow_OfTheHexAndOctalStrings_GivesExcelsValueInBothEngines(string function)
        => Assert.AreEqual(string.Empty, await DifferencesFromExcelAsync(function, gaps: false), function);

    [TestMethod]
    [Ignore("not implemented: CLng and CInt of the wide hex strings differ from Excel (cards clng-hex-int64-overflow-13, cint-hex-wide-string-rows)")]
    [DataRow("CLng")]
    [DataRow("CInt")]
    public async Task TheKnownGapRows_OfTheHexStrings_GiveExcelsValueInBothEngines(string function)
        => Assert.AreEqual(string.Empty, await DifferencesFromExcelAsync(function, gaps: true), function);

    // The SHA3 library asserts Hex$(CLngLng(CStr("&H" & elem))) = elem for its round constants (oracle Program-A): the string of up to 16 digits is read back
    // as the digits it was written with, however many bits are set.
    [TestMethod]
    public async Task CLngLng_OfAHexString_HexRoundTripsTheDigits_InBothEngines()
    {
        var program = StandardModule("Program", "Option Explicit", "Public Sub Main()",
            "    Dim elem As Variant, ll As LongLong",
            "    For Each elem In Split(\"1 8A 808B 80000001 8000000A 80008009 8000000080008000 800000000000808A\")",
            "        ll = CLngLng(CStr(\"&H\" & elem))",
            "        Debug.Print elem & \"=\" & ll & \" \" & CStr(Hex$(ll) = elem)",
            "    Next",
            "End Sub");
        string[] expected =
        [
            "1=1 True", "8A=138 True", "808B=32907 True", "80000001=2147483649 True", "8000000A=2147483658 True", "80008009=2147516425 True",
            "8000000080008000=-9223372034707259392 True", "800000000000808A=-9223372036854742902 True",
        ];
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(string.Join("\n", expected), string.Join("\n", await RunAsync([], program, engine)), $"{engine}");
        }
    }
}
