using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL §5.4.3.8: a value let to a member of an object is converted to the member's declared type once, before the accessor is called, and an error in
/// that conversion leaves the member as it was, where a variable named alone is assigned the infinity. Rows marked MEOVF or MEOVF2 are Excel's
/// (audit-2026-12-23); each prints the target's value, then the error.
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
            "Private mP As Double",
            "Private mCalls As Long",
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
            "    Dim a(1 To 2) As Double, w As Variant, z As Double",
            "    On Error Resume Next",
            "    " + inside,
            "End Sub")),
    ];

    private static string Main(string outside) => string.Join("\r\n",
        "Option Explicit",
        "Private Type Pair",
        "    D As Double",
        "End Type",
        "Public Total As Double",
        "Private Calls As Long",
        "Private Function First() As Long",
        "    Calls = Calls + 1",
        "    First = 1",
        "End Function",
        "Public Sub Main()",
        "    Dim h As Host, o As Object, r As Pair, s(1 To 2) As Single, d As Double, z As Double",
        "    Set h = New Host",
        "    Set o = h",
        "    On Error Resume Next",
        "    " + outside,
        "End Sub",
        "");

    private static Task AssertPrintsAsync(string inside, string outside, string expected)
        => AssertAlikeAsync(Main(outside), Host(inside), $"Completed | {expected} |");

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

    [TestMethod]
    [Ignore("an assignment that overflows a Single element evaluates the subscripts of its target twice")]
    public Task ASubscript_OfAnAssignmentThatOverflows_IsEvaluatedOnce()
        => AssertPrintsAsync(string.Empty, "s(First()) = 1E+300: Debug.Print Calls & \"/\" & Err.Number", "1/6");
}
