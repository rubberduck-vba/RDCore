using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// The declared type <strong>MS-VBA</strong> gives a call of a function that MS-VBAL §6.1.2 declares <c>As Variant</c> (RD-VBAL §6.1.2.3, §6.1.2.10,
/// §6.1.2.11), shown by what overflows and by when the operands beside the call are read: each answer was recorded in MS-VBA, 64-bit. Each test is one
/// program, run by either engine.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2 VBA Standard Library")]
public sealed class LibraryResultTypeTests
{
    private const VBExecutionEngine Interpreter = VBExecutionEngine.Interpreter;
    private const VBExecutionEngine Compiled = VBExecutionEngine.Compiled;

    // the kinds of argument, each a function that returns one and makes md 5, which is 4 before each statement.
    private static readonly (string Kind, string Type, string Value)[] Kinds =
    [
        ("Byte", "Byte", "3"), ("Integer", "Integer", "3"), ("Long", "Long", "3"), ("LongLong", "LongLong", "3"), ("Single", "Single", "3"),
        ("Double", "Double", "3"), ("Currency", "Currency", "3"), ("Date", "Date", "3"), ("Boolean", "Boolean", "True"), ("String", "String", "\"3\""),
        ("Variant", "Variant", "CLng(3)"), ("Text", "Variant", "\"3\""), ("Decimal", "Variant", "CDec(3)"), ("Object", "Object", "New Host"),
    ];

    private static readonly string Givers = string.Join("\r\n", Kinds.Select(kind =>
        $"Private Function G{kind.Kind}() As {kind.Type}\r\n    md = 5\r\n    {(kind.Type is "Object" ? "Set " : "")}G{kind.Kind} = {kind.Value}\r\nEnd Function")
        .Prepend("Private md As Double"));

