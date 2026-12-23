using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL §5.4.3.8: a value let to a member of an object is converted to the member's declared type once, before the accessor is called, and an error in
/// that conversion leaves the member as it was, where a variable named alone is assigned the infinity. Rows marked MEOVF to MEOVF5 are Excel's
/// (audit-2026-12-23); most print the target's value, then the error.
/// </summary>
[TestClass]
public sealed class MemberLetConversionTests
{
    private static (string Name, string Source)[] Host(string inside) =>
    [
        ("Host", ModuleWorkspace.ClassModule("Host",
            "Option Explicit",
            "Public D As Double",
            "Public F As Single",
            "Public V As Variant",
            "Public N As Long",
            "Public Child As Host",
            "Public Hits As Long",
            "Private mQ As Long",
            "Private mAlone As Long",
            "Private mC As Currency",
            "Private mP As Double",
            "Private mCalls As Long",
            "Public Property Let Di(ByVal i As Long, ByVal v As Double)",
            "    Hits = Hits + 1",
            "End Property",
            "Public Property Get Q() As Long",
            "    Q = mQ",
            "End Property",
            "Public Property Let Q(ByVal x As Long)",
            "    mQ = x",
            "End Property",
            "Public Property Let Alone(ByVal x As Long)",
            "    mAlone = x",
            "End Property",
            "Public Function LastAlone() As Long",
            "    LastAlone = mAlone",
            "End Function",
            "Public Property Get C() As Currency",
            "    C = mC",
            "End Property",
            "Public Property Let C(ByVal x As Currency)",
            "    mC = x",
            "End Property",
            "Public Property Get P() As Double",
            "    P = mP",
            "End Property",
            "Public Property Let P(ByVal x As Double)",
            "    mCalls = mCalls + 1",
            "    mP = x",
            "End Property",
            "Public Function Result() As Double",
            "    Dim d As Double",
            "    On Error Resume Next",
            "    d = 1E+308",
            "    Result = d * 10",
            "    Debug.Print Result & \"/\" & Err.Number",
            "End Function",
            "Public Sub Go()",
            "    Dim a(1 To 2) As Double, w As Variant, e As Double, z As Double",
            "    On Error Resume Next",
            "    " + inside,
            "End Sub")),
    ];

    private static string ProgramOf(string outside) => string.Join("\r\n",
        "Option Explicit",
        "Private Type Pair",
        "    D As Double",
        "End Type",
        "Public Total As Double",
        "Private Calls As Long",
        "Private Trail As String",
        "Private Function First() As Long",
        "    Calls = Calls + 1",
        "    First = 1",
        "End Function",
        "Private Function GX() As Single",
        "    Trail = Trail & \"X\"",
        "    GX = 1",
        "End Function",
        "Private Function GS() As Single",
        "    GS = 1",
        "End Function",
        "Private Function GBig() As Single",
        "    Trail = Trail & \"B\"",
        "    GBig = 3E+38",
        "End Function",
        "Private Function GetH() As Host",
        "    Trail = Trail & \"H\"",
        "    Set GetH = New Host",
        "End Function",
        "Public Sub Main()",
        "    Dim h As Host, n0 As Host, o As Object, r As Pair, s(1 To 2) As Single, d As Double, e As Double, x As Double, y As Double, z As Double",
        "    Set h = New Host",
        "    Set o = h",
        "    On Error Resume Next",
        "    " + outside,
        "End Sub",
        "");

    private static Task AssertPrintsAsync(string inside, string outside, string expected)
        => AssertAlikeAsync(ProgramOf(outside), Host(inside), $"Completed | {expected} |");

