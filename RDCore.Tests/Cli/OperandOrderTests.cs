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
            ("If P(F()) < G() Then x = 1", "GFP"),
            ("x = 1.5 * (F() < G())", "FG"));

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

    private const string Added = "Private Function Twice(ByVal x As Long) As Long\r\n    Twice = x * 2\r\nEnd Function\r\n"
        + "Private Function Joined(ByVal a As Long, ByVal b As Long) As Long\r\n    Joined = a * 10 + b\r\nEnd Function";

    // the functions of Traced return a Long, and D a Double. Add and Total write +; each element of r.A is its index, and so is the D of each of e.
    private static readonly string Mixed = string.Join("\r\n",
        "Private Type TMixed", "    A(1 To 9) As Long", "    D As Double", "End Type", "Private r As TMixed, e(1 To 9) As TMixed, o As Host",
        "Private Sub Fill()", "    Dim i As Long", "    For i = 1 To 9", "        r.A(i) = i", "        e(i).D = i", "    Next", "    Set o = New Host", "End Sub",
        "Private Function D() As Double", "    Trail = Trail & \"D\"", "    D = 6", "End Function",
        "Private Function Vals() As Variant", "    Trail = Trail & \"V\"", "    Vals = Array(1, 2)", "End Function",
        "Private Function Longs() As Long()", "    Dim a(0 To 2) As Long", "    Trail = Trail & \"L\"", "    Longs = a", "End Function",
        "Private Function Tx() As String", "    Trail = Trail & \"T\"", "    Tx = \"ax\"", "End Function",
        "Private Function Add(ByVal a As Long, ByVal b As Long) As Long", "    Trail = Trail & \"+\"", "    Add = a * 10 + b", "End Function",
        "Private Function Total(ParamArray a() As Variant) As Long", "    Trail = Trail & \"+\"", "    Total = a(0) + a(1)", "End Function",
        Traced("Long"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ACallAValueWaitsFor_IsMadeAheadOfTheWholeExpression(VBExecutionEngine engine)
        => await AssertAsync(engine, Mixed, "Dim x As Double, t As String", "Fill : Trail = \"\"", "Trail",
            ("x = D() * (G() - H())", "GHD"),
            ("x = (G() - H()) * D()", "DGH"),
            ("x = G() + CLng(1.5 * H())", "HG"),
            ("x = G() + CLng(D() * H())", "HGD"),
            ("x = G() + CLng(D() * (H() - K()))", "HKGD"),
            ("x = G() + H() + CLng(1.5 * K())", "KGH"),
            ("x = G() + CLng(1.5 * H()) + K()", "HGK"),
            ("x = G() + CLng(Sqr(4 * H()) * K())", "KGH"),
            ("x = (G() + 1) \\ CLng(1.5 * H())", "HG"),
            ("x = G() And CLng(1.5 * H())", "HG"),
            ("If G() < CLng(1.5 * H()) Then x = 1", "HG"),
            ("t = G() & CLng(1.5 * H()) & K()", "HGK"),
            ("t = t & G() & CLng(1.5 * H())", "HG"),
            ("If CStr(G()) = CStr(1.5 * H()) Then x = 1", "HG"),
            ("x = G() + P(CLng(1.5 * H()))", "HGP"),
            ("x = D() * P(CLng(1.5 * H()))", "HPD"),
            ("x = G() + Add(H(), K())", "HGK+"),
            ("x = G() + Add(K(), CLng(1.5 * H()))", "KHG+"),
            ("x = G() + Total(H(), K())", "GHK+"),
            ("x = G() + o.Add(H(), K())", "HKG"),
            ("x = Add(G(), CLng(1.5 * H()))", "GH+"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ACallInsideAnyKindOfOperand_IsMadeAheadOfADoubleBeforeIt(VBExecutionEngine engine)
        => await AssertAsync(engine, Mixed, "Dim x As Double", "Fill : Trail = \"\"", "Trail",
            ("x = D() * r.A(G())", "GD"),
            ("x = G() + r.A(CLng(1.5 * H()))", "HG"),
            ("x = D() * e(G()).D", "GD"),
            ("x = D() * e(G()).A(H())", "GHD"),
            ("With r : x = D() * .A(G()) : End With", "GD"),
            ("x = D() * UBound(Vals())", "VD"),
            ("x = D() * IIf(G() > 0, 2, 3)", "GD"),
            ("x = D() * (o Is Nothing Or G() > 0)", "GD"),
            ("x = D() * -G()", "GD"),
            ("x = D() * Longs()(1)", "DL"),
            ("x = D() * CDbl(Tx() = \"x\")", "TD"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnErrorInAnOperand_IsRaisedAfterTheCallsMadeAhead_AndBeforeTheRestOfTheRightOne(VBExecutionEngine engine)
        => await AssertAsync(engine, Mixed, "Dim x As Double, z As Long", "Fill : Trail = \"\" : On Error Resume Next", "Trail & Err.Number",
            ("x = (1 \\ z) + H()", "11"),
            ("x = (1 \\ z) + CLng(1.5 * H())", "H11"),
            ("x = (1 \\ z) + CLng(1E+20 * H())", "H11"),
            ("x = G() + CLng(1E+20 * H())", "HG6"),
            ("x = D() - CDbl(CLng(1E+20 * H()))", "HD6"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ALongBesideACallThatADoubleWaitsFor_IsReadAfterTheCall(VBExecutionEngine engine)
        => await AssertAsync(engine, $"{Bump("Long")}\r\n{Added}", "Dim a As Long, d As Double, x As Double", "a = 4 : d = 4", "x",
            ("x = 1.5 * (a - B(a))", "0"),
            ("x = (a - B(a)) * 1.5", "-1.5"),
            ("x = d + (a + B(a))", "14"),
            ("x = 1.5 * Abs(a - B(a))", "0"),
            ("x = 2 * CDbl(a & B(a))", "110"),
            ("x = a - CLng(1.5 * B(a))", "-3"),
            ("x = a + CLng(a / B(a))", "6"),
            ("x = 1.5 * (a - CLng(1.5 * (a - B(a))))", "7.5"),
            ("x = a & CLng(1.5 * B(a))", "58"),
            ("x = a Mod CLng(1.5 * B(a))", "5"),
            ("x = a + Twice(CLng(1.5 * B(a)))", "21"),
            ("x = B(a) + CLng(2 * Sqr(a))", "9"),
            ("x = a + Joined(B(a), 1)", "56"),
            ("x = a + Joined(1, B(a))", "19"),
            ("x = (a) + CLng(1.5 * B(a))", "13"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AVariantBesideACallThatADoubleWaitsFor_IsComputedAsWritten(VBExecutionEngine engine)
        => await AssertAsync(engine, Bump("Variant"), "Dim a As Variant, x As Double", "a = 4", "x",
            ("x = 1.5 * (a * 2 - B(a))", "4.5"),
            ("x = 1.5 * (a - B(a))", "0"));

    // One makes md, ms, mt and ml 5, which are 4; the collection holds the Longs 1 and 2.
    private static readonly string Collected = string.Join("\r\n",
        "Private cc As Collection, h As Host, md As Double, ms As Single, mt As Date, ml As Long, mc As Currency",
        "Private Sub Fill(ByVal v As Long)", "    md = v : ms = v : mt = v : ml = v : mc = v", "End Sub",
        "Private Function One() As Long", "    Fill 5", "    Trail = Trail & \"O\"", "    One = 1", "End Function",
        "Private Function GD() As Double", "    Fill 5", "    Trail = Trail & \"G\"", "    GD = 2", "End Function",
        "Private Function F() As Double", "    Trail = Trail & \"F\"", "    F = 6", "End Function",
        "Private Function V(ByVal x As Long) As Variant", "    Trail = Trail & \"V\"", "    V = x", "End Function");

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ADoubleBesideAVariantOfAnObject_WaitsForTheCallsInItsArguments(VBExecutionEngine engine)
        => await AssertAsync(engine, Collected, "Dim x As Variant",
            "Trail = \"\" : Fill 4 : Set cc = New Collection : cc.Add 1& : cc.Add 2& : Set h = New Host", "x & \" \" & Trail",
            ("x = md * cc(One())", "5 O"),
            ("x = ms * cc(One())", "5 O"),
            ("x = CDbl(mt * cc(One()))", "5 O"),
            ("x = ml * cc(One())", "4 O"),
            ("x = mc * cc(One())", "4 O"),
            ("x = (md + 1) * cc(One())", "6 O"),
            ("x = md + cc(One())", "6 O"),
            ("x = md & cc(One())", "51 O"),
            ("x = md \\ cc(One())", "5 O"),
            ("x = md ^ cc(One())", "5 O"),
            ("x = md * (cc(One()) + 1)", "10 O"),
            ("x = md * -cc(One())", "-5 O"),
            ("x = md * cc.Item(One())", "5 O"),
            ("x = md * cc(1 + One())", "10 O"),
            ("x = md * h.Same(One())", "5 O"),
            ("x = ml * h.Same(One())", "4 O"),
            ("x = md * (ml + cc(One()))", "30 O"),
            ("x = F() * cc(One())", "6 OF"),
            ("x = md * V(One())", "4 OV"),
            ("x = md * CDec(GD())", "10 G"),
            ("x = md * Round(GD())", "10 G"),
            ("x = F() * Round(GD())", "12 GF"),
            ("x = md * CVar(GD())", "8 G"));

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
            ("x = va(i) - NV(i)", "10"),
            ("x = la(i) - CLng(1.5 * NL(i))", "18"),
            ("x = va(i) - CLng(1.5 * NL(i))", "18"));

    // Nx, NxD and NxL change each variable but mk from 4 to 5, and Nl, Nd and Np change mk from 5 to 6: each returns 5.
    private static readonly string Money = string.Join("\r\n",
        "Private mb As Byte, mi As Integer, ml As Long, mll As LongLong, ms As Single, md As Double, mt As Date, mc As Currency, mk As Currency",
        "Private Sub Fill(ByVal v As Long)", "    mb = v : mi = v : ml = v : mll = v : ms = v : md = v : mt = v : mc = v", "End Sub",
        "Private Function Nx() As Currency", "    Fill 5", "    Nx = 5", "End Function",
        "Private Function NxD() As Double", "    Fill 5", "    NxD = 5", "End Function",
        "Private Function NxL() As Long", "    Fill 5", "    NxL = 5", "End Function",
        "Private Function P(ByVal x As Currency) As Currency", "    P = x", "End Function",
        "Private Function Nl() As Long", "    mk = 6", "    Nl = 5", "End Function",
        "Private Function Np() As LongPtr", "    mk = 6", "    Np = 5", "End Function",
        "Private Function Nd() As Double", "    mk = 6", "    Nd = 5", "End Function");

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ANumberBesideACallOfACurrency_IsReadWhereItIsWritten_ButForAProductOrADateOrAComparison(VBExecutionEngine engine)
        => await AssertAsync(engine, Money, "Dim x As Double, z As Long", "Fill 4", "x",
            ("x = md + Nx()", "9"),
            ("x = md - Nx()", "-1"),
            ("x = ms + Nx()", "9"),
            ("x = ml + Nx()", "9"),
            ("x = mll + Nx()", "9"),
            ("x = mc + NxD()", "9"),
            ("x = md + P(Nx())", "9"),
            ("x = md * 2 + Nx()", "13"),
            ("x = md * Nx()", "25"),
            ("x = mc * NxD()", "25"),
            ("x = ml * Nx()", "20"),
            ("x = mll * Nx()", "20"),
            ("x = md / Nx()", "1"),
            ("x = mt + Nx()", "10"),
            ("md = md + Nx() : x = md", "9"),
            ("x = md + NxL()", "10"),
            ("x = ml + NxD()", "10"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AComparisonWithACurrencyOnTheRight_IsMadeTheOtherWayRound_ButForALongLongOrACurrency(VBExecutionEngine engine)
        => await AssertAsync(engine, Money, "Dim x As Variant, z As Long", "Fill 4 : mk = 5", "x",
            ("x = mb < Nx()", "False"),
            ("x = mi < Nx()", "False"),
            ("x = ml < Nx()", "False"),
            ("x = ms < Nx()", "False"),
            ("x = md < Nx()", "False"),
            ("x = mt < Nx()", "False"),
            ("x = mll < Nx()", "True"),
            ("x = mc < Nx()", "True"),
            ("x = md <= Nx()", "True"),
            ("x = md > Nx()", "False"),
            ("x = md >= Nx()", "True"),
            ("x = md = Nx()", "True"),
            ("x = md <> Nx()", "False"),
            ("x = -0.5 < (mc - Nx())", "False"),
            ("x = ml + CLng(md < Nx())", "4"),
            ("x = ml + CLng(mll < Nx())", "3"),
            ("x = 1.5 * (md < Nx())", "0"),
            ("If md < Nx() Then x = 1 Else x = 2", "2"),
            ("x = Nl() < mk", "False"),
            ("x = Nl() = mk", "True"),
            ("x = Nd() < mk", "False"),
            ("x = Nd() < (mk + 0)", "False"),
            ("x = Nd() < Abs(mk)", "False"),
            ("x = Np() < mk", "True"),
            ("x = Np() = mk", "False"),
            ("On Error Resume Next : x = (1 \\ z) < CCur(1E+20 * Nx()) : x = Err.Number", "6"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Byte", true)]
    [DataRow(VBExecutionEngine.Compiled, "Byte", true)]
    [DataRow(VBExecutionEngine.Interpreter, "Integer", true)]
    [DataRow(VBExecutionEngine.Compiled, "Integer", true)]
    [DataRow(VBExecutionEngine.Interpreter, "Long", true)]
    [DataRow(VBExecutionEngine.Compiled, "Long", true)]
    [DataRow(VBExecutionEngine.Interpreter, "Single", true)]
    [DataRow(VBExecutionEngine.Compiled, "Single", true)]
    [DataRow(VBExecutionEngine.Interpreter, "Double", true)]
    [DataRow(VBExecutionEngine.Compiled, "Double", true)]
    [DataRow(VBExecutionEngine.Interpreter, "LongLong", false)]
    [DataRow(VBExecutionEngine.Compiled, "LongLong", false)]
    [DataRow(VBExecutionEngine.Interpreter, "Currency", false)]
    [DataRow(VBExecutionEngine.Compiled, "Currency", false)]
    public async Task TheCallsOfAComparisonWithACurrencyOnTheRight_AreMadeTheOtherWayRound(VBExecutionEngine engine, string left, bool other)
        => await AssertAsync(engine, Compared(left), "Dim x As Double", "Trail = \"\"", "Trail",
            ("x = F() < G()", other ? "GF" : "FG"),
            ("x = F() < (G() - J())", other ? "GJF" : "FGJ"),
            ("x = F() < (G() + CLng(1.5 * H()))", other ? "HGF" : "HFG"),
            ("x = (F() + CLng(1.5 * K())) < G()", other ? "KGF" : "KFG"),
            ("x = H() + CLng(F() < G())", other ? "HGF" : "HFG"),
            ("x = CLng(F() < G()) + H()", other ? "GFH" : "FGH"),
            ("x = 1.5 * (F() < G())", other ? "GF" : "FG"),
            ("x = (F() < G()) < (H() < K())", other ? "GFHK" : "FGHK"),
            ("x = Abs(F() < G())", other ? "GF" : "FG"),
            ("x = (F() < G()) And (H() < K())", other ? "GFHK" : "FGHK"));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Integer", true)]
    [DataRow(VBExecutionEngine.Compiled, "Integer", true)]
    [DataRow(VBExecutionEngine.Interpreter, "Long", true)]
    [DataRow(VBExecutionEngine.Compiled, "Long", true)]
    [DataRow(VBExecutionEngine.Interpreter, "Sizes", true)]
    [DataRow(VBExecutionEngine.Compiled, "Sizes", true)]
    [DataRow(VBExecutionEngine.Interpreter, "Double", true)]
    [DataRow(VBExecutionEngine.Compiled, "Double", true)]
    [DataRow(VBExecutionEngine.Interpreter, "LongPtr", false)]
    [DataRow(VBExecutionEngine.Compiled, "LongPtr", false)]
    [DataRow(VBExecutionEngine.Interpreter, "Currency", false)]
    [DataRow(VBExecutionEngine.Compiled, "Currency", false)]
    public async Task AComparisonWithACurrencyOnTheRight_IsMadeTheOtherWayRound_AsAnArgumentToo(VBExecutionEngine engine, string left, bool other)
        => await AssertAsync(engine, Compared(left), "Dim x As Double", "Trail = \"\"", "Trail",
            ("x = F() < G()", other ? "GF" : "FG"),
            ("x = Add(F() < G(), H())", other ? "GFH+" : "FGH+"),
            ("x = Add(H(), F() < G())", other ? "HGF+" : "HFG+"),
            ("x = Add(F() < G(), 1)", other ? "GF+" : "FG+"),
            ("x = 1.5 * (F() < (G() + J()))", other ? "GJF" : "FGJ"),
            ("x = 1.5 * ((F() < G()) + H())", other ? "GFH" : "FGH"));

    // F is of the type on the left, G and J are Currency, H and K Long; Add writes +.
    private static string Compared(string left) => string.Join("\r\n",
        new[] { ("F", left, 6), ("G", "Currency", 2), ("J", "Currency", 1), ("H", "Long", 3), ("K", "Long", 5) }.Select(each =>
            $"Private Function {each.Item1}() As {each.Item2}\r\n    Trail = Trail & \"{each.Item1}\"\r\n    {each.Item1} = {each.Item3}\r\nEnd Function")
        .Prepend("Private Enum Sizes\r\n    None = 0\r\n    Six = 6\r\nEnd Enum")
        .Append("Private Function Add(ByVal a As Long, ByVal b As Long) As Long\r\n    Trail = Trail & \"+\"\r\n    Add = a * 10 + b\r\nEnd Function"));

    // H adds 1 to ml and to md, which are 4, and returns 2; K returns 3; each writes its name, and Add a +.
    private static readonly string Nested = string.Join("\r\n",
        "Private ml As Long, md As Double, o As Host",
        "Private Function H() As Long", "    Trail = Trail & \"H\"", "    ml = ml + 1", "    md = md + 1", "    H = 2", "End Function",
        "Private Function K() As Long", "    Trail = Trail & \"K\"", "    K = 3", "End Function",
        "Private Function Add(ByVal a As Long, ByVal b As Long) As Long", "    Trail = Trail & \"+\"", "    Add = a * 10 + b", "End Function");

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ACallInsideACallThatIsMadeAhead_IsMadeOnce(VBExecutionEngine engine)
        => await AssertAsync(engine, Nested, "Dim x As Variant", "Trail = \"\" : Set o = New Host : ml = 4 : md = 4", "x & \" \" & Trail",
            ("x = 1.5 * (ml + Add(H(), 1))", "39 H+"),
            ("x = 1.5 * (ml + Add(H(), K()))", "42 HK+"),
            ("x = 1.5 * (ml + Add(Add(H(), 1), 1))", "324 H++"),
            ("x = 1.5 * (ml + o.Add(H(), 1))", "39 H"),
            ("x = md * (ml - Add(H(), 1))", "-80 H+"),
            ("x = Left$(ml & Add(H(), 1), 3)", "521 H+"),
            ("x = Add(ml + Add(H(), 1), 5)", "265 H++"),
            ("x = Add(5, ml + Add(H(), 1))", "76 H++"),
            ("x = o.Add(ml + Add(H(), 1), 5)", "265 H+"),
            ("x = ml + Add(ml + Add(H(), 1), 5)", "270 H++"),
            ("x = ml + CLng(md * (ml + Add(H(), 1)))", "135 H+"),
            ("x = K() + Add(ml + Add(H(), 1), K())", "266 H+KK+"),
            ("If 1.5 < (ml + Add(H(), 1)) Then x = 1", "1 H+"));

    // every statement in a procedure of its own, after the same lines, and what it printed beside what MS-VBA gives.
    private static async Task AssertAsync(VBExecutionEngine engine, string module, string locals, string before, string printed,
        params (string Statement, string Expected)[] rows)
    {
        var procedures = rows.Select((row, index) => string.Join("\r\n",
            [$"Private Sub T{index}()", $"    {locals}", .. before.Split(" : "), .. row.Statement.Split(" : "), $"    Debug.Print {printed}", "End Sub"]));
        var program = string.Join("\r\n",
            ["Attribute VB_Name = \"Program\"", "Option Explicit", "Private Trail As String", module, .. procedures,
                "Public Sub Main()", .. rows.Select((_, index) => $"    T{index}"), "End Sub", ""]);
        var host = ("Host", ModuleWorkspace.ClassModule("Host", "Public V As Variant", "Public S As String", "Public L As Long", "Public D As Double",
            "Public Function Add(ByVal a As Long, ByVal b As Long) As Long", "    Add = a * 10 + b", "End Function",
            "Public Function Same(ByVal k As Long) As Variant", "    Same = k", "End Function"));

        var output = await ModuleWorkspace.RunAsync([host], program, engine);

        CollectionAssert.AreEqual(rows.Select(row => $"{row.Statement} -> {row.Expected}").ToArray(),
            rows.Select((row, index) => $"{row.Statement} -> {output.ElementAtOrDefault(index)}").ToArray(), string.Join(" | ", output));
    }
}