    // the result of a Double times the call: the Double is read after the call of a function of a number's type, and before the call of a Variant.
    [TestMethod]
    [DataRow(Interpreter, "Abs(#)", "15 15 15 15 15 15 15 15 5 15 12 12 12 12")]
    [DataRow(Compiled, "Abs(#)", "15 15 15 15 15 15 15 15 5 15 12 12 12 12")]
    [DataRow(Interpreter, "Int(#)", "15 15 15 15 15 15 15 15 -5 15 12 12 12 12")]
    [DataRow(Compiled, "Int(#)", "15 15 15 15 15 15 15 15 -5 15 12 12 12 12")]
    [DataRow(Interpreter, "Fix(#)", "15 15 15 15 15 15 15 15 -5 15 12 12 12 12")]
    [DataRow(Compiled, "Fix(#)", "15 15 15 15 15 15 15 15 -5 15 12 12 12 12")]
    [DataRow(Interpreter, "Sgn(#)", "5 5 5 5 5 5 5 5 -5 5 5 5 5 5")]
    [DataRow(Compiled, "Sgn(#)", "5 5 5 5 5 5 5 5 -5 5 5 5 5 5")]
    [DataRow(Interpreter, "InStr(#, \"3\")", "5 5 5 5 5 5 5 0 0 5 4 4 4 4")]
    [DataRow(Compiled, "InStr(#, \"3\")", "5 5 5 5 5 5 5 0 0 5 4 4 4 4")]
    public async Task ACallIsOfTheTypeOfItsArgument_AndAVariantOfAVariant(VBExecutionEngine engine, string call, string expected)
        => await AssertAsync(engine, Givers, "Dim x As Double", "md = 4", "x",
            [.. Kinds.Zip(expected.Split(' '), (kind, value) => ($"x = md * {call.Replace("#", $"G{kind.Kind}()")}", value))]);

    [TestMethod]
    [DataRow(Interpreter)]
    [DataRow(Compiled)]
    public async Task ACallGivenTexts_IsAVariantWhenOneOfTheTextsIs(VBExecutionEngine engine)
        => await AssertAsync(engine, Givers, "Dim x As Double", "md = 4", "x",
            ("x = md * Len(GString())", "5"),
            ("x = md * Len(GVariant())", "4"),
            ("x = md * LenB(GString())", "10"),
            ("x = md * LenB(GText())", "8"),
            ("x = md * InStr(\"33\", GLong())", "5"),
            ("x = md * InStr(\"33\", GVariant())", "4"),
            ("x = md * InStr(1, GString(), \"3\")", "5"),
            ("x = md * InStr(1, GVariant(), \"3\")", "4"),
            ("x = md * InStr(GLong(), \"333\", \"3\")", "15"),
            ("x = md * InStr(GVariant(), \"333\", \"3\")", "15"),
            ("x = md * InStr(1, \"333\", GString(), vbTextCompare)", "5"),
            ("x = md * InStr(1, \"333\", GText(), vbTextCompare)", "4"),
            ("x = md * InStr(1, \"333\", \"3\", GVariant() - 3)", "5"),
            ("x = md * InStrB(GString(), \"3\")", "5"),
            ("x = md * InStrB(GText(), \"3\")", "4"),
            ("x = md * StrComp(\"4\", GString())", "5"),
            ("x = md * StrComp(\"4\", GInteger())", "5"),
            ("x = md * StrComp(\"4\", GText())", "4"),
            ("x = md * StrComp(\"4\", GString(), vbTextCompare)", "5"),
            ("x = md * StrComp(\"4\", GText(), vbTextCompare)", "4"));

    [TestMethod]
    [DataRow(Interpreter)]
    [DataRow(Compiled)]
    public async Task ACallByAQualifiedName_IsTheVariantThatIsDeclared(VBExecutionEngine engine)
        => await AssertAsync(engine, Givers, "Dim x As Double, n As Integer, s As String, v As Variant", "md = 4 : n = 3 : s = \"3\"", "x",
            ("x = md * VBA.Abs(GInteger())", "12"),
            ("x = md * VBA.Int(GDouble())", "12"),
            ("x = md * VBA.Fix(GInteger())", "12"),
            ("x = md * VBA.Sgn(GInteger())", "4"),
            ("x = md * VBA.Len(GString())", "4"),
            ("v = VBA.Abs(n) + 32767 : x = v", "32770"),
            ("v = VBA.Strings.Len(s) + 2147483647 : x = v", "2147483648"),
            ("v = Strings.InStr(s, \"3\") + 2147483647 : x = v", "2147483648"));

    // MS-VBAL §6.1.2.11.1.22: what is in parentheses is measured as it is without them, and a position in bytes is taken when the one in characters is.
    [TestMethod]
    [DataRow(Interpreter)]
    [DataRow(Compiled)]
    public async Task ALengthOfAVariableInParentheses_IsItsSize(VBExecutionEngine engine)
        => await AssertAsync(engine, """
            Private Type Small
                a As Long
                s As String * 3
            End Type
            Private Function Grown(ByRef C As String) As Long
                C = C & "+"
                Grown = Len(C)
            End Function
            Private Function Both(ByVal a As Variant, ByVal b As Variant) As String
                Both = a & "," & b
            End Function
            """,
            "Dim x As Variant, i As Integer, l As Long, t As Date, b As Byte, a(1 To 2) As Long, v As Variant, s As String, f As String * 5, r As Small",
            "i = 12345 : l = 1234567 : t = 44000.5 : a(1) = 1234567 : v = i : s = \"pear\"", "x & TypeName(x)",
            ("x = Len((i))", "2Integer"),
            ("x = Len(((i)))", "2Integer"),
            ("x = LenB((l))", "4Integer"),
            ("x = Len((t))", "8Integer"),
            ("x = Len((b))", "1Integer"),
            ("x = Len((a(1)))", "4Integer"),
            ("x = Len((r.a))", "4Integer"),
            ("x = Len((v))", "5Long"),
            ("x = LenB((v))", "10Long"),
            ("x = VBA.Len(i)", "2Long"),
            ("x = Len((s))", "4Long"),
            ("x = LenB((s))", "8Long"),
            ("x = Len((f))", "5Long"),
            ("x = LenB((f))", "10Integer"),
            ("x = LenB((f)) + 32767", "error 6"),
            ("x = LenB((r.s))", "6Integer"),
            ("x = Both(InStr(s, \"+\"), Grown(s))", "5,5String"),
            ("x = Both(InStrB(s, \"+\"), Grown(s))", "9,5String"),
            ("x = Both(InStrRev(s, \"+\"), Grown(s))", "0,5String"));

    private const string Small = """
        Private Type Pair
            a As Long
            s As String
            f As String * 5
        End Type
        Private Type Big
            f As String * 20000
        End Type
        Private Enum Colour
            Red = 3
        End Enum
        """;

    // each sum is of a Long or of an Integer, which overflows, or of a Variant, which doesn't.
    [TestMethod]
    [DataRow(Interpreter)]
    [DataRow(Compiled)]
    public async Task ASumOfACall_OverflowsAsItsType(VBExecutionEngine engine)
        => await AssertAsync(engine, Small,
            "Dim n As Integer, l As Long, d As Double, b As Boolean, t As Date, s As String, f As String * 1, f9 As String * 20000, r As Pair, g As Big, c As Colour, v As Variant, h As Host, x As Variant",
            "n = 3 : l = 3 : d = 3 : b = True : t = 3 : s = \"3\" : f = \"3\" : c = Red : v = \"3\" : r.s = \"3\" : Set h = New Host : h.L = 3", "x",
            ("x = Abs(b) + 32767", "error 6"),
            ("x = Abs(-3) + 32767", "error 6"),
            ("x = Abs(l) + 32767", "32770"),
            ("x = Abs(l) + 2147483647", "error 6"),
            ("x = Abs(c) + 2147483647", "error 6"),
            ("x = Abs(Len(s)) + 2147483647", "error 6"),
            ("x = Int(Sgn(v)) + 32767", "error 6"),
            ("x = Sgn(n) + 32767", "error 6"),
            ("x = Sgn(v) + 32767", "error 6"),
            ("x = Sgn(Len(s)) + 32767", "error 6"),
            ("x = Len(s) + 32767", "32768"),
            ("x = Len(s) + 2147483647", "error 6"),
            ("x = Len$(s) + 2147483647", "error 6"),
            ("x = Len(\"3\" & n) + 2147483647", "error 6"),
            ("x = Len(s & \"\") + 2147483647", "error 6"),
            ("x = Len(Left$(v, 1)) + 2147483647", "error 6"),
            ("x = Len(Left(s, 1)) + 2147483647", "2147483648"),
            ("x = Len(v) + 2147483647", "2147483648"),
            ("x = Len(f) + 32767", "32768"),
            ("x = Len(f) + 2147483647", "error 6"),
            ("x = LenB(f) + 32767", "error 6"),
            ("x = LenB(s) + 32767", "32769"),
            ("x = Len(f9) + 2147483647", "error 6"),
            ("x = LenB(f9) + 2147483647", "error 6"),
            ("x = Len(n) + 32767", "error 6"),
            ("x = Len((n)) + 32767", "error 6"),
            ("x = LenB(l) + 32767", "error 6"),
            ("x = Len(d) + 32767", "error 6"),
            ("x = Len(t) + 32767", "error 6"),
            ("x = Len(b) + 32767", "error 6"),
            ("x = Len(c) + 32767", "error 6"),
            ("x = Len(r) + 32767", "error 6"),
            ("x = LenB(r) + 32767", "error 6"),
            ("x = Len(r.a) + 32767", "error 6"),
            ("x = Len(r.s) + 2147483647", "error 6"),
            ("x = LenB(r.f) + 32767", "error 6"),
            ("x = Len(g) + 2147483647", "error 6"),
            ("x = LenB(g) + 2147483647", "error 6"),
            ("x = InStr(s, \"3\") + 32767", "32768"),
            ("x = InStr(s, \"3\") + 2147483647", "error 6"),
            ("x = InStr(s, v) + 2147483647", "2147483648"),
            ("x = InStr(s, CStr(v)) + 2147483647", "error 6"),
            ("x = InStr(n, \"333\", \"3\") + 2147483647", "error 6"),
            ("x = StrComp(\"4\", s) + 32767", "error 6"),
            ("x = StrComp(\"4\", v) + 32767", "32768"),
            ("x = Abs(h.L) + 2147483647", "error 6"));

    // the order of the arguments of a call of the library, one of which changes what the others read.
    [TestMethod]
    [DataRow(Interpreter)]
    [DataRow(Compiled)]
    public async Task AnArgumentBesideACallThatChangesIt_IsReadAfterTheCall(VBExecutionEngine engine)
        => await AssertAsync(engine, """
            Private Function B(ByRef y As Long) As Long
                y = y + 1
                B = y
            End Function
            Private Function BV(ByRef y As Variant) As Variant
                y = y + 1
                BV = y
            End Function
            Private Function BX(ByRef y As Double) As Long
                y = 9.87654
                BX = 2
            End Function
            Private Function BY(ByRef y As Variant) As Long
                y = 9.87654
                BY = 2
            End Function
            Private Function BD(ByRef y As Double) As Double
                y = 2
                BD = 9.87654
            End Function
            Private Function BL(ByRef y As String) As Long
                y = "yyx"
                BL = 2
            End Function
            """,
            "Dim n As Long, d As Currency, dd As Double, dx As Double, vv As Variant, vx As Variant, s As String, x As Variant",
            "n = 2 : d = 10 : dd = 10 : dx = 1.23456 : vv = 2 : vx = 1.23456 : s = \"x\"", "x",
            ("x = IIf(n < B(n), n, 0)", "0"),
            ("x = IIf(n < B(n) + 0, n, 0)", "0"),
            ("x = IIf(B(n) > 0, n, 9)", "3"),
            ("x = IIf(True, n, B(n))", "3"),
            ("x = IIf(n = 2, B(n), n)", "3"),
            ("x = IIf(n = 2, B(n) + 0, n)", "3"),
            ("x = IIf(True, B(n), B(n))", "3"),
            ("x = d * IIf(n < B(n), n, 0)", "0"),
            ("x = d * IIf(True, n, B(n))", "30"),
            ("x = dd * IIf(n < B(n), n, 0)", "0"),
            ("x = dd * IIf(n = 2, B(n), n)", "30"),
            ("x = IIf(vv < BV(vv), vv, 0)", "0"),
            ("x = IIf(True, vv, BV(vv))", "3"),
            ("x = Round(dx, BX(dx))", "9.88"),
            ("x = Round(dx * 1, BX(dx))", "9.88"),
            ("x = Round(vx, BY(vx))", "9.88"),
            ("x = Round(BD(dx), dx)", "9.88"),
            ("x = Round(1.23456, n + B(n) - 3)", "1.23"),
            ("x = CDbl(DateSerial(n, B(n), n))", "37683"),
            ("x = CDbl(DateSerial(B(n), n, n))", "37683"),
            ("x = CDbl(DateSerial(n, n, B(n)))", "37683"),
            ("x = CDbl(DateAdd(\"d\", B(n), n))", "6"),
            ("x = CDbl(DateAdd(\"d\", n, B(n)))", "6"),
            ("x = Weekday(n, B(n))", "1"),
            ("x = Weekday(B(n), n)", "1"),
            ("x = Left$(s, BL(s))", "yy"),
            ("x = Mid$(s, n, BL(s))", "yx"),
            ("x = Mid$(\"abcdefgh\", n, B(n))", "cde"),
            ("x = Mid$(\"abcdefgh\", B(n), n)", "cde"));

    // Grown adds a character to what it is given by reference, and returns its length.
    [TestMethod]
    [DataRow(Interpreter)]
    [DataRow(Compiled)]
    public async Task ALengthBesideACallThatChangesItsText_IsTakenAfterTheCallInAFloatingPointOperationOnly(VBExecutionEngine engine)
        => await AssertAsync(engine, "Private Function Grown(ByRef C As String) As Long\r\n    C = C & \"+\"\r\n    Grown = Len(C)\r\nEnd Function",
            "Dim n As Long, x As Double, s As String", "s = \"pear\"", "x",
            ("n = Len(s) * 1.5 + Grown(s) : x = n", "12"),
            ("x = Len(s) * 1.5 + Grown(s)", "12.5"),
            ("x = Len(s) + Grown(s)", "9"),
            ("x = Len(s) * 2 + Grown(s)", "13"),
            ("x = 1.5 * (Len(s) + Grown(s))", "15"),
            ("x = LenB(s) * 1.5 + Grown(s)", "20"),
            ("x = InStr(s, \"+\") * 1.5 + Grown(s)", "12.5"),
            ("x = StrComp(s, \"abcd\") * 1.5 + Grown(s)", "6.5"),
            ("x = Sgn(Len(s) - 4) * 1.5 + Grown(s)", "6.5"),
            ("x = Abs(Len(s)) * 1.5 + Grown(s)", "12.5"),
            ("x = Len(s) * 1000000000", "error 6"),
            ("x = InStr(s, \"r\") * 1000000000", "error 6"));

    // every statement in a procedure of its own, after the same lines, and what it printed beside what MS-VBA gives.
    private static async Task AssertAsync(VBExecutionEngine engine, string module, string locals, string before, string printed,
        params (string Statement, string Expected)[] rows)
    {
        var procedures = rows.Select((row, index) => string.Join("\r\n",
            [$"Private Sub T{index}()", $"    {locals}", .. before.Split(" : "), "    On Error GoTo Failed", .. row.Statement.Split(" : "),
                $"    Debug.Print {printed}", "    Exit Sub", "Failed:", "    Debug.Print \"error \" & Err.Number", "End Sub"]));
        var program = string.Join("\r\n",
            ["Attribute VB_Name = \"Program\"", "Option Explicit", module, .. procedures,
                "Public Sub Main()", .. rows.Select((_, index) => $"    T{index}"), "End Sub", ""]);
        var host = ("Host", ModuleWorkspace.ClassModule("Host", "Option Explicit", "Public L As Long",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = 3", "End Property"));

        var output = await ModuleWorkspace.RunAsync([host], program, engine);

        CollectionAssert.AreEqual(rows.Select(row => $"{row.Statement} -> {row.Expected}").ToArray(),
            rows.Select((row, index) => $"{row.Statement} -> {output.ElementAtOrDefault(index)}").ToArray(), string.Join(" | ", output));
    }
}
