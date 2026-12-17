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
    {
        var compiled = await AssertAlikeAsync(Module(lines), Classes, expected: expected);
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
    [DataRow("Items(K).Name = Items(K).Name & K: If Items(K).Name = \"2\" Then Items(K).Size = 9", " 1  9  3 ", DisplayName = "a String")]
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
        => await AssertCompiledAsync(" 12  24 ", "Main",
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
}
