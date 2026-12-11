using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.2.21</strong>: a <c>With</c> block of a record in an array keeps a place in the array until its <c>End With</c>, or until the
/// procedure returns, and locks the arrays its own expression subscripts while it does: each resizable one, and a fixed-size one a resizable one comes
/// after in it. <c>ReDim</c>, <c>ReDim Preserve</c>, <c>Erase</c> and an array assignment of a locked array raise error 10 and leave it as it was; a
/// record assignment over a record that holds one is not refused. Observed in Excel (64-bit, en-US).
/// </summary>
[TestClass]
public sealed class WithBlockArrayLockTests
{
    private static readonly (string Name, string Source) Shapes = ("Shapes", StandardModule("Shapes",
        "Option Explicit",
        "Public Type Pair", "    X As Long", "    Y As Long", "End Type",
        "Public Type Quad", "    A As Long", "    P As Pair", "    D As Long", "End Type",
        "Public Type Row", "    N As Long", "    Dyn() As Pair", "    Tail As Long", "End Type",
        "Public Type Fixer", "    N As Long", "    Fixed(1) As Pair", "    Tail As Long", "End Type",
        "Public G() As Quad",
        "Public Sub FillRow(r As Row, ByVal base As Long)",
        "    r.N = base + 1",
        "    ReDim r.Dyn(1)",
        "    r.Dyn(0).X = base + 2: r.Dyn(0).Y = base + 3: r.Dyn(1).X = base + 4: r.Dyn(1).Y = base + 5",
        "    r.Tail = base + 6",
        "End Sub",
        "Public Function DynOf(r As Row) As String",
        "    On Error Resume Next",
        "    Dim u As Long",
        "    u = -1: u = UBound(r.Dyn)",
        "    DynOf = u",
        "    If u >= 1 Then DynOf = DynOf & \" \" & r.Dyn(1).X & \" \" & r.Dyn(1).Y",
        "    Err.Clear",
        "End Function",
        "Public Function LeftByGoTo() As Long",
        "    On Error Resume Next",
        "    ReDim G(1)",
        "    With G(0).P",
        "        GoTo Out",
        "    End With",
        "Out:",
        "    ReDim Preserve G(3)",
        "    LeftByGoTo = Err.Number",
        "End Function"));

    // a(0) and a(1) hold Dyn(0 To 1), Dyn(1) being 4 5 and 14 15; d and f(0) as a(0), f(1) as a(1); r holds Dyn(1) 94 95; b is two empty rows.
    private const string Setup = "On Error Resume Next ;; Dim a() As Row, b() As Row, d As Row, f(1) As Row, r As Row ;; ReDim a(1) ;; ReDim b(1) ;; "
        + "FillRow a(0), 0 ;; FillRow a(1), 10 ;; FillRow d, 0 ;; FillRow f(0), 0 ;; FillRow f(1), 10 ;; FillRow r, 90 ;; ";

    private static async Task<string> RunAsync(string body)
        => string.Join(" ", await ModuleWorkspace.RunAsync([], [Shapes], RecordPlaceWithBlockTests.Program("", Setup + body)));

    [TestMethod]
    [DataRow("With a(0).Dyn(1) ;; ReDim Preserve a(3) ;; P Err.Number ;; End With ;; P UBound(a)", "10|1|", DisplayName = "ReDim Preserve of the array")]
    [DataRow("With a(0).Dyn(1) ;; ReDim a(1) ;; P Err.Number ;; End With ;; P DynOf(a(0))", "10|1 4 5|", DisplayName = "ReDim of the array")]
    [DataRow("With a(0).Dyn(1) ;; Erase a ;; P Err.Number ;; End With ;; P UBound(a)", "10|1|", DisplayName = "Erase of the array")]
    [DataRow("With a(0).Dyn(1) ;; a = b ;; P Err.Number ;; End With ;; P DynOf(a(0))", "10|1 4 5|", DisplayName = "the array assigned another")]
    [DataRow("With a(0).Dyn(1) ;; ReDim Preserve a(0).Dyn(3) ;; P Err.Number ;; End With ;; P DynOf(a(0))", "10|1 4 5|",
        DisplayName = "ReDim Preserve of the element's array field")]
    [DataRow("With a(0).Dyn(1) ;; Erase a(0).Dyn ;; P Err.Number ;; End With ;; P DynOf(a(0))", "10|1 4 5|",
        DisplayName = "Erase of the element's array field")]
    [DataRow("With a(0) ;; ReDim Preserve a(3) ;; P Err.Number ;; End With ;; P UBound(a)", "10|1|", DisplayName = "the array of a record element")]
    [DataRow("With d.Dyn(0) ;; ReDim Preserve d.Dyn(3) ;; P Err.Number ;; End With ;; P DynOf(d)", "10|1 4 5|",
        DisplayName = "ReDim Preserve of a record variable's array field")]
    [DataRow("With d.Dyn(0) ;; Erase d.Dyn ;; P Err.Number ;; End With ;; P DynOf(d)", "10|1 4 5|", DisplayName = "Erase of a record variable's array field")]
    [DataRow("With f(0).Dyn(1) ;; Erase f ;; P Err.Number ;; End With ;; P f(0).N ;; P DynOf(f(0))", "10|1|1 4 5|",
        DisplayName = "Erase of a fixed-size array a resizable one comes after")]
    [DataRow("With f(0).Dyn(1) ;; ReDim Preserve f(0).Dyn(3) ;; P Err.Number ;; End With ;; P DynOf(f(0))", "10|1 4 5|",
        DisplayName = "ReDim Preserve of the array field of a fixed-size array's element")]
    [DataRow("Dim x() As Fixer ;; ReDim x(1) ;; With x(0).Fixed(1) ;; ReDim Preserve x(3) ;; P Err.Number ;; End With ;; P UBound(x)", "10|1|",
        DisplayName = "the array of an element of a fixed-size array field")]
    [DataRow("With a(0) ;; With .Dyn(1) ;; ReDim Preserve a(0).Dyn(3) ;; P Err.Number ;; End With ;; End With ;; P DynOf(a(0))", "10|1 4 5|",
        DisplayName = "the element's array field, from a block nested in the element's")]
    [DataRow("With a(0) ;; With .Dyn(1) ;; ReDim Preserve a(3) ;; P Err.Number ;; End With ;; End With ;; P UBound(a)", "10|1|",
        DisplayName = "the array, from a block nested in the element's")]
    [DataRow("P LeftByGoTo() ;; P UBound(G) ;; Err.Clear ;; ReDim Preserve G(5) ;; P Err.Number ;; P UBound(G)", "10|1|0|5|",
        DisplayName = "a block left by GoTo, until the procedure returns")]
    public async Task AnArrayTheBlockSubscripts_IsLockedWhileTheBlockIsOpen(string body, string expected)
        => Assert.AreEqual(expected, await RunAsync(body));

