using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A hex or octal string converted by <c>CDbl</c>, <c>CLng</c>, <c>CLngLng</c> and read by <c>Val</c>, as MS-VBA reads it (observed in Excel, 64-bit):
/// the width is the count of significant digits, and <c>Val</c> reads no 16-digit hex.
/// </summary>
[TestClass]
public sealed partial class HexOctalStringTests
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

    // The rows observed in Excel (64-bit): the string, then what CLngLng, CLng, CInt, CDbl and Val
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

    // The program is the one run in Excel: one function per name, the string passed in a variable, so compiled code reads it through its typed forms.
    private static string RowsProgram(string function, IEnumerable<string> texts) => string.Join("\r\n",
    [
        "Option Explicit",
        "Private Function One(ByVal fn As String, ByVal s As String) As String",
        "    On Error Resume Next",
        "    Dim r As Variant, lv As Long, li As Integer, lb As Byte",
        "    Err.Clear",
        "    Select Case fn",
        "        Case \"CLngLng\": r = CLngLng(s)",
        "        Case \"CLng\": r = CLng(s)",
        "        Case \"CInt\": r = CInt(s)",
        "        Case \"CDbl\": r = CDbl(s)",
        "        Case \"Val\": r = Val(s)",
        "        Case \"CByte\": r = CByte(s)",
        "        Case \"LetLong\": lv = s: r = lv",
        "        Case \"LetInteger\": li = s: r = li",
        "        Case \"LetByte\": lb = s: r = lb",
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

    private static async Task<string> DifferencesFromExcelAsync(string function)
    {
        var expected = ExcelRows.Select(row => $"{row.Text} {function} " + function switch
        {
            "CLngLng" => row.CLngLng,
            "CLng" => row.CLng,
            "CInt" => row.CInt,
            "CDbl" => row.CDbl,
            _ => row.Val,
        }).ToArray();
        var program = StandardModule("Program", RowsProgram(function, ExcelRows.Select(row => row.Text)));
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
        => Assert.AreEqual(string.Empty, await DifferencesFromExcelAsync(function), function);

    // The rows observed in Excel (64-bit) for a hex or octal string Let to a variable of each type, and through CCur and CDec: "value", with " err N" after
    // it when the Let raised (the variable then still held 0). A Long, Double and Currency read the 8 digits as a Long (&H80000000 is -2147483648), a LongLong
    // as the magnitude they write, an Integer as the Long, which may not fit it; CCur and CDec read them as the Long, as the Double does.
    private static readonly (string Text, string LongLong, string Long, string Integer, string Double, string Currency, string CCur, string CDec)[] LetRows =
    [
        ("&H80000000", "2147483648", "-2147483648", "0 err 6", "-2147483648", "-2147483648", "-2147483648", "-2147483648:Decimal"),
        ("&HFFFFFFFF", "4294967295", "-1", "-1", "-1", "-1", "-1", "-1:Decimal"),
        ("&H8000", "32768", "32768", "-32768", "32768", "32768", "32768", "32768:Decimal"),
        ("&H100000000", "4294967296", "0 err 6", "0", "4294967296", "4294967296", "4294967296", "4294967296:Decimal"),
        ("&H7FFFFFFF", "2147483647", "2147483647", "0 err 6", "2147483647", "2147483647", "2147483647", "2147483647:Decimal"),
        ("&O20000000000", "2147483648", "-2147483648", "0 err 6", "-2147483648", "-2147483648", "-2147483648", "-2147483648:Decimal"),
    ];

    [TestMethod]
    public async Task AHexOrOctalString_LetToEachType_AndThroughCCurAndCDec_GivesExcelsValueInBothEngines()
    {
        var program = StandardModule("Program",
            "Option Explicit",
            "Public Sub Main()",
            "    Dim acc As String, s As Variant, ll As LongLong, l As Long, i As Integer, d As Double, c As Currency, v As Variant",
            "    On Error Resume Next",
            $"    For Each s In Array({string.Join(", ", LetRows.Select(row => $"\"{row.Text}\""))})",
            "        acc = s & \" \"",
            "        Err.Clear: ll = 0: ll = CStr(s): acc = acc & \"ll=\" & ll & IIf(Err.Number <> 0, \" err \" & Err.Number, \"\") & \" ; \"",
            "        Err.Clear: l = 0: l = CStr(s): acc = acc & \"l=\" & l & IIf(Err.Number <> 0, \" err \" & Err.Number, \"\") & \" ; \"",
            "        Err.Clear: i = 0: i = CStr(s): acc = acc & \"i=\" & i & IIf(Err.Number <> 0, \" err \" & Err.Number, \"\") & \" ; \"",
            "        Err.Clear: d = 0: d = CStr(s): acc = acc & \"d=\" & d & IIf(Err.Number <> 0, \" err \" & Err.Number, \"\") & \" ; \"",
            "        Err.Clear: c = 0: c = CStr(s): acc = acc & \"c=\" & c & IIf(Err.Number <> 0, \" err \" & Err.Number, \"\") & \" ; \"",
            "        Err.Clear: v = Empty: v = CCur(CStr(s)): acc = acc & \"CCur=\" & v & IIf(Err.Number <> 0, \" err \" & Err.Number, \"\") & \" ; \"",
            "        Err.Clear: v = Empty: v = CDec(CStr(s)): acc = acc & \"CDec=\" & v & \":\" & TypeName(v) & IIf(Err.Number <> 0, \" err \" & Err.Number, \"\")",
            "        Debug.Print acc",
            "    Next",
            "End Sub");
        var expected = LetRows.Select(row => $"{row.Text} ll={row.LongLong} ; l={row.Long} ; i={row.Integer} ; d={row.Double} ; c={row.Currency} ; "
            + $"CCur={row.CCur} ; CDec={row.CDec}").ToArray();
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(string.Join("\n", expected), string.Join("\n", await RunAsync([], program, engine)), $"{engine}");
        }
    }

    // The SHA3 library asserts Hex$(CLngLng(CStr("&H" & elem))) = elem for its round constants (the same in Excel): the string of up to 16 digits is read back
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
