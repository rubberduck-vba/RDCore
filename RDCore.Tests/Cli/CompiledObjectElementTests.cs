using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An element of an array of objects (<c>A(I)</c>), compiled: Set, read, called on, and given to a procedure, in the cell the array holds its object in, as an
/// object variable is. The value a Set is given is evaluated before the element is found (MS-VBAL §5.4.3.9), the object the element held is let go of
/// at the Set, and an element outside its array raises error 9. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledObjectElementTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Part", ClassModule("Part",
            "Option Explicit",
            "Public Size As Long",
            "Public Name As String",
            "Private mCost As Long",
            "Public Property Get Cost() As Long",
            "    Cost = mCost",
            "End Property",
            "Public Property Let Cost(ByVal Given As Long)",
            "    mCost = Given",
            "End Property",
            "Public Property Get Itself() As Part",
            "    Set Itself = Me",
            "End Property",
            "Public Sub Grow(ByVal By As Long)",
            "    Size = Size + By",
            "End Sub",
            "Public Function Times(ByVal By As Long) As Long",
            "    Times = Size * By",
            "End Function")),
        ("Noisy", ClassModule("Noisy",
            "Option Explicit",
            "Public Name As String",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"-\"; Name;",
            "End Sub")),
        ("Two", ClassModule("Two",
            "Option Explicit",
            "Public N As Long",
            "Public Property Get Value() As Long",
            "Attribute Value.VB_UserMemId = 0",
            "    N = N + 1",
            "    Value = 2",
            "End Property")),
        ("Row", ClassModule("Row",
            "Option Explicit",
            "Public Property Get Item(ByVal Index As Long) As Long",
            "Attribute Item.VB_UserMemId = 0",
            "    Item = Index * 10",
            "End Property")),
        ("Shelf", ClassModule("Shelf",
            "Option Explicit",
            "Private Type TShelf",
            "    Items(1 To 3) As Part",
            "End Type",
            "Private this As TShelf",
            "Public Function Fill(ByVal By As Long) As Long",
            "    Dim I As Long",
            "    For I = 1 To 3",
            "        Set this.Items(I) = New Part",
            "        this.Items(I).Grow I * By",
            "        Fill = Fill + this.Items(I).Size",
            "    Next",
            "End Function")),
    ];

    // a class whose member lets go of the element it is called through (LetGo and Dropped, which each program using it declares).
    private static readonly (string Name, string Source)[] WithDropping =
    [
        .. Classes,
        ("Dropping", ClassModule("Dropping",
            "Option Explicit",
            "Public Name As String",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"-\"; Name;",
            "End Sub",
            "Private Sub Class_Initialize()",
            "    Dropped = Dropped + 1",
            "    Name = Chr$(96 + Dropped)",
            "End Sub",
            "Public Sub Drop()",
            "    Debug.Print \"in\";",
            "    LetGo",
            "    Debug.Print \"out\"; Name;",
            "End Sub")),
    ];

    // a class whose default member a library function runs, which counts its calls and runs Moved (which each program using it declares).
    private static readonly (string Name, string Source)[] WithCounter =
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
    ];

    private static string Module(params string[] lines) => Program([
        "Option Explicit",
        "Private Type TBox", "    Parts(1 To 3) As Part", "End Type",
        "Private Stock(1 To 3) As Part",
        "Private I As Long",
        "Private A() As Part",
        .. lines,
        "Private Function Made(ByVal Size As Long) As Part",
        "    Set Made = New Part",
        "    Made.Size = Size",
        "End Function",
        "Private Function SizeOf(ByVal P As Part) As Long",
        "    If P Is Nothing Then SizeOf = -1 Else SizeOf = P.Size",
        "End Function"]);

    // the program run both ways, printing expected; and procedure compiled, the interpreter running none of its statements.
    private static async Task AssertCompiledAsync(string expected, string procedure, params string[] lines)
        => await AssertCompiledAsync(expected, procedure, Classes, lines);

    private static async Task AssertCompiledAsync(string expected, string procedure, (string Name, string Source)[] classes, string[] lines)
    {
        var compiled = await AssertAlikeAsync(Module(lines), classes, expected: expected);
        Assert.IsTrue(compiled.TryGetValue(procedure, out var result), $"{procedure} was not called");
        Assert.IsNotNull(result.Body, $"{procedure}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        Assert.AreEqual(string.Empty,
            string.Join("; ", result.Stepped.Concat(result.SupportCalls).Select(reason => $"{reason.Kind} {reason.Detail} {reason.Location?.Range.Start.Line}")),
            $"what of {procedure} the interpreter runs");
    }

    [TestMethod]
    [DataRow("Set Items(K) = P", " 5  5  5 ", DisplayName = "to a variable's object")]
    [DataRow("Set Items(K) = New Part: Items(K).Size = K", " 1  2  3 ", DisplayName = "to a New object")]
    [DataRow("Set Items(K) = Made(K)", " 1  2  3 ", DisplayName = "to what a function returns")]
    [DataRow("Set Items(K) = Made(K).Itself", " 1  2  3 ", DisplayName = "to what a member of what a function returns returns")]
    [DataRow("Set Items(1) = P: Set Items(K) = Items(1)", " 5  5  5 ", DisplayName = "to another element's")]
    [DataRow("Set Items(K) = P: Set Items(1) = Nothing", "-1  5  5 ", DisplayName = "to Nothing")]
    [DataRow("Set Items(K) = P: Set P = Items(K): Set Items(K) = P", " 5  5  5 ", DisplayName = "a variable to an element's")]
    public async Task AnElement_IsSet(string body, string expected)
        => await AssertCompiledAsync(expected, "Walk", [
            "Public Sub Main()",
            "    Walk",
            "End Sub",
            "Private Sub Walk()",
            "    Dim Items(1 To 3) As Part, K As Long, P As Part",
            "    Set P = Made(5)",
            "    For K = 1 To 3",
            .. body.Split(": ").Select(line => "        " + line),
            "    Next",
            "    For K = 1 To 3",
            "        Debug.Print SizeOf(Items(K));",
            "    Next",
            "End Sub"]);

    [TestMethod]
    [DataRow("Items(K).Grow K * 10", " 11  22  33 ", DisplayName = "a Sub called")]
    [DataRow("Items(K).Size = Items(K).Times(K) + Items(K).Times(1)", " 2  6  12 ", DisplayName = "a Function called")]
    [DataRow("Items(K).Cost = K + 1: Items(K).Size = Items(K).Cost", " 2  3  4 ", DisplayName = "a Property Let and Get")]
    [DataRow("If Items(K).Name & K = \"2\" Then Items(K).Size = 9", " 1  9  3 ", DisplayName = "a String")]
    [DataRow("Items(K).Itself.Grow 1", " 2  3  4 ", DisplayName = "a member of what a member returns")]
    [DataRow("With Items(K): .Grow 5: .Size = .Size + 1: End With", " 7  8  9 ", DisplayName = "a With block")]
    [DataRow("If Not Items(K) Is Nothing Then If TypeOf Items(K) Is Part Then Items(K).Size = 0", " 0  0  0 ", DisplayName = "Is and TypeOf")]
    [DataRow("Items(K).Size = SizeOf(Items(K)) + SizeOf(Items(1))", " 2  4  5 ", DisplayName = "an argument")]
    [DataRow("Items(K).Size = Rows(K)(K)", " 10  20  30 ", DisplayName = "the default member")]
    public async Task AnElement_IsCalledOn(string body, string expected)
        => await AssertCompiledAsync(expected, "Walk", [
            "Public Sub Main()",
            "    Walk",
            "End Sub",
            "Private Sub Walk()",
            "    Dim Items(1 To 3) As Part, Rows(1 To 3) As Row, K As Long",
            "    For K = 1 To 3",
            "        Set Items(K) = Made(K)",
            "        Set Rows(K) = New Row",
            .. body.Split(": ").Select(line => "        " + line),
            "    Next",
            "    For K = 1 To 3",
            "        Debug.Print SizeOf(Items(K));",
            "    Next",
            "End Sub"]);

    [TestMethod]
    [DataRow("Stock(K)", DisplayName = "an array of a module")]
    [DataRow("Given(K)", DisplayName = "an array parameter")]
    [DataRow("Grid(K, 2)", DisplayName = "an array of two dimensions")]
    [DataRow("Box.Parts(K)", DisplayName = "an array of a record")]
    [DataRow("Boxes(2).Parts(K)", DisplayName = "an array of a record in an array")]
    public async Task AnElement_IsFoundWhereverItsArrayIsHeld(string element)
        => await AssertCompiledAsync(" 1  3  6 ", "Walk",
            "Public Sub Main()",
            "    Dim Mine() As Part",
            "    ReDim Mine(1 To 3)",
            "    Walk Mine",
            "End Sub",
            "Private Sub Walk(Given() As Part)",
            "    Dim Grid(1 To 3, 1 To 2) As Part, Box As TBox, Boxes(1 To 2) As TBox, K As Long, Sum As Long",
            "    For K = 1 To 3",
            $"        Set {element} = New Part",
            $"        {element}.Grow Sum + K",
            $"        Sum = {element}.Size",
            "        Debug.Print Sum;",
            "    Next",
            "End Sub");

    [TestMethod]
    public async Task AnElementOfAnArrayAnObjectHolds_IsTheObjectsOwn()
        => await AssertCompiledAsync(" 12  24 ", "Fill",
            "Public Sub Main()",
            "    Dim S As New Shelf, T As New Shelf",
            "    Debug.Print S.Fill(2); T.Fill(4)",
            "End Sub");

    // the object an element holds is let go of at the Set that lets go of it last, once the element holds the next, and those left when the array goes.
    [TestMethod]
    public async Task AnObject_IsLetGoOfAtTheSetOfTheLastElementThatHoldsIt()
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    Walk",
            "    Debug.Print \".\"",
            "End Sub",
            "Private Sub Walk()",
            "    Dim Items(1 To 3) As Noisy, N As Noisy, K As Long",
            "    For K = 1 To 3",
            "        Set Items(K) = New Noisy",
            "        Items(K).Name = \"n\" & K",
            "    Next",
            "    Set Items(2) = Items(1)",
            "    Debug.Print \"a\";",
            "    Set Items(1) = Nothing",
            "    Debug.Print \"b\";",
            "    Set N = Items(2)",
            "    Set Items(2) = New Noisy",
            "    Debug.Print \"c\";",
            "    Set N = Nothing",
            "    Debug.Print \"d\";",
            "End Sub"), Classes, expected: "-n2abc-n1d--n3.");

    // what a Set is given is evaluated before the element is found: what its call changes - the subscript, the array itself - the element is found with.
    [TestMethod]
    [DataRow("Set A(I) = Moved()", DisplayName = "what a function returns")]
    [DataRow("Set A(I) = Moved().Itself", DisplayName = "what a member of it returns")]
    public async Task AValueThatMovesTheSubscriptAndTheArray_IsSetInTheElementFoundAfterIt(string set)
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    ReDim A(1 To 2)",
            "    I = 1",
            "    Assign",
            "    Debug.Print SizeOf(A(1)); SizeOf(A(3)); I",
            "End Sub",
            "Private Sub Assign()",
            $"    {set}",
            "End Sub",
            "Private Function Moved() As Part",
            "    ReDim A(1 To 3)",
            "    I = 3",
            "    Set Moved = Made(7)",
            "End Function"), Classes, expected: "-1  7  3 ");

    // the arguments of a call are evaluated before the object it is made on is found (MS-VBA, observed in Excel).
    [TestMethod]
    public async Task AnArgumentThatMovesTheSubscript_IsGivenToTheElementFoundAfterIt()
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    Dim K As Long",
            "    K = 1",
            "    ReDim A(1 To 2)",
            "    Set A(1) = Made(1)",
            "    Set A(2) = Made(2)",
            "    A(K).Grow Moved(K)",
            "    Debug.Print A(1).Size; A(2).Size",
            "End Sub",
            "Private Function Moved(K As Long) As Long",
            "    K = 2",
            "    Moved = 10",
            "End Function"), Classes, expected: " 1  12 ");

    [TestMethod]
    [DataRow("Set Items(K) = P", "| 9 ", DisplayName = "set")]
    [DataRow("Set Items(K) = New Part", "| 9 ", DisplayName = "set to a New object")]
    [DataRow("Set P = Items(K)", "| 9 ", DisplayName = "read")]
    [DataRow("Items(K).Grow 1", "| 9 ", DisplayName = "called on")]
    [DataRow("N = SizeOf(Items(K))", "| 9 ", DisplayName = "given")]
    [DataRow("Items(1).Grow 1", "| 91 ", DisplayName = "a Sub of an element that holds Nothing")]
    [DataRow("N = Items(1).Size", "| 91 ", DisplayName = "a variable of an element that holds Nothing")]
    [DataRow("Set Items(1) = O", "| 13 ", DisplayName = "set to an object of another class")]
    public async Task WhatAnElementCannotDo_RaisesItsError(string statement, string expected)
        => await AssertCompiledAsync(expected, "Main",
            "Public Sub Main()",
            "    Dim Items(1 To 3) As Part, P As Part, O As Object, K As Long, N As Long",
            "    Set O = New Row",
            "    K = 4",
            $"    {statement}",
            "End Sub");

    // an element of an array declared As New is made when it is read (MS-VBAL §2.5.1), never Nothing.
    [TestMethod]
    public async Task AnElementOfAnArrayDeclaredAsNew_IsMadeWhenItIsRead()
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    Dim Items(1 To 4) As New Part, P As Part",
            "    Items(1).Grow 3",
            "    Set P = Items(2)",
            "    Debug.Print Items(1).Size; P Is Nothing; Items(3) Is Nothing; SizeOf(Items(4))",
            "End Sub"), Classes, expected: " 3 FalseFalse 0 ");

    // a subscript that calls: the statement is the interpreter's, which makes the call once, before it reads the array, and finds the element in the array
    // after the call: one the call redimensions is a new one (observed in Excel, oracle with-subscript-resizes).
    [TestMethod]
    [DataRow("A(Drawn()).Size = Drawn()", " 2  4  1  1 ", DisplayName = "a variable written")]
    [DataRow("A(2).Size = A(Drawn()).Size + A(Drawn()).Size + 5", " 2  4  1  8 ", DisplayName = "a variable read twice")]
    [DataRow("A(Drawn()).Grow Drawn()", " 2  4  1  3 ", DisplayName = "a Sub called")]
    [DataRow("Set A(Drawn()) = Made(Drawn())", " 2  4  1  1 ", DisplayName = "set")]
    [DataRow("Set A(Renewed()) = Made(3)", " 0  5 -1  3 ", DisplayName = "set, the array redimensioned")]
    public async Task ASubscriptThatCalls_IsEvaluatedOnce_InTheArrayAfterTheCall(string statement, string expected)
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    ReDim A(1 To 4)",
            "    Set A(1) = Made(1)",
            "    Set A(2) = Made(2)",
            "    Assign",
            "    Debug.Print I; UBound(A); SizeOf(A(1)); SizeOf(A(2))",
            "End Sub",
            "Private Sub Assign()",
            $"    {statement}",
            "End Sub",
            "Private Function Drawn() As Long",
            "    I = I + 1",
            "    Drawn = I",
            "End Function",
            "Private Function Renewed() As Long",
            "    ReDim A(1 To 5)",
            "    Set A(2) = Made(40)",
            "    Renewed = 2",
            "End Function"), Classes, expected: expected);

    // a function given the default member of an object (MS-VBAL §5.6.2.2), in a statement that names an element: the member is called once, and what the
    // statement reads and writes is the element the interpreter finds, after the member moved the subscript or redimensioned the array.
    [TestMethod]
    [DataRow(0, "R = Len(CStr(X)) + A(1).Size", "R", " 0  1 |12", DisplayName = "read after it")]
    [DataRow(0, "A(2).Size = Len(CStr(X)) + A(1).Size", "A(2).Size", " 0  1 |12", DisplayName = "written, read after it")]
    [DataRow(2, "Set A(1) = Nothing: A(1).Grow Len(CStr(X))", "UBound(A)", " 91  1 |3", DisplayName = "an element holding Nothing, the array redimensioned")]
    [DataRow(0, "R = Len(CStr(X)) + A(9).Size", "R", " 9  1 |", DisplayName = "an element outside its array")]
    [DataRow(1, "R = A(I).Times(Len(CStr(X)))", "R", " 0  1 |20", DisplayName = "a Function of the element, the subscript moved")]
    [DataRow(1, "A(I).Size = IIf(Len(CStr(X)) = 2, A(I).Size, 3)", "A(1).Size & \",\" & A(2).Size", " 0  1 |10,10", DisplayName = "a variable read in the value, the subscript moved")]
    [DataRow(1, "A(I).Grow Len(CStr(X))", "A(1).Size & \",\" & A(2).Size", " 0  1 |12,20", DisplayName = "a Sub of the element, the subscript moved")]
    [DataRow(1, "Set A(I) = Made(Len(CStr(X)))", "A(1).Size & \",\" & A(2).Size", " 0  1 |10,2", DisplayName = "set, the subscript moved")]
    public async Task ADefaultMemberAFunctionReads_IsCalledOnce_InTheElementTheInterpreterFinds(int mode, string statement, string read, string expected)
        => await AssertAlikeAsync(Module(
            "Private Mode As Long",
            "Public Sub Main()",
            "    Dim X As Variant, R As Variant",
            "    ReDim A(1 To 2)",
            "    I = 1",
            "    Set A(1) = Made(10)",
            "    Set A(2) = Made(20)",
            "    Set X = New Counter",
            $"    Mode = {mode}",
            "    On Error Resume Next",
            $"    {statement}",
            $"    Debug.Print Err.Number; X.N; \"|\" & {read}",
            "End Sub",
            "Public Sub Moved()",
            "    If Mode = 1 Then I = 2",
            "    If Mode = 2 Then ReDim A(1 To 3): Set A(1) = Made(5)",
            "End Sub"), WithCounter, expected: expected);

    // what a member called through an element does to the element and its array: the object it runs on lives until it returns, as in the interpreter.
    [TestMethod]
    [DataRow("Set Ns(1) = Nothing", "in 0 outa-a.", DisplayName = "the element let go of")]
    [DataRow("Set Ns(1) = New Dropping", "in 0 outa-a.", DisplayName = "the element set to another object")]
    [DataRow("ReDim Ns(1 To 2)", "in 0 outa-a.", DisplayName = "the array redimensioned")]
    [DataRow("Erase Ns", "in 0 outa-a.", DisplayName = "the array erased")]
    public async Task AnElementLetGoOfWhileItsMemberRuns_TerminatesAsTheInterpreterDoes(string letGo, string expected)
        => await AssertCompiledAsync(expected, "Walk", WithDropping, [
            "Private Ns() As Dropping",
            "Public Dropped As Long",
            "Public Sub Main()",
            "    ReDim Ns(1 To 2)",
            "    Walk",
            "    Debug.Print \".\"",
            "End Sub",
            "Private Sub Walk()",
            "    Set Ns(1) = New Dropping",
            "    Ns(1).Drop",
            "End Sub",
            "Public Sub LetGo()",
            "    On Error Resume Next",
            $"    {letGo}",
            "    Debug.Print Err.Number;",
            "End Sub"]);

    // a member of an element that holds Nothing: error 91, raised at the statement's line, after what the statements before it printed.
    [TestMethod]
    [DataRow("N = Items(2).Size", DisplayName = "a variable read")]
    [DataRow("Items(2).Size = 1", DisplayName = "a variable written")]
    [DataRow("Items(2).Grow 1", DisplayName = "a Sub called")]
    [DataRow("N = Items(2).Times(1)", DisplayName = "a Function called")]
    public async Task AMemberOfAnElementHoldingNothing_RaisesError91_AtItsLine(string statement)
        => await AssertCompiledAsync("1 | 91 VBR00091", "Walk",
            "Public Sub Main()",
            "    Walk",
            "End Sub",
            "Private Sub Walk()",
            "    Dim Items(1 To 3) As Part, N As Long",
            "    Set Items(1) = New Part",
            "    Items(1).Grow 1",
            "    Debug.Print Items(1).Size;",
            $"    {statement}",
            "    Debug.Print \"past\"",
            "End Sub");

    // a subscript an object's default member gives, in a statement that calls inside an expression: the member is called once, and the call that changes
    // the subscript's variable is not made again.
    [TestMethod]
    [DataRow("Items(V).Size = 1 + Lowered(K)", " 0  1  101  0  1 ", DisplayName = "a variable written")]
    [DataRow("N = Items(V).Size + Lowered(K)", " 0  1  2  102  1 ", DisplayName = "a variable read")]
    [DataRow("Items(V).Grow Lowered(K)", " 0  1  102  0  1 ", DisplayName = "a Sub called")]
    [DataRow("Set Items(V) = Made(Lowered(K))", " 0  1  100  0  1 ", DisplayName = "set")]
    public async Task ASubscriptADefaultMemberGives_MakesEachCallOnce(string statement, string expected)
        => await AssertAlikeAsync(Module(
            "Public Sub Main()",
            "    Dim Items(1 To 2) As Part, V As Variant, K As Long, N As Long",
            "    Set Items(1) = Made(1)",
            "    Set Items(2) = Made(2)",
            "    Set V = New Two",
            "    K = 2",
            "    On Error Resume Next",
            $"    {statement}",
            "    Debug.Print Err.Number; K; SizeOf(Items(2)); N; V.N",
            "End Sub",
            "Private Function Lowered(N As Long) As Long",
            "    N = N - 1",
            "    Lowered = 100",
            "End Function"), Classes, expected: expected);
}