    [TestMethod]
    [DataRow("With a(0).Dyn(1) ;; ReDim Preserve a(1).Dyn(3) ;; P Err.Number ;; End With ;; P DynOf(a(1))", "0|3 14 15|",
        DisplayName = "another element's array field")]
    [DataRow("With a(0) ;; ReDim Preserve a(0).Dyn(3) ;; P Err.Number ;; End With ;; P DynOf(a(0))", "0|3 4 5|",
        DisplayName = "the array field of the element the block names")]
    [DataRow("With a(0) ;; Erase a(0).Dyn ;; P Err.Number ;; End With ;; P DynOf(a(0))", "0|-1|", DisplayName = "Erase of the element's own array field")]
    [DataRow("Dim q(1) As Quad ;; q(0).P.Y = 3 ;; q(1).A = 5 ;; With q(0).P ;; Erase q ;; P Err.Number ;; End With ;; P q(0).P.Y & \" \" & q(1).A", "0|0 0|",
        DisplayName = "a fixed-size array no resizable one comes after, cleared in place")]
    [DataRow("Dim x() As Fixer ;; ReDim x(1) ;; x(0).Fixed(1).X = 4 ;; x(0).Tail = 6 ;; With x(0).Fixed(1) ;; Erase x(0).Fixed ;; P Err.Number ;; End With"
        + " ;; P x(0).Fixed(1).X & \" \" & x(0).Tail", "0|0 6|", DisplayName = "a fixed-size array field, cleared in place")]
    [DataRow("With a(0).Dyn(1) ;; End With ;; ReDim Preserve a(3) ;; P Err.Number ;; P UBound(a)", "0|3|", DisplayName = "after End With")]
    [DataRow("With f(0) ;; With .Dyn(1) ;; Erase f ;; P Err.Number ;; End With ;; End With ;; P f(0).N ;; P DynOf(f(0))", "0|0|-1|",
        DisplayName = "a fixed-size array, from a block nested in its element's, which subscripts no resizable array before the dot")]
    [DataRow("With f(0) ;; With .Dyn(1) ;; Erase f ;; P f(0).N ;; P DynOf(f(0)) ;; P f(1).N ;; P DynOf(f(1)) ;; P .X ;; .X = 7 ;; P Err.Number ;; P .X"
        + " ;; End With ;; P .N ;; End With ;; P f(0).N ;; P DynOf(f(0))", "0|-1|0|-1|4|0|7|0|0|-1|",
        DisplayName = "the inner block after that Erase: the arrays by name at once, and through the block the array it found")]
    [DataRow("With f(0) ;; With .Dyn(1) ;; End With ;; Erase f ;; P Err.Number ;; End With ;; P DynOf(f(0))", "0|-1|",
        DisplayName = "a fixed-size array, after the End With of the block nested in its element's")]
    [DataRow("ReDim G(1) ;; With G(0).P ;; End With ;; ReDim Preserve G(3) ;; P Err.Number ;; P UBound(G)", "0|3|",
        DisplayName = "a module's array, after End With")]
    public async Task AnArrayTheBlockDoesNotLock_IsResizedOrErased(string body, string expected)
        => Assert.AreEqual(expected, await RunAsync(body));

    // a record assigned over one that holds an array the block locks is not refused: the field is given another array, which the block does not lock. The
    // block keeps the place it found, in the array the field held before (RD-VBA's: MS-VBA's is memory it has freed). Prints the error, .X, the error of
    // .X = 7, .X, then the record's N and its array field after the block.
    [TestMethod]
    [DataRow("a(0)", DisplayName = "an element of an array")]
    [DataRow("d", DisplayName = "a record variable")]
    [DataRow("f(0)", DisplayName = "an element of a fixed-size array")]
    public async Task ARecordAssignedOverALockedArray_IsNotRefused_AndTheBlockKeepsItsPlace(string record)
        => Assert.AreEqual("0|4|0|7|91|1 94 95|", await RunAsync(
            $"With {record}.Dyn(1) ;; {record} = r ;; P Err.Number ;; P .X ;; .X = 7 ;; P Err.Number ;; P .X ;; End With ;; P {record}.N"
            + $" ;; P DynOf({record})"));

    [TestMethod]
    public async Task TheArrayARecordAssignmentGivesTheField_IsNotLocked()
        => Assert.AreEqual("0|0|3 94 95|", await RunAsync(
            "With a(0).Dyn(1) ;; a(0) = r ;; P Err.Number ;; ReDim Preserve a(0).Dyn(3) ;; P Err.Number ;; End With ;; P DynOf(a(0))"));
}
