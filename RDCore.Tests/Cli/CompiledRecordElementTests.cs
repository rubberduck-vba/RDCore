using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A field of a record that is an element of an array (<c>A(I).X</c>), compiled: the element found in its array each time, and its field read and written
/// as the field of a record variable is, whatever the field's type and wherever the array is held. The value a Let assigns is evaluated before the element
/// is found (MS-VBAL §5.4.3.8), and an element outside its array raises error 9. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledRecordElementTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Thing", ClassModule("Thing",
            "Option Explicit",
            "Public Name As String",
            "Public Size As Long",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"-\"; Name;",
            "End Sub",
            "Public Sub Grow(ByVal By As Long)",
            "    Size = Size + By",
            "End Sub")),
        ("Two", ClassModule("Two",
            "Option Explicit",
            "Public Property Get Value() As Long",
            "Attribute Value.VB_UserMemId = 0",
            "    Value = 2",
            "End Property")),
        ("Shelf", ClassModule("Shelf",
            "Option Explicit",
            "Private Type TItem",
            "    N As Long",
            "    Name As String",
            "End Type",
            "Private Type TShelf",
            "    Items(1 To 3) As TItem",
            "End Type",
            "Private this As TShelf",
            "Private Items(1 To 3) As TItem",
            "Public Function Fill(ByVal By As Long) As String",
            "    Dim I As Long",
            "    For I = 1 To 3",
            "        this.Items(I).N = this.Items(I).N + By * I",
            "        Items(I).N = this.Items(I).N + 1",
            "        Items(I).Name = Items(I).Name & \"i\"",
            "    Next",
            "    Fill = this.Items(3).N & \" \" & Items(3).N & \" \" & Items(2).Name",
            "End Function")),
    ];

    private static string Module(params string[] lines) => Program([
        "Option Explicit",
        "Private Type TPoint", "    X As Long", "    Y As Double", "End Type",
        "Private Type TItem",
        "    N As Long", "    Small As Integer", "    Flag As Boolean", "    Text As String", "    V As Variant", "    At As TPoint", "    Held As Thing",
        "    Cells(0 To 2) As Long", "    Rows() As TPoint",
        "End Type",
        "Private Stock(1 To 3) As TItem",
        "Private I As Long",
        "Private A() As TItem",
        .. lines]);

    // the program run both ways, printing expected; and procedure compiled, each of its statements run by compiled code.
    private static async Task AssertCompiledAsync(string expected, string procedure, params string[] lines)
    {
        var compiled = await AssertAlikeAsync(Module(lines), Classes, expected: expected);
        Assert.IsTrue(compiled.TryGetValue(procedure, out var result), $"{procedure} was not called");
        Assert.IsNotNull(result.Body, $"{procedure}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        Assert.AreEqual(string.Empty, string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail} {reason.Location?.Range.Start.Line}")),
            $"what of {procedure} the interpreter runs alone");
    }

    [TestMethod]
    [DataRow("Items(K).N = Items(K).N + K: Debug.Print Items(K).N;", " 1  2  3 ", DisplayName = "a Long")]
    [DataRow("Items(K).Small = K * 2: Debug.Print Items(K).Small;", " 2  4  6 ", DisplayName = "an Integer, let-coerced")]
    [DataRow("Items(K).Flag = K = 2: If Items(K).Flag Then Debug.Print K;", " 2 ", DisplayName = "a Boolean")]
    [DataRow("Items(K).Text = Items(K).Text & K: Debug.Print Items(K).Text;", "123", DisplayName = "a String")]
    [DataRow("Items(K).V = K + 0.5: Sum = Items(K).V: Debug.Print Sum;", " 1.5  2.5  3.5 ", DisplayName = "a Variant")]
    [DataRow("Items(K).At.Y = Items(K).At.Y + K / 2: Debug.Print Items(K).At.Y;", " 0.5  1  1.5 ", DisplayName = "a field of a record in the record")]
    [DataRow("Items(K).Cells(K - 1) = K: Debug.Print Items(K).Cells(K - 1);", " 1  2  3 ", DisplayName = "an element of an array in the record")]
    [DataRow("Items(K).Cells(0) = K: Items(1).Cells(1) = Items(1).Cells(1) + Items(K).Cells(0): Debug.Print Items(1).Cells(1);", " 1  3  6 ", DisplayName = "the arrays in two records")]
    [DataRow("If Items(K).N = 0 Then Debug.Print K;", " 1  2  3 ", DisplayName = "a condition")]
    public async Task AFieldOfEachType_IsReadAndWrittenInTheElement(string body, string expected)
        => await AssertCompiledAsync(expected, "Walk", [
            "Public Sub Main()",
            "    Walk",
            "End Sub",
            "Private Sub Walk()",
            "    Dim Items(1 To 3) As TItem, K As Long, Sum As Double",
            "    For K = 1 To 3",
            .. body.Split(": ").Select(line => "        " + line),
            "    Next",
            "End Sub"]);

    [TestMethod]
    [DataRow("Stock(K).N", "Stock(K).N", DisplayName = "an array of a module")]
    [DataRow("Given(K).N", "Given(K).N", DisplayName = "an array parameter")]
    [DataRow("Grid(K, 2).N", "Grid(K, 2).N", DisplayName = "an array of two dimensions")]
    [DataRow("Given(1).Rows(K).X", "Given(1).Rows(K).X", DisplayName = "an array field of an element")]
    public async Task AnElement_IsFoundWhereverItsArrayIsHeld(string written, string read)
        => await AssertCompiledAsync(" 1  3  6 ", "Walk",
            "Public Sub Main()",
            "    Dim Mine() As TItem",
            "    ReDim Mine(1 To 3)",
            "    ReDim Mine(1).Rows(0 To 3)",
            "    Walk Mine",
            "End Sub",
            "Private Sub Walk(Given() As TItem)",
            "    Dim Grid(1 To 3, 1 To 2) As TItem, K As Long, Sum As Long",
            "    For K = 1 To 3",
            $"        {written} = Sum + K",
            $"        Sum = {read}",
            "        Debug.Print Sum;",
            "    Next",
            "End Sub");

    [TestMethod]
    public async Task AnElementOfAnArrayAnObjectHolds_IsTheObjectsOwn()
        => await AssertCompiledAsync("6 7 i,18 19 ii", "Main",
            "Public Sub Main()",
            "    Dim S As New Shelf, First As String, Second As String",
            "    First = S.Fill(2)",
            "    Second = S.Fill(4)",
            "    Debug.Print First & \",\" & Second",
            "End Sub");

    // the value is evaluated before the element is found: what its call changes - the subscript, the array itself - the element is found with.
    [TestMethod]
    [DataRow("A(I).N = Moved()", "0 0 7 0 | 3", DisplayName = "the value a call")]
    [DataRow("A(I).N = 1 + Moved()", "0 0 8 0 | 3", DisplayName = "a call inside the value")]
    [DataRow("A(I).N = A(I).N + Moved()", "0 0 7 0 | 3", DisplayName = "the field read before a call")]
    [DataRow("A(I).Cells(I - 2) = Moved()", "0 0 0 7 | 3", DisplayName = "an element of an array in the record")]
    [DataRow("A(I).Cells(I - 2) = A(I).Cells(0) + Moved()", "0 0 0 7 | 3", DisplayName = "an element of an array in the record, after a call")]
    public async Task AValueThatMovesTheSubscriptAndTheArray_IsAssignedToTheElementFoundAfterIt(string let, string expected)
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    ReDim A(1 To 2)",
            "    I = 1",
            "    Assign",
            "    Debug.Print A(1).N & \" \" & A(2).N & \" \" & A(3).N & \" \" & A(3).Cells(1) & \" | \" & I",
            "End Sub",
            "Private Sub Assign()",
            $"    {let}",
            "End Sub",
            "Private Function Moved() As Long",
            "    I = 3",
            "    ReDim Preserve A(1 To 4)",
            "    Moved = 7",
            "End Function"), Classes, expected: expected);

    // what a call returns, assigned whole: the element is the one a local variable names, which no frame has been given while compiled code runs.
    [TestMethod]
    [DataRow("Items(K).N = Seven()", "Items(K).N", DisplayName = "a Long")]
    [DataRow("Items(K).Small = Seven()", "Items(K).Small", DisplayName = "an Integer")]
    [DataRow("Items(K).Text = Seven()", "Items(K).Text", DisplayName = "a String")]
    [DataRow("Items(K).V = Seven()", "Items(K).V", DisplayName = "a Variant")]
    [DataRow("Items(K).At.X = Seven()", "Items(K).At.X", DisplayName = "a field of a record in the record")]
    [DataRow("Items(K).N = Twice(Twice(Seven())) \\ 4", "Items(K).N", DisplayName = "calls inside the value")]
    [DataRow("Items(K).N = Twice(Seven()) - Seven()", "Items(K).N", DisplayName = "a call given what a call returns")]
    [DataRow("Items(K).Held.Size = Seven()", "Items(K).Held.Size", DisplayName = "a member of an object the record holds")]
    public async Task WhatACallReturns_IsAssignedInTheElementALocalVariableNames(string let, string read)
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    Dim Items(0 To 2) As TItem, K As Long",
            "    Set Items(0).Held = New Thing",
            "    Set Items(2).Held = New Thing",
            "    K = 2",
            $"    {let}",
            $"    Debug.Print \"[\" & {read} & \"]\";",
            "    K = 0",
            $"    Debug.Print \"[\" & {read} & \"]\";",
            "End Sub",
            "Private Function Seven() As Long",
            "    Seven = 7",
            "End Function",
            "Private Function Twice(ByVal Value As Long) As Long",
            "    Twice = Value * 2",
            "End Function"), Classes, expected: read.EndsWith(".Text") || read.EndsWith(".V") ? "[7][]--" : "[7][0]--");

    // the object an element's field holds, read before a call that gives the subscript another value, is that of the element the statement named.
    [TestMethod]
    public async Task AnObjectFieldReadBeforeACall_IsTheOneOfTheElementNamed()
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    ReDim A(1 To 2)",
            "    I = 1",
            "    Set A(1).Held = New Thing",
            "    Set A(2).Held = New Thing",
            "    A(1).Held.Size = 40",
            "    Debug.Print Added()",
            "End Sub",
            "Private Function Added() As Long",
            "    Added = A(I).Held.Size + Moved()",
            "End Function",
            "Private Function Moved() As Long",
            "    I = 2",
            "    Moved = 7",
            "End Function"), Classes, expected: "47");

    // each subscript is evaluated once, after the value: the numbers are drawn in that order.
    [TestMethod]
    [DataRow("A(Drawn()).N = Drawn()", "2:1", DisplayName = "a subscript and the value")]
    [DataRow("A(2).N = A(Drawn()).N + A(Drawn()).N + 5", "2:5", DisplayName = "two subscripts read")]
    public async Task ASubscriptThatCalls_IsEvaluatedOnce(string let, string expected)
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    ReDim A(1 To 4)",
            "    Assign",
            "    Debug.Print I & \":\" & A(2).N",
            "End Sub",
            "Private Sub Assign()",
            $"    {let}",
            "End Sub",
            "Private Function Drawn() As Long",
            "    I = I + 1",
            "    Drawn = I",
            "End Function"), Classes, expected: expected);

    // a subscript that redimensions the array, in a call or in a default member a function runs: the element is that of the array there was before it.
    [TestMethod]
    [DataRow("A(Renewed()).N = 1 + Two()", " 5  40 ", DisplayName = "written, a call")]
    [DataRow("A(Len(CStr(V))).N = 5", " 5  40 ", DisplayName = "written, a default member")]
    [DataRow("A(2).N = A(Renewed()).N + Two()", " 5  9 ", DisplayName = "read, a call")]
    [DataRow("A(2).N = A(Len(CStr(V))).N", " 5  7 ", DisplayName = "read, a default member")]
    public async Task ASubscriptThatRedimensionsTheArray_IsOfTheArrayThereWas(string let, string expected)
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    Dim V As Variant",
            "    Set V = New Renewer",
            "    ReDim A(1 To 3)",
            "    A(2).N = 7",
            $"    {let}",
            "    Debug.Print UBound(A); A(2).N",
            "End Sub",
            "Public Function Renewed() As Long",
            "    ReDim A(1 To 5)",
            "    A(2).N = 40",
            "    Renewed = 2",
            "End Function",
            "Private Function Two() As Long",
            "    Two = 2",
            "End Function"),
            [
                .. Classes,
                ("Renewer", ClassModule("Renewer",
                    "Option Explicit",
                    "Public Property Get Value() As String",
                    "Attribute Value.VB_UserMemId = 0",
                    "    Value = Space$(Renewed())",
                    "End Property")),
            ], expected: expected);

    // a subscript an object's default member gives is read once the value's call was made, which is not made again for it.
    [TestMethod]
    public async Task ASubscriptADefaultMemberGives_MakesTheCallOfTheValueOnce()
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    Dim Items(1 To 2) As TItem, V As Variant, K As Long",
            "    Set V = New Two",
            "    K = 2",
            "    On Error Resume Next",
            "    Items(V).Cells(K) = 1 + Lowered(K)",
            "    Debug.Print Err.Number; K; Items(2).Cells(1)",
            "End Sub",
            "Private Function Lowered(N As Long) As Long",
            "    N = N - 1",
            "    Lowered = 100",
            "End Function"), Classes, expected: " 0  1  101 ");

    // error 9, at the statement, which the trace compared names; of a Let whose value fails, the value's own error, which is raised first.
    [TestMethod]
    [DataRow("N = Items(K).N", "| 9 ", DisplayName = "read")]
    [DataRow("Items(K).N = 1", "| 9 ", DisplayName = "written")]
    [DataRow("Items(K).Text = \"a\"", "| 9 ", DisplayName = "a String written")]
    [DataRow("Items(K).V = 1", "| 9 ", DisplayName = "a Variant written")]
    [DataRow("Set Items(K).Held = Nothing", "| 9 ", DisplayName = "an object field Set")]
    [DataRow("Items(K).Cells(0) = 1", "| 9 ", DisplayName = "through an array in the record")]
    [DataRow("Items(1).Cells(K) = 1", "| 9 ", DisplayName = "an element of the array in the record")]
    [DataRow("Items(1).Rows(0).X = 1", "| 9 ", DisplayName = "an array in the record with no elements")]
    [DataRow("Items(K).N = 1 \\ N", "| 11 ", DisplayName = "a value that fails")]
    public async Task AnElementOutsideItsArray_RaisesError9_AfterTheValue(string statement, string expected)
        => await AssertCompiledAsync(expected, "Main",
            "Public Sub Main()",
            "    Dim Items(1 To 3) As TItem, K As Long, N As Long",
            "    K = 4",
            $"    {statement}",
            "End Sub");

    // an object a field of an element holds: counted as held by the element, and let go of, its Terminate run, at the Set that lets go of it last.
    [TestMethod]
    public async Task AnObjectFieldOfAnElement_HoldsItsObject_UntilASetLetsGoOfIt()
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    Dim Items(1 To 2) As TItem, T As Thing, K As Long",
            "    For K = 1 To 2",
            "        Set T = New Thing",
            "        T.Name = \"t\" & K",
            "        Set Items(K).Held = T",
            "        Items(K).Held.Grow K",
            "        Items(K).Held.Size = Items(K).Held.Size * 10",
            "    Next",
            "    Set T = Items(1).Held",
            "    Debug.Print T Is Items(1).Held; Items(2).Held Is Nothing; TypeName(Items(2).Held); Items(2).Held.Size;",
            "    Set Items(1).Held = Nothing",
            "    Debug.Print \"kept\";",
            "    Set T = Nothing",
            "    Debug.Print \"gone\";",
            "    Set Items(2).Held = Items(1).Held",
            "    Debug.Print \"end\"",
            "End Sub"), Classes, expected: "TrueFalseThing 20 kept-t1gone-t2end");

    // the element is the caller's variable: a record parameter given it by reference writes it, and so do a Let of the whole record and a ReDim Preserve
    // that keeps it, wherever compiled code read it before.
    [TestMethod]
    public async Task AnElementWrittenWhole_OrThroughAParameter_IsTheOneItsFieldsAreReadIn()
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    Dim Items() As TItem, Other As TItem, K As Long",
            "    ReDim Items(1 To 2)",
            "    For K = 1 To 3",
            "        Items(1).N = Items(1).N + 1",
            "        Touch Items(1), Items(1).Small",
            "        Other = Items(1)",
            "        Other.N = Other.N + 100",
            "        Items(2) = Other",
            "        ReDim Preserve Items(1 To 2 + K)",
            "        Debug.Print Items(1).N; Items(1).Small; Items(2).N;",
            "        Items(1) = Items(2)",
            "    Next",
            "End Sub",
            "Private Sub Touch(ByRef Item As TItem, ByRef Small As Integer)",
            "    Item.N = Item.N * 2",
            "    Small = Small + 5",
            "End Sub"), Classes, expected: " 2  5  102  206  10  306  614  15  714 ");

    // a With of the object an element's field holds is a block of that object, not of the element: the array is free to be redimensioned in it.
    [TestMethod]
    public async Task AWithOfTheObjectAnElementsFieldHolds_LeavesTheArrayFree()
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    Dim Items() As TItem",
            "    ReDim Items(1 To 2)",
            "    Set Items(1).Held = New Thing",
            "    On Error Resume Next",
            "    With Items(1).Held",
            "        .Grow 3",
            "        ReDim Preserve Items(1 To 5)",
            "        Debug.Print Err.Number; .Size; UBound(Items)",
            "    End With",
            "End Sub"), Classes, expected: " 0  3  5 ");

    // a With of a record an element holds is the interpreter's to open, which locks the array (MS-VBAL §5.4.2.21); what the block reads and writes is
    // compiled, wherever the subscript goes.
    [TestMethod]
    public async Task AWithOfARecordAnElementHolds_IsOfTheElementItWasOpenedWith()
        => await AssertCompiledAsync(" 10  5  0 ", "Main",
            "Public Sub Main()",
            "    Dim Items(1 To 2) As TItem, K As Long",
            "    K = 1",
            "    With Items(K).At",
            "        K = 2",
            "        .X = 5",
            "        Items(1).N = .X * 2",
            "    End With",
            "    Debug.Print Items(1).N; Items(1).At.X; Items(2).At.X",
            "End Sub");

    // a default member a function of the library reads (MS-VBAL §5.5.1.2.13), in a statement that names a field of an element: called once, whatever fails
    // after it, and the element is the one the interpreter finds, whether the member moves the subscript (mode 1) or redimensions the array (mode 2).
    [TestMethod]
    [DataRow(0, "A(1).V = \"5\"", "R = Len(CStr(X)) + A(1).V", "R", " 0  1 |7", DisplayName = "read after it")]
    [DataRow(0, "A(1).V = \"5\"", "A(2).N = Len(CStr(X)) + A(1).V", "A(2).N", " 0  1 |7", DisplayName = "written, read after it")]
    [DataRow(0, "Set A(1).V = New Thing", "A(1).V = Len(CStr(X))", "A(1).V", " 0  1 |2", DisplayName = "a Variant field holding an object written")]
    [DataRow(1, "", "A(I).At.Y = Len(CStr(X)) / 3", "A(1).At.Y & \",\" & A(2).At.Y", " 0  1 |0,0.666666666666667", DisplayName = "a Double, the subscript moved")]
    [DataRow(2, "Set A(1).Held = Nothing", "A(1).Held.Grow Len(CStr(X))", "UBound(A)", " 91  1 |", DisplayName = "an object field holding Nothing, the array redimensioned")]
    [DataRow(0, "", "R = Len(CStr(X)) + A(9).N", "R", " 9  1 |", DisplayName = "an element outside its array")]
    [DataRow(1, "", "R = A(I).Cells(Len(CStr(X)))", "R", " 0  1 |102", DisplayName = "the subscript of an array in the element")]
    [DataRow(1, "", "A(I).N = IIf(Len(CStr(X)) = 2, A(I).N, 3)", "A(1).N & \",\" & A(2).N", " 0  1 |10,10", DisplayName = "the field read in the value")]
    [DataRow(1, "", "A(I).Held.Grow Len(CStr(X))", "A(1).Held.Size & \",\" & A(2).Held.Size", " 0  1 |2,0", DisplayName = "a member of the object of the element")]
    [DataRow(1, "", "R = A(I).N + Seven() + Len(CStr(X))", "R", " 0  1 |19", DisplayName = "after a call")]
    public async Task ADefaultMemberAFunctionReads_IsCalledOnce_InTheElementTheInterpreterFinds(int mode, string setup, string statement, string read,
        string expected)
        => await AssertAlikeAsync(Module(
            "Private Mode As Long",
            "Public Sub Main()",
            "    Dim X As Variant, R As Variant",
            "    ReDim A(1 To 2)",
            "    I = 1",
            "    A(1).N = 10: A(2).N = 20",
            "    A(1).Cells(2) = 102: A(2).Cells(2) = 202",
            "    Set A(1).Held = New Thing: A(1).Held.Name = \"a\"",
            "    Set A(2).Held = New Thing: A(2).Held.Name = \"b\"",
            "    Set X = New Counter",
            $"    Mode = {mode}",
            "    On Error Resume Next",
            $"    {setup}",
            $"    {statement}",
            $"    Debug.Print Err.Number; X.N; \"|\" & {read}",
            "End Sub",
            "Public Sub Moved()",
            "    If Mode = 1 Then I = 2",
            "    If Mode = 2 Then ReDim A(1 To 3): Set A(1).Held = New Thing",
            "End Sub",
            "Private Function Seven() As Long",
            "    Seven = 7",
            "End Function"),
            [
                .. Classes,
                ("Counter", ClassModule("Counter",
                    "Option Explicit",
                    "Public N As Long",
                    "Public Property Get Value() As String",
                    "Attribute Value.VB_UserMemId = 0",
                    "    N = N + 1",
                    "    Value = String$(N + 1, \"x\")",
                    "    Moved",
                    "End Property")),
            ], expected: expected);

    // a For or a Select Case whose opener reads a field of an element and calls: the interpreter opens it, and the loop runs to the end it set, the Case it
    // chose is taken.
    [TestMethod]
    [DataRow("For J = CLng(F() * 0.5) To A(1).N + 3: Debug.Print J;: Next", " 1  2  3  4 ", DisplayName = "a Long field in the end")]
    [DataRow("For J = Int(Rnd() * 1) + 1 To A(1).N + 3: Debug.Print J;: Next", " 1  2  3  4 ", DisplayName = "Rnd in the start")]
    [DataRow("For J = A(1).N To F() + 2: Debug.Print J;: Next", " 1  2  3  4 ", DisplayName = "the field as the start")]
    [DataRow("For J = CLng(F() * 0.5) To A(1).At.Y + 3: Debug.Print J;: Next", " 1  2  3  4 ", DisplayName = "a Double field in the end")]
    [DataRow("Select Case F() + A(1).N: Case 3: Debug.Print \"three\": Case Else: Debug.Print \"else\": End Select", "three", DisplayName = "a Select Case")]
    public async Task AnOpenerThatCallsAndReadsAField_RunsAsTheInterpreterOpensIt(string block, string expected)
        => await AssertAlikeAsync(Module([
            "Public Sub Main()",
            "    ReDim A(1 To 2)",
            "    A(1).N = 1",
            "    A(1).At.Y = 1",
            "    Walk",
            "End Sub",
            "Private Sub Walk()",
            "    Dim J As Long",
            .. block.Split(": ").Select(line => "    " + line),
            "End Sub",
            "Private Function F() As Long",
            "    F = 2",
            "End Function"]), Classes, expected: expected);

    // an element's field read, then a field of it written with a value that calls what redimensions the array: the write reaches the new array, not the one
    // found for the read.
    [TestMethod]
    [DataRow("N", "1 + Renewed()", "[3]3", DisplayName = "a Long")]
    [DataRow("Text", "\"x\" & RenewedText()", "[x2]3", DisplayName = "a String")]
    [DataRow("V", "1 + Renewed()", "[3]3", DisplayName = "a Variant")]
    public async Task AFieldWrittenWithACallThatRedimensionsTheArray_IsWrittenInTheNewArray(string field, string value, string expected)
        => await AssertCompiledAsync(expected, "Assign",
            "Public Sub Main()",
            "    ReDim A(1 To 2)",
            $"    A(1).{field} = 60",
            "    Assign",
            $"    Debug.Print \"[\" & A(1).{field} & \"]\" & UBound(A)",
            "End Sub",
            "Private Sub Assign()",
            "    Dim R As Variant",
            $"    R = A(1).{field}",
            $"    A(1).{field} = {value}",
            "End Sub",
            "Private Function Renewed() As Long",
            "    ReDim A(1 To 3)",
            "    Renewed = 2",
            "End Function",
            "Private Function RenewedText() As String",
            "    RenewedText = CStr(Renewed())",
            "End Function");
}
