using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// When the operands of an operation are evaluated, beside a call that changes one of them or beside one another, as <strong>MS-VBA</strong> evaluates them
/// (RD-VBAL §5.6.9.2): what each statement gives was observed in Excel 16.0, 64-bit. Each test is one program, run by either engine.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.9.2 Simple Data Operators")]
public sealed class OperandOrderTests
{
    // F, G, H and K write their name to Trail and return 6, 2, 3 and 5; P writes its own and returns what it is given.
    private static string Traced(string type) => string.Join("\r\n",
        new[] { ("F", 6), ("G", 2), ("H", 3), ("K", 5) }.Select(each =>
            $"Private Function {each.Item1}() As {type}\r\n    Trail = Trail & \"{each.Item1}\"\r\n    {each.Item1} = {each.Item2}\r\nEnd Function")
        .Append($"Private Function P(ByVal x As {type}) As {type}\r\n    Trail = Trail & \"P\"\r\n    P = x\r\nEnd Function"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheCallsOfAFloatingPointOperation_AreMadeAheadOfWhatComesBeforeThem(VBExecutionEngine engine)
        => await AssertAsync(engine, Traced("Double"), "Dim x As Double", "Trail = \"\"", "Trail",
            ("x = F() - G()", "GF"),
            ("x = P(F()) - P(G())", "GPFP"),
            ("x = (F() + G()) - H()", "GHF"),
            ("x = F() - (G() + H())", "GHF"),
            ("x = (F() + G()) - (H() + K())", "GHKF"),
            ("x = F() * G() + H() * K()", "GHKF"),
            ("x = P(F() + G()) - H()", "GHFP"),
            ("x = -F() - G()", "GF"),
            ("x = Sqr(F() * F() + G() * G())", "FGGF"),
            ("x = Sqr(2 * Log(F())) * Cos(6.28 * G())", "FG"),
            ("x = Cos(6.28 * G()) * Sqr(2 * Log(F()))", "GF"),
            ("x = P(F()) ^ G()", "GFP"),
            ("x = P(F()) \\ G()", "FPG"),
            ("If P(F()) < G() Then x = 1", "GFP"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheCallsOfAWholeNumberOperation_AreMadeAsWritten_ButForADivision(VBExecutionEngine engine)
        => await AssertAsync(engine, Traced("Long"), "Dim x As Double", "Trail = \"\"", "Trail",
            ("x = P(F()) - P(G())", "FPGP"),
            ("x = (F() + G()) - (H() + K())", "FGHK"),
            ("If P(F()) < G() Then x = 1", "FPG"),
            ("x = P(F()) / G()", "GFP"),
            ("x = F() / P(G())", "GPF"),
            ("x = P(F()) ^ G()", "GFP"),
            ("x = Sqr(F()) - G()", "GF"));

    // B adds 1 to what it is given by reference, and returns it: a is 4 before each statement.
    private static string Bump(string type) => $"Private Function B(ByRef y As {type}) As {type}\r\n    y = y + 1\r\n    B = y\r\nEnd Function";

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ADoubleBesideACallThatChangesIt_IsReadAfterTheCall(VBExecutionEngine engine)
        => await AssertAsync(engine, Bump("Double"), "Dim a As Double, x As Double", "a = 4", "x",
            ("x = a - B(a)", "0"),
            ("x = a * 2 - B(a)", "5"),
            ("x = (a - 1) * (a - 1) - B(a)", "11"),
            ("x = a + B(a) * B(a)", "36"),
            ("x = a * B(a) + a", "30"),
            ("x = (a - B(a)) - (a - B(a))", "1"),
            ("x = B(a) + a + B(a)", "17"),
            ("x = B(a) - Sqr(a)", "3"),
            ("x = B(a) - Abs(a)", "0"),
            ("x = a - Abs(B(a))", "0"),
            ("x = a & B(a)", "45"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ALongBesideACallThatChangesIt_IsReadWhereItIsWritten_ButForADivision(VBExecutionEngine engine)
        => await AssertAsync(engine, Bump("Long"), "Dim a As Long, x As Double", "a = 4", "x",
            ("x = a - B(a)", "-1"),
            ("x = a * 2 - B(a)", "3"),
            ("x = (a - B(a)) - (a - B(a))", "0"),
            ("x = a / B(a)", "1"),
            ("x = CDbl(a) - B(a)", "0"),
            ("x = a & B(a)", "45"));

    private const string Record = "Private Type TRec\r\n    V As Variant\r\n    S As String\r\n    L As Long\r\n    D As Double\r\nEnd Type\r\n"
        + "Private m As TRec, e(1 To 2) As TRec";

    // All changes each field from 2 to 3, and each of the others returns 5 after it.
    private static readonly string Changing = Record + "\r\nPrivate Sub All()\r\n    m.V = 3\r\n    m.S = \"3\"\r\n    m.L = 3\r\n    m.D = 3\r\n    e(1) = m\r\nEnd Sub\r\n"
        + "Private Function ChV(ByRef y As Variant) As Variant\r\n    y = 3\r\n    ChV = \"5\"\r\nEnd Function\r\n"
        + "Private Function ChD(ByRef y As Double) As Variant\r\n    y = 3\r\n    ChD = \"5\"\r\nEnd Function\r\n"
        + string.Join("\r\n", new[] { ("AllL", "Long"), ("AllD", "Double"), ("AllS", "String") }.Select(each =>
            $"Private Function {each.Item1}() As {each.Item2}\r\n    All\r\n    {each.Item1} = 5\r\nEnd Function"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AFieldBesideACallThatChangesIt_IsReadAsAVariableOfItsTypeIs(VBExecutionEngine engine)
        => await AssertAsync(engine, Changing, "Dim r As TRec, i As Long, x As Variant",
            "m.V = 2 : m.S = \"2\" : m.L = 2 : m.D = 2 : e(1) = m : r = m : i = 1", "x",
            ("x = r.V + ChV(r.V)", "8"),
            ("x = r.V & ChV(r.V)", "35"),
            ("x = m.V + AllL()", "8"),
            ("x = m.S & AllS()", "35"),
            ("x = m.L + AllL()", "7"),
            ("x = m.L / AllL()", "0.6"),
            ("x = m.D + AllD()", "8"),
            ("x = r.D + ChD(r.D)", "7"),
            ("x = e(i).V & AllS()", "35"),
            ("x = e(i).D + AllD()", "8"),
            ("With r : x = .V & ChV(.V) : End With", "35"),
            ("With m : x = .S & AllS() : End With", "35"),
            ("With m : x = .D + AllD() : End With", "8"),
            ("x = -m.V + AllL()", "3"),
            ("x = m.S & \"x\" & AllS()", "2x5"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AMemberOfAnObjectBesideACallThatChangesIt_IsReadBeforeTheCall_ButInAFloatingPointOperation(VBExecutionEngine engine)
        => await AssertAsync(engine, string.Join("\r\n", new[] { ("CL", "Long"), ("CD", "Double"), ("CS", "String"), ("CV", "Variant") }.Select(each =>
                $"Private Function {each.Item1}() As {each.Item2}\r\n    h.V = 3\r\n    h.S = \"3\"\r\n    h.L = 3\r\n    h.D = 3\r\n    {each.Item1} = 5\r\nEnd Function")
                .Prepend("Private h As Host")),
            "Dim o As Host, x As Variant", "Set h = New Host : Set o = h : o.V = 2 : o.S = \"2\" : o.L = 2 : o.D = 2", "x",
            ("x = o.S & CS()", "25"),
            ("x = o.V & CS()", "25"),
            ("x = o.V + CL()", "7"),
            ("x = o.L + CL()", "7"),
            ("x = o.L / CL()", "0.6"),
            ("x = o.D + CD()", "8"),
            ("x = CD() + o.D", "7"),
            ("x = CL() + o.L", "8"));

    // ND adds 1 to the index, and makes the first of each array 11; the second is 20.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnElementWhoseIndexTheCallChanges_IsFoundBeforeTheCall_ButInAFloatingPointOperation(VBExecutionEngine engine)
        => await AssertAsync(engine, string.Join("\r\n",
                "Private da(1 To 2) As Double, la(1 To 2) As Long, va(1 To 2) As Variant",
                "Private Sub Fill(ByVal first As Long)", "    da(1) = first : la(1) = first : va(1) = first", "    da(2) = 20 : la(2) = 20 : va(2) = 20", "End Sub",
                "Private Function ND(ByRef i As Long) As Double", "    i = i + 1", "    Fill 11", "    ND = 1", "End Function",
                "Private Function NL(ByRef i As Long) As Long", "    NL = ND(i)", "End Function",
                "Private Function NV(ByRef i As Long) As Variant", "    NV = ND(i)", "End Function"),
            "Dim i As Long, x As Double", "Fill 10 : i = 1", "x",
            ("x = da(i) - ND(i)", "19"),
            ("x = la(i) - NL(i)", "9"),
            ("x = la(i) / NL(i)", "20"),
            ("x = va(i) - NV(i)", "10"));

    // every statement in a procedure of its own, after the same lines, and what it printed beside what MS-VBA gives.
    private static async Task AssertAsync(VBExecutionEngine engine, string module, string locals, string before, string printed,
        params (string Statement, string Expected)[] rows)
    {
        var procedures = rows.Select((row, index) => string.Join("\r\n",
            [$"Private Sub T{index}()", $"    {locals}", .. before.Split(" : "), .. row.Statement.Split(" : "), $"    Debug.Print {printed}", "End Sub"]));
        var program = string.Join("\r\n",
            ["Attribute VB_Name = \"Program\"", "Option Explicit", "Private Trail As String", module, .. procedures,
                "Public Sub Main()", .. rows.Select((_, index) => $"    T{index}"), "End Sub", ""]);
        var host = ("Host", ModuleWorkspace.ClassModule("Host", "Public V As Variant", "Public S As String", "Public L As Long", "Public D As Double"));

        var output = await ModuleWorkspace.RunAsync([host], program, engine);

        CollectionAssert.AreEqual(rows.Select(row => $"{row.Statement} -> {row.Expected}").ToArray(),
            rows.Select((row, index) => $"{row.Statement} -> {output.ElementAtOrDefault(index)}").ToArray(), string.Join(" | ", output));
    }
}