    [TestMethod]
    // MEOVF
    [DataRow("F = 3E+38: Me.F = Me.F * 10: Debug.Print F & \"/\" & Err.Number", "3E+38/6")]
    [DataRow("F = 3E+38: Me.F = F * 10: Debug.Print F & \"/\" & Err.Number", "3E+38/6")]
    // MEOVF2
    [DataRow("D = 1E+308: Me.D = D / z: Debug.Print D & \"/\" & Err.Number", "1E+308/11")]
    [DataRow("D = 1E+39: F = 5: Me.F = D: Debug.Print F & \"/\" & Err.Number", "5/6")]
    [DataRow("D = 1E+308: mP = 5: Me.P = D * 10: Debug.Print mCalls & \"/\" & mP & \"/\" & Err.Number", "0/5/6")]
    [DataRow("D = 1E+308: mP = 5: P = D * 10: Debug.Print mCalls & \"/\" & mP & \"/\" & Err.Number", "0/5/6")]
    [DataRow("D = 1E+308: a(1) = 5: V = a: V(1) = D * 10: Debug.Print V(1) & \"/\" & Err.Number", "5/6")]
    [DataRow("D = 1E+308: a(1) = 5: V = a: Me.V(1) = D * 10: Debug.Print V(1) & \"/\" & Err.Number", "5/6")]
    [DataRow("D = 1E+308: a(1) = 5: w = a: w(1) = D * 10: Debug.Print w(1) & \"/\" & Err.Number", "5/6")]
    public Task AMemberNamedInItsClass_LetAValueThatOverflows_IsAsInExcel(string inside, string expected)
        => AssertPrintsAsync(inside, "h.Go", expected);

    [TestMethod]
    // MEOVF
    [DataRow("h.D = 1E+308: h.D = h.D * 10: Debug.Print h.D & \"/\" & Err.Number", "1E+308/6")]
    [DataRow("d = 1E+308: h.D = 5: h.D = d * 10: Debug.Print h.D & \"/\" & Err.Number", "5/6")]
    [DataRow("h.D = 1E+308: d = h.D * 10: Debug.Print d & \"/\" & Err.Number", "inf/6")]
    [DataRow("h.F = 3E+38: h.F = h.F * 10: Debug.Print h.F & \"/\" & Err.Number", "3E+38/6")]
    // MEOVF2
    [DataRow("d = 1E+308: h.D = 5: o.D = d * 10: Debug.Print h.D & \"/\" & Err.Number", "5/6")]
    [DataRow("d = 1E+308: h.D = 5: With h: .D = d * 10: End With: Debug.Print h.D & \"/\" & Err.Number", "5/6")]
    [DataRow("d = 1E+308: h.D = 5: h.D = d / z: Debug.Print h.D & \"/\" & Err.Number", "5/11")]
    [DataRow("d = 1E+39: h.F = 5: h.F = d: Debug.Print h.F & \"/\" & Err.Number", "5/6")]
    public Task AMemberOfAnObject_LetAValueThatOverflows_IsAsInExcel(string outside, string expected)
        => AssertPrintsAsync(string.Empty, outside, expected);

    // where the value is stored is left infinite: a function's result in its own body, a field of a record, a variable named through its module. No row of
    // Excel's for these.
    [TestMethod]
    [DataRow("h.Result", "inf/6")]
    [DataRow("d = 1E+308: r.D = d * 10: Debug.Print r.D & \"/\" & Err.Number", "inf/6")]
    [DataRow("d = 1E+308: With r: .D = d * 10: End With: Debug.Print r.D & \"/\" & Err.Number", "inf/6")]
    [DataRow("d = 1E+308: Program.Total = d * 10: Debug.Print Total & \"/\" & Err.Number", "inf/6")]
    public Task WhereAValueThatOverflowsIsStored_IsLeftInfinite(string outside, string expected)
        => AssertPrintsAsync(string.Empty, outside, expected);

