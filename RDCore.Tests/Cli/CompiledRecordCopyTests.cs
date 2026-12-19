using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A whole record let to a record variable or to an element of an array of records (<c>A(I) = B(J)</c>, <c>R = A(I)</c>, <c>A(I) = R</c>), compiled: a copy
/// of the source (MS-VBAL §5.5.1.2.8) written where the target's record is (MS-VBAL §5.4.3.8), as the interpreter writes it. A program runs the same either
/// way.
/// </summary>
[TestClass]
public sealed class CompiledRecordCopyTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Thing", ClassModule("Thing",
            "Option Explicit",
            "Public Name As String",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"-\"; Name;",
            "End Sub")),
        ("Keeper", ClassModule("Keeper",
            "Option Explicit",
            "Private Type TState",
            "    N As Long",
            "    Name As String",
            "End Type",
            "Private this As TState",
            "Public Function Swapped(ByVal N As Long) As String",
            "    Dim Fresh As TState, Old As TState",
            "    Old = this",
            "    Fresh.N = N",
            "    Fresh.Name = \"n\" & N",
            "    this = Fresh",
            "    Fresh.N = 0",
            "    Swapped = Old.N & Old.Name & \"/\" & this.N & this.Name & \" \"",
            "End Function")),
    ];

    private static string Module(params string[] lines) => Program([
        "Option Explicit",
        "Private Type TPoint", "    X As Long", "    Y As Double", "End Type",
        "Private Type TItem",
        "    N As Long", "    Small As Integer", "    Flag As Boolean", "    Text As String", "    V As Variant", "    At As TPoint", "    Held As Thing",
        "    Cells(0 To 2) As Long", "    Rows() As TPoint",
        "End Type",
        "Private Src As TItem",
        "Private Out As TItem",
        "Private Dyn() As TItem",
        "Private Never() As TItem",
        "Private I As Long",
        "Private J As Long",
        .. lines]);

    // a Thing named name.
    private static readonly string[] Named =
    [
        "Private Function Named(ByVal Name As String) As Thing",
        "    Set Named = New Thing",
        "    Named.Name = Name",
        "End Function",
    ];

    // Src given a value in each field, then Copy, which copies it along the chain into Out; then Src's fields written again, which Out shares none of.
    private static string Chain(params string[] copies) => Module([
        "Public Sub Main()",
        "    Dim M() As TItem, K As TItem",
        "    ReDim M(1 To 2)",
        "    ReDim Dyn(1 To 2)",
        "    ReDim Src.Rows(0 To 1)",
        "    Src.N = 7: Src.Small = 3: Src.Flag = True: Src.Text = \"seven\": Src.V = 2.5: Src.At.X = 4: Src.At.Y = 0.25",
        "    Set Src.Held = Named(\"made\")",
        "    Src.Cells(1) = 9: Src.Rows(1).X = 11",
        "    I = 1: J = 1",
        "    Copy M, K",
        "    Src.N = 0: Src.Text = \"\": Src.V = Empty: Src.At.X = 0: Src.Cells(1) = 0: Src.Rows(1).X = 0",
        "    Set Src.Held = Nothing",
        "    Debug.Print Out.N & \"|\" & Out.Small & \"|\" & Out.Flag & \"|\" & Out.Text & \"|\" & Out.V & \"|\" & Out.At.X & \"|\" & Out.At.Y & \"|\" & _",
        "        Out.Held.Name & \"|\" & Out.Cells(1) & \"|\" & Out.Rows(1).X",
        "End Sub",
        "Private Sub Copy(P() As TItem, Q As TItem)",
        "    Dim A(1 To 3) As TItem, R As TItem, G(1 To 3, 1 To 2) As TItem",
        .. copies.Select(copy => "    " + copy),
        "End Sub",
        .. Named]);

    // the copies of procedure, each run by compiled code: none stepped by the interpreter, run as a support call, or declined.
    private static async Task AssertCopiedByCompiledCodeAsync(string program, string procedure, string expected)
    {
        var result = await AssertAlikeAsync(program, procedure, recoveries: 0, classes: Classes, expected: expected);
        Assert.AreEqual(string.Empty, string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")),
            $"what of {procedure} the interpreter runs alone");
        Assert.AreEqual(string.Empty, string.Join("; ", result.SupportCalls.Select(reason => $"{reason.Kind} {reason.Detail}")),
            $"what of {procedure} the interpreter runs as a support call");
    }

    [TestMethod]
    [DataRow("A(2) = Src: Out = A(2)", DisplayName = "into an element of a local array and out of it")]
    [DataRow("R = Src: Out = R", DisplayName = "into a local record and out of it")]
    [DataRow("Dyn(2) = Src: Out = Dyn(2)", DisplayName = "an array of the module")]
    [DataRow("P(1) = Src: Out = P(1)", DisplayName = "an array parameter")]
    [DataRow("Q = Src: Out = Q", DisplayName = "a record parameter")]
    [DataRow("G(3, 2) = Src: Out = G(3, 2)", DisplayName = "an array of two dimensions")]
    [DataRow("A(2) = Src: A(3) = A(2): Out = A(3)", DisplayName = "from an element to another of the same array")]
    [DataRow("R = Src: A(1) = R: Dyn(1) = A(1): P(2) = Dyn(1): Out = P(2)", DisplayName = "across arrays")]
    [DataRow("A(1) = Src: A(I) = A(J): Out = A(1)", DisplayName = "an element to itself")]
    [DataRow("Out = Src: Out = Out", DisplayName = "a record to itself")]
    public async Task ARecordCopied_HoldsEveryFieldOfTheSource_AndSharesNoneOfThem(string copies)
        => await AssertCopiedByCompiledCodeAsync(Chain(copies.Split(": ")), "Copy", "7|3|True|seven|2.5|4|0.25|made|9|11");

    // the record field of an object (`this`), copied out of and into, by the object's own member.
    [TestMethod]
    public async Task TheRecordFieldOfAnObject_IsCopiedOutAndIn()
        => await AssertCopiedByCompiledCodeAsync(Module([
            "Public Sub Main()",
            "    Dim K As New Keeper",
            "    Debug.Print K.Swapped(1); K.Swapped(2)",
            "End Sub"]), "Swapped", "0/1n1 1n1/2n2 ");

    // an element of an array field of a record, copied out of it and into another element of it.
    [TestMethod]
    public async Task AnElementOfAnArrayFieldOfARecord_IsCopiedOutAndIn()
        => await AssertCopiedByCompiledCodeAsync(Module([
            "Public Sub Main()",
            "    ReDim Src.Rows(0 To 2)",
            "    Src.Rows(1).X = 5: Src.Rows(1).Y = 0.5",
            "    Copy",
            "    Src.Rows(1).X = 0",
            "    Debug.Print Src.Rows(0).X; Src.Rows(0).Y; Src.Rows(2).X; Src.Rows(1).X",
            "End Sub",
            "Private Sub Copy()",
            "    Dim Pt As TPoint",
            "    Pt = Src.Rows(1)",
            "    Src.Rows(0) = Pt",
            "    Src.Rows(2) = Src.Rows(1)",
            "End Sub"]), "Copy", " 5  0.5  5  0 ");

    // the copy is written where the element's record is: a With block of the element, and a ByRef parameter given one of its fields, read it.
    [TestMethod]
    public async Task AnElementCopiedInsideAWithBlockOfIt_IsReadThroughTheBlock()
        => await AssertCopiedByCompiledCodeAsync(Module([
            "Public Sub Main()",
            "    Src.N = 7",
            "    Copy",
            "    Debug.Print Out.N",
            "End Sub",
            "Private Sub Copy()",
            "    Dim A(1 To 2) As TItem",
            "    With A(1)",
            "        A(1) = Src",
            "        Out.N = .N",
            "    End With",
            "End Sub"]), "Copy", "7");

    [TestMethod]
    public async Task AnElementCopiedWhileAByRefParameterHoldsItsField_IsReadThroughTheParameter()
        => await AssertAlikeAsync(Module([
            "Public Sub Main()",
            "    ReDim Dyn(1 To 2)",
            "    Src.N = 7",
            "    Copy Dyn(1).N",
            "    Debug.Print Out.N; Dyn(1).N",
            "End Sub",
            "Private Sub Copy(ByRef N As Long)",
            "    Dyn(1) = Src",
            "    Out.N = N",
            "End Sub"]), Classes, expected: " 7  7");

    // an object the target's object field held is let go of by the copy, then and there; Class_Terminate prints its name.
    [TestMethod]
    public async Task TheObjectARecordHeld_IsLetGoOfWhenARecordIsCopiedOverIt()
        => await AssertAlikeAsync(Module([
            "Public Sub Main()",
            "    Set Src.Held = Named(\"made\")",
            "    Copy",
            "    Debug.Print \"|\";",
            "End Sub",
            "Private Sub Copy()",
            "    Dim A(1 To 2) As TItem, R As TItem",
            "    Set A(1).Held = Named(\"old\")",
            "    Set R.Held = Named(\"older\")",
            "    Debug.Print \"a\";",
            "    A(1) = Src",
            "    Debug.Print \"b\";",
            "    R = A(2)",
            "    Debug.Print \"c\";",
            "End Sub",
            .. Named]), Classes, expected: "a-oldb-olderc|");

    // an element outside its array, or of an array never dimensioned: error 9, raised by the copy, under On Error Resume Next and in the caller's handler.
    [TestMethod]
    [DataRow("A(3) = Src", DisplayName = "the target outside its array")]
    [DataRow("Out = Dyn(5)", DisplayName = "the source outside its array")]
    [DataRow("Out = Never(1)", DisplayName = "the source in an array never dimensioned")]
    [DataRow("Never(1) = A(1)", DisplayName = "the target in an array never dimensioned")]
    public async Task AnElementNotInItsArray_RaisesError9(string copy)
    {
        await AssertAlikeAsync(Module([
            "Public Sub Main()",
            "    ReDim Dyn(1 To 2)",
            "    Src.N = 7",
            "    Copy",
            "    On Error GoTo Failed",
            "    Unhandled",
            "    Exit Sub",
            "Failed:",
            "    Debug.Print \"|\"; Err.Number; Out.N",
            "End Sub",
            "Private Sub Copy()",
            "    Dim A(1 To 2) As TItem",
            "    On Error Resume Next",
            $"    {copy}",
            "    Debug.Print Err.Number; Out.N;",
            "End Sub",
            "Private Sub Unhandled()",
            "    Dim A(1 To 2) As TItem",
            $"    {copy}",
            "    Debug.Print \"not raised\"",
            "End Sub"]), Classes, expected: " 9  0 | 9  0");
    }

    // the shape of the bench case Arrays.BenchRecordCopy: each copy compiled, the loop run by compiled code from start to end.
    [TestMethod]
    public async Task TheBenchCaseOfCopies_IsRunByCompiledCodeAlone()
    {
        var result = await AssertAlikeAsync(Module([
            "Private Type OrderLine", "    Quantity As Long", "    Price As Double", "    Total As Double", "End Type",
            "Public Sub Main()",
            "    Debug.Print Copied()",
            "End Sub",
            "Private Function Copied() As Double",
            "    Dim Lines() As OrderLine",
            "    Dim Copies() As OrderLine",
            "    ReDim Lines(1 To 100)",
            "    ReDim Copies(1 To 100)",
            "    Dim Line As OrderLine",
            "    Dim I As Long",
            "    For I = 1 To 100",
            "        Lines(I).Quantity = I Mod 10 + 1",
            "        Copies(I) = Lines(I)",
            "        Line = Copies(I)",
            "        Line.Total = Line.Quantity * 2",
            "        Lines(I) = Line",
            "    Next",
            "    Copied = Lines(100).Total + Copies(99).Quantity",
            "End Function"]), "Copied", recoveries: 0, classes: Classes, expected: "12");
        Assert.IsEmpty(result.Stepped, string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));
        Assert.IsEmpty(result.SupportCalls, string.Join("; ", result.SupportCalls.Select(reason => $"{reason.Kind} {reason.Detail}")));
        // the two ReDim statements, which the interpreter runs (ArrayStatementStep): none of the 300 copies.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(2, result.Body!.SupportCallsMade, "support calls made");
        }
    }
}
