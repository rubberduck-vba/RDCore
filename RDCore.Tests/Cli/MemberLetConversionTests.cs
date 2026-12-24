using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL §5.4.3.8: a value let to a member of an object is converted to the member's declared type once, before the accessor is called, and an error in
/// that conversion leaves the member as it was, where a variable named alone is assigned the infinity. A row whose display name cites a probe is
/// Excel's; most rows print the target's value, then the error.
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
            "Public Got As Double",
            "Private mQ As Long",
            "Private mAlone As Long",
            "Private mC As Currency",
            "Private mP As Double",
            "Private mCalls As Long",
            "Public Property Let Di(ByVal i As Long, ByVal v As Double)",
            "Attribute Di.VB_UserMemId = 0",
            "    Hits = Hits + 1",
            "    Got = v",
            "End Property",
            "Public Property Let Vi(ByVal i As Long, ByVal v As Variant)",
            "    Hits = Hits + 1",
            "End Property",
            "Public Property Let Li(ByVal i As Long, ByVal v As Long)",
            "    Hits = Hits + 1",
            "End Property",
            "Public Sub TakeTwo(ByVal x As Long, ByVal y As Long)",
            "    Hits = Hits + 1",
            "End Sub",
            "Public Sub TakeLong(ByVal x As Long)",
            "    Hits = Hits + 1",
            "End Sub",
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
    [DataRow("F = 3E+38: Me.F = Me.F * 10: Debug.Print F & \"/\" & Err.Number", "3E+38/6", DisplayName = "MEOVF row 1")]
    [DataRow("F = 3E+38: Me.F = F * 10: Debug.Print F & \"/\" & Err.Number", "3E+38/6", DisplayName = "MEOVF row 2")]
    [DataRow("D = 1E+308: Me.D = D / z: Debug.Print D & \"/\" & Err.Number", "1E+308/11", DisplayName = "MEOVF2 row 1")]
    [DataRow("D = 1E+39: F = 5: Me.F = D: Debug.Print F & \"/\" & Err.Number", "5/6", DisplayName = "MEOVF2 row 2")]
    [DataRow("D = 1E+308: mP = 5: Me.P = D * 10: Debug.Print mCalls & \"/\" & mP & \"/\" & Err.Number", "0/5/6", DisplayName = "MEOVF2 row 3")]
    [DataRow("D = 1E+308: mP = 5: P = D * 10: Debug.Print mCalls & \"/\" & mP & \"/\" & Err.Number", "0/5/6", DisplayName = "MEOVF2 row 4")]
    [DataRow("D = 1E+308: a(1) = 5: V = a: V(1) = D * 10: Debug.Print V(1) & \"/\" & Err.Number", "5/6", DisplayName = "MEOVF2 row 5")]
    [DataRow("D = 1E+308: a(1) = 5: V = a: Me.V(1) = D * 10: Debug.Print V(1) & \"/\" & Err.Number", "5/6", DisplayName = "MEOVF2 row 6")]
    [DataRow("D = 1E+308: a(1) = 5: w = a: w(1) = D * 10: Debug.Print w(1) & \"/\" & Err.Number", "5/6", DisplayName = "MEOVF2 row 7")]
    public Task AMemberNamedInItsClass_LetAValueThatOverflows_IsAsInExcel(string inside, string expected)
        => AssertPrintsAsync(inside, "h.Go", expected);

    [TestMethod]
    [DataRow("h.D = 1E+308: h.D = h.D * 10: Debug.Print h.D & \"/\" & Err.Number", "1E+308/6", DisplayName = "MEOVF row 1")]
    [DataRow("d = 1E+308: h.D = 5: h.D = d * 10: Debug.Print h.D & \"/\" & Err.Number", "5/6", DisplayName = "MEOVF row 2")]
    [DataRow("h.D = 1E+308: d = h.D * 10: Debug.Print d & \"/\" & Err.Number", "inf/6", DisplayName = "MEOVF row 3")]
    [DataRow("h.F = 3E+38: h.F = h.F * 10: Debug.Print h.F & \"/\" & Err.Number", "3E+38/6", DisplayName = "MEOVF row 4")]
    [DataRow("d = 1E+308: h.D = 5: o.D = d * 10: Debug.Print h.D & \"/\" & Err.Number", "5/6", DisplayName = "MEOVF2 row 1")]
    [DataRow("d = 1E+308: h.D = 5: With h: .D = d * 10: End With: Debug.Print h.D & \"/\" & Err.Number", "5/6", DisplayName = "MEOVF2 row 2")]
    [DataRow("d = 1E+308: h.D = 5: h.D = d / z: Debug.Print h.D & \"/\" & Err.Number", "5/11", DisplayName = "MEOVF2 row 3")]
    [DataRow("d = 1E+39: h.F = 5: h.F = d: Debug.Print h.F & \"/\" & Err.Number", "5/6", DisplayName = "MEOVF2 row 4")]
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
    [DataRow("D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: Me.Q = Me.D * e: Debug.Print Q & \"/\" & Err.Number", "h.Go", "3/0", DisplayName = "MEOVF2 row 1")]
    [DataRow("D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: Me.Q = D * e: Debug.Print Q & \"/\" & Err.Number", "h.Go", "3/0", DisplayName = "MEOVF2 row 2")]
    [DataRow("", "h.D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: h.N = h.D * e: Debug.Print h.N & \"/\" & Err.Number", "3/0", DisplayName = "MEOVF row 1")]
    [DataRow("", "d = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: h.N = d * e: Debug.Print h.N & \"/\" & Err.Number", "3/0", DisplayName = "MEOVF row 2")]
    // a property with only a Property Let, and a Currency property.
    [DataRow("D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: Me.Alone = D * e: Debug.Print LastAlone() & \"/\" & Err.Number", "h.Go", "3/0", DisplayName = "MEOVF3 row 1")]
    [DataRow("D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: Alone = D * e: Debug.Print LastAlone() & \"/\" & Err.Number", "h.Go", "3/0", DisplayName = "MEOVF3 row 2")]
    [DataRow("", "d = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: h.Alone = d * e: Debug.Print h.LastAlone() & \"/\" & Err.Number", "3/0", DisplayName = "MEOVF3 row 3")]
    [DataRow("", "x = 0.03125: y = 2 ^ -60: h.C = x + y: Debug.Print h.C & \"/\" & Err.Number", "0.0313/0", DisplayName = "MEOVF3 row 4")]
    [DataRow("", "h.D = 0.03125: y = 2 ^ -60: h.C = h.D + y: Debug.Print h.C & \"/\" & Err.Number", "0.0313/0", DisplayName = "MEOVF3 row 5")]
    // a Single quotient let to a Double.
    [DataRow("F = 1: Me.D = 5: Me.D = Me.F / 3: Debug.Print D & \"/\" & Err.Number", "h.Go", "0.333333333333333/0", DisplayName = "MEOVF4 row 1")]
    [DataRow("", "h.P = GS() / 3: Debug.Print h.P & \"/\" & Err.Number", "0.333333333333333/0", DisplayName = "MEOVF4 row 2")]
    // no row of Excel's: the object of a With block that is Me.
    [DataRow("D = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: With Me: .Alone = D * e: End With: Debug.Print LastAlone() & \"/\" & Err.Number", "h.Go", "3/0")]
    public Task AValueLetToAMember_IsRoundedOnce(string inside, string outside, string expected)
        => AssertPrintsAsync(inside, outside, expected);

    // a call bound late gives the member what was stored in the type of the expression.
    [TestMethod]
    [DataRow("d = 1 + 2 ^ -27: e = 3.5 - 3.5 * 2 ^ -27: o.N = d * e: Debug.Print h.N & \"/\" & Err.Number", "4/0", DisplayName = "MEOVF3 late bound")]
    public Task AValueLetToAMember_OfAnObject_IsRoundedFromWhatWasStored(string outside, string expected)
        => AssertPrintsAsync(string.Empty, outside, expected);

    // the calls of the index and of the value are made, the index first, before the division raises its error, and the Property Let is not called.
    [TestMethod]
    [DataRow("h.Di(GX() / z) = GBig() * 10: Debug.Print Err.Number & \"/\" & Trail & \"/\" & h.Hits", "11/XB/0", DisplayName = "MEOVF5 index divides by zero")]
    public Task AnIndexedPropertyLet_WhoseIndexDividesByZero_IsNotCalled(string outside, string expected)
        => AssertPrintsAsync(string.Empty, outside, expected);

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

    // an indexed Property Let is given its value converted to the type of its value parameter, from the 80 bits. A row with no display name is not Excel's.
    [TestMethod]
    [DataRow("h.Di(1) = GBig() * 10: Debug.Print h.Got & \"/\" & h.Hits & \"/\" & Err.Number", "3.00000000549776E+39/1/0", DisplayName = "MEOVF6 past a Single")]
    [DataRow("d = 1E+308: h.Di(1) = d * 10: Debug.Print h.Hits & \"/\" & Err.Number", "0/6")]
    [DataRow("s(1) = 1: h.Di(1) = s(1) / 3: Debug.Print h.Got & \"/\" & Err.Number", "0.333333333333333/0")]
    public Task AValueLetToAnIndexedProperty_IsConvertedFromThe80Bits(string outside, string expected)
        => AssertPrintsAsync(string.Empty, outside, expected);

    // a public variable that holds a value past the value's own type is let it, as the value parameter of a Property Let is given it. Not a row of Excel's.
    [TestMethod]
    public Task AValuePastItsOwnType_ThatAPublicVariableHolds_IsLetToIt()
        => AssertPrintsAsync(string.Empty, "h.D = GBig() * 10: Debug.Print h.D & \"/\" & Err.Number", "3.00000000549776E+39/0");

    // an index or an argument is converted to its parameter's type before the object is evaluated: the function that gives the object is not called, and an
    // object that is Nothing is not found to be. A row with no display name is not Excel's.
    [TestMethod]
    [DataRow("GetH().Di(GBig() * 10) = 1", DisplayName = "MEOVF5 an index, the object a call returns")]
    [DataRow("GetH().TakeLong GBig() * 10", DisplayName = "MEOVF6 an argument, the object a call returns")]
    [DataRow("n0.Di(GBig() * 10) = 1", DisplayName = "MEOVF6 an index, of Nothing")]
    [DataRow("n0.TakeLong GBig() * 10", DisplayName = "an argument, of Nothing")]
    public Task AnArgumentPastItsType_IsRaisedBeforeTheObjectIsEvaluated(string statement)
        => AssertPrintsAsync(string.Empty, statement + ": Debug.Print Err.Number & \"/\" & Trail", "6/B");

    // a Variant member, whose type says nothing of the index, and a value parameter that does not hold the value raise the error at
    // once; a value that fits its own type is converted where the call is bound, after the next argument's error, and after the object is found to be
    // Nothing when it is the value let. A row with no display name is not Excel's.
    [TestMethod]
    [DataRow("n0.V(GBig() * 10) = 1", "6/B")]
    [DataRow("h.Di(GX() * 1E+300) = CLng(\"x\")", "13/X", DisplayName = "MEOVF6 an index past a Long, then a type mismatch")]
    [DataRow("h.TakeTwo GX() * 1E+300, CLng(\"x\")", "13/X", DisplayName = "MEOVF6 an argument past a Long, then a type mismatch")]
    [DataRow("h.Vi(GX() / z) = GBig() * 10", "6/XB", DisplayName = "MEOVF6 a Variant value parameter")]
    [DataRow("h.Li(GX() / z) = GBig() * 10", "6/XB", DisplayName = "MEOVF6 a Long value parameter")]
    [DataRow("n0.Di(1) = GBig() * 10", "91/B", DisplayName = "MEOVF6 a value held, of Nothing")]
    public Task AnErrorOfAnArgument_IsRaisedWhereItWas(string statement, string expected)
        => AssertPrintsAsync(string.Empty, statement + ": Debug.Print Err.Number & \"/\" & Trail", expected);

    // the default member that is called says nothing of the index: its error is raised at once.
    [TestMethod]
    [Ignore("h(1) = 5 is refused when the class's default property can only be written")]
    [DataRow("n0(GBig() * 10) = 1", "6/B")]
    [DataRow("GetH()(GBig() * 10) = 1", "6/B")]
    public Task AnErrorOfAnArgument_OfADefaultMember_IsRaisedWhereItWas(string statement, string expected)
        => AssertPrintsAsync(string.Empty, statement + ": Debug.Print Err.Number & \"/\" & Trail", expected);

    [TestMethod]
    [Ignore("an argument past its parameter's type but not its own is converted after the object is evaluated")]
    [DataRow("GetH().Di(GX() * 1E+300) = 1", "6/X", DisplayName = "MEOVF6 a Double product past a Long index")]
    public Task AnIndexPastALong_IsRaisedBeforeTheObjectIsEvaluated(string statement, string expected)
        => AssertPrintsAsync(string.Empty, statement + ": Debug.Print Err.Number & \"/\" & Trail", expected);

    [TestMethod]
    [Ignore("an assignment that overflows a Single element evaluates the subscripts of its target twice")]
    public Task ASubscript_OfAnAssignmentThatOverflows_IsEvaluatedOnce()
        => AssertPrintsAsync(string.Empty, "s(First()) = 1E+300: Debug.Print Calls & \"/\" & Err.Number", "1/6");
}