    // 3.5 - 3.5 * 2 ^ -27 times 1 + 2 ^ -27 is a little less than 3.5 in the extended format, and 3.5 as a Double: a Long let the one is 3, the other 4.
    [TestMethod]
    // MEOVF2
    [DataRow("D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: Me.Q = Me.D * e: Debug.Print Q & \"/\" & Err.Number", "h.Go", "3/0")]
    [DataRow("D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: Me.Q = D * e: Debug.Print Q & \"/\" & Err.Number", "h.Go", "3/0")]
    // MEOVF
    [DataRow("", "h.D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: h.N = h.D * e: Debug.Print h.N & \"/\" & Err.Number", "3/0")]
    [DataRow("", "d = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: h.N = d * e: Debug.Print h.N & \"/\" & Err.Number", "3/0")]
    // MEOVF3: a property with only a Property Let, and a Currency property.
    [DataRow("D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: Me.Alone = D * e: Debug.Print LastAlone() & \"/\" & Err.Number", "h.Go", "3/0")]
    [DataRow("D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: Alone = D * e: Debug.Print LastAlone() & \"/\" & Err.Number", "h.Go", "3/0")]
    [DataRow("", "d = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: h.Alone = d * e: Debug.Print h.LastAlone() & \"/\" & Err.Number", "3/0")]
    [DataRow("", "x = 0.03125: y = 2 ^ -60: h.C = x + y: Debug.Print h.C & \"/\" & Err.Number", "0.0313/0")]
    [DataRow("", "h.D = 0.03125: y = 2 ^ -60: h.C = h.D + y: Debug.Print h.C & \"/\" & Err.Number", "0.0313/0")]
    // MEOVF4: a Single quotient let to a Double.
    [DataRow("F = 1: Me.D = 5: Me.D = Me.F / 3: Debug.Print D & \"/\" & Err.Number", "h.Go", "0.333333333333333/0")]
    [DataRow("", "h.P = GS() / 3: Debug.Print h.P & \"/\" & Err.Number", "0.333333333333333/0")]
    // no row of Excel's: the object of a With block that is Me.
    [DataRow("D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: With Me: .Alone = D * e: End With: Debug.Print LastAlone() & \"/\" & Err.Number", "h.Go", "3/0")]
    public Task AValueLetToAMember_IsRoundedOnce(string inside, string outside, string expected)
        => AssertPrintsAsync(inside, outside, expected);

    // MEOVF3: a call bound late gives the member what was stored in the type of the expression.
    [TestMethod]
    public Task AValueLetToAMember_OfAnObject_IsRoundedFromWhatWasStored()
        => AssertPrintsAsync(string.Empty, "d = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: o.N = d * e: Debug.Print h.N & \"/\" & Err.Number", "4/0");

    // MEOVF5: the calls of the index and of the value are made, the index first, before the division raises its error, and the Property Let is not called.
    [TestMethod]
    public Task AnIndexedPropertyLet_WhoseIndexDividesByZero_IsNotCalled()
        => AssertPrintsAsync(string.Empty, "h.Di(GX() / z) = GBig() * 10: Debug.Print Err.Number & \"/\" & Trail & \"/\" & h.Hits", "11/XB/0");

    [TestMethod]
    [Ignore("a With block of an object nested in another is not typed: the value is converted twice")]
    public Task AValueLetToAMember_InANestedWithBlock_IsRoundedOnce()
        => AssertPrintsAsync(string.Empty,
            "Set h.Child = New Host: d = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27\r\n    With h\r\n    With .Child\r\n    .N = d * e\r\n    End With\r\n"
                + "    End With\r\n    Debug.Print h.Child.N & \"/\" & Err.Number", "3/0");

    [TestMethod]
    [Ignore("a value past the range of a member's type is converted after the object is found to be Nothing")]
    public Task AValuePastTheMembersType_OfNothing_IsAnOverflow()
        => AssertPrintsAsync(string.Empty, "n0.N = 1E+300: Debug.Print Err.Number", "6");

    [TestMethod]
    [Ignore("an index past the range of its parameter's type is converted after the object is evaluated")]
    public Task AnIndexPastItsType_OfAPropertyLet_IsRaisedBeforeTheObjectIsEvaluated()
        => AssertPrintsAsync(string.Empty, "GetH().Di(GBig() * 10) = 1: Debug.Print Err.Number & \"/\" & Trail", "6/B");

    [TestMethod]
    [Ignore("an assignment that overflows a Single element evaluates the subscripts of its target twice")]
    public Task ASubscript_OfAnAssignmentThatOverflows_IsEvaluatedOnce()
        => AssertPrintsAsync(string.Empty, "s(First()) = 1E+300: Debug.Print Calls & \"/\" & Err.Number", "1/6");
}
