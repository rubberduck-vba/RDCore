using RDCore.Runtime.Compiled;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Let</c> of a public variable of an object (<strong>MS-VBAL §5.4.3.8</strong>), of an object variable or of the object of a <c>With</c> block declared
/// as a class: compiled code writes the value, let-coerced to the variable's type, in the variable's cell, with no support call. The variable is the one the
/// object's class has, found each time: an object of a class that implements the declared one as an interface has a <c>Property Let</c> for it, which the
/// interpreter calls. An object variable that holds <c>Nothing</c>, a variable that is no scalar (a <c>Variant</c>, which may hold an object), and a value
/// out of the variable's range are the interpreter's. A program runs as it does in the interpreter.
/// </summary>
[TestClass]
public sealed class CompiledMemberFieldLetTests
{
    // a class whose public variables are written; a class used as an interface, and one that implements it; an object that says when it terminates.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Point", ModuleWorkspace.ClassModule("Point",
            "Option Explicit",
            "Public X As Long",
            "Public R As Double",
            "Public B As Byte",
            "Public Flag As Boolean",
            "Public V As Variant",
            "Public Property Let Bump(ByRef Value As Long)",
            "    X = X + Value",
            "    Value = 99",
            "End Property")),
        ("IShape", ModuleWorkspace.ClassModule("IShape", "Option Explicit", "Public Size As Long")),
        ("Square", ModuleWorkspace.ClassModule("Square",
            "Option Explicit",
            "Implements IShape",
            "Private mSize As Long",
            "Private Property Let IShape_Size(ByVal Value As Long)",
            "    Debug.Print \"square\"; Value",
            "    mSize = Value",
            "End Property",
            "Private Property Get IShape_Size() As Long",
            "    IShape_Size = mSize",
            "End Property")),
        ("Noisy", ModuleWorkspace.ClassModule("Noisy",
            "Option Explicit",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"gone\"",
            "End Sub")),
    ];

    private static string Program(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    // the program run both ways, printing expected; then the statements the procedure named had the interpreter run as support calls. Under the random
    // walk-back any activation may be handed to the interpreter, which runs the statements after.
    private static async Task AssertLetAsync(string program, string procedure, long supportCalls, string expected)
    {
        var compiled = await AssertAlikeAsync(program, Classes, expected);
        Assert.IsTrue(compiled.TryGetValue(procedure, out var result), $"{procedure} was not called");
        var body = result.Body ?? throw new AssertFailedException($"{procedure}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        if (CompiledExecution.HandsOverAtRandom)
        {
            return;
        }

        Assert.AreEqual(supportCalls, body.SupportCallsMade, $"{procedure}'s support calls");
    }

    // a Long, a Double and a Boolean public variable of an object a parameter refers to, each written in a loop and read after it, where the object holds them.
    [TestMethod]
    public async Task APublicVariableOfAnObject_IsWrittenByCompiledCode()
        => await AssertLetAsync(Program(
            "Public Sub Main()",
            "    Dim P As Point",
            "    Set P = New Point",
            "    Debug.Print Filled(P, 10)",
            "    Debug.Print P.X; P.R",
            "End Sub",
            "Private Function Filled(ByVal P As Point, ByVal N As Long) As Long",
            "    Dim I As Long",
            "    For I = 1 To N",
            "        P.X = I",
            "        P.R = I / 4",
            "        P.Flag = I Mod 2 = 0",
            "    Next",
            "    Filled = P.X * 1000 + P.R * 10 - P.Flag",
            "End Function"), "Filled", supportCalls: 0, expected: "10026");

    // a public variable of two objects in turn, at one statement: each pass reads and writes the variable of the object it is given, never the other's.
    [TestMethod]
    public async Task APublicVariableOfTwoObjectsInTurn_AtOneStatement_IsEachObjectsOwn()
        => await AssertLetAsync(Program(
            "Public Sub Main()",
            "    Dim A As Point, B As Point, I As Long",
            "    Set A = New Point",
            "    Set B = New Point",
            "    For I = 1 To 3",
            "        Grown A, I",
            "        Grown B, I * 10",
            "    Next",
            "    Debug.Print A.X & \"/\" & B.X",
            "End Sub",
            "Private Sub Grown(ByVal P As Point, ByVal N As Long)",
            "    P.X = P.X + N",
            "End Sub"), "Grown", supportCalls: 0, expected: "6/60");

    // the value let-coerced to the variable's type: a Double to a Long, rounded to even; then a value out of a Byte's range, error 6 at the statement.
    [TestMethod]
    public async Task TheValue_IsLetCoercedToTheVariablesType_AndOneOutOfItsRange_IsAnOverflowAtTheStatement()
        => await AssertLetAsync(Program(
            "Public Sub Main()",
            "    Dim P As Point",
            "    Set P = New Point",
            "    Coerced P",
            "End Sub",
            "Private Sub Coerced(ByVal P As Point)",
            "    Dim I As Long, Total As Long",
            "    For I = 1 To 10",
            "        P.X = I / 4",
            "        Total = Total + P.X",
            "    Next",
            "    Debug.Print Total",
            "    P.B = 255",
            "    Debug.Print P.B",
            "    P.B = 245 + I",
            "    Debug.Print \"not here\"",
            "End Sub"), "Coerced", supportCalls: 0, expected: "13 ; 255 | 6 VBR00006");

    // a public variable of the object of a With block, written in a loop inside the block.
    [TestMethod]
    public async Task APublicVariableOfTheObjectOfAWithBlock_IsWrittenByCompiledCode()
        => await AssertLetAsync(Program(
            "Public Sub Main()",
            "    Dim P As Point",
            "    Set P = New Point",
            "    Debug.Print Within(P, 5)",
            "End Sub",
            "Private Function Within(ByVal P As Point, ByVal N As Long) As Long",
            "    Dim I As Long",
            "    With P",
            "        For I = 1 To N",
            "            .X = .X + I",
            "        Next",
            "    End With",
            "    Within = P.X",
            "End Function"), "Within", supportCalls: 0, expected: "15");

    // an object of a class that implements the declared class as an interface: the Property Let of its own class is called, by the interpreter, each time
    // the statement runs; an object of the declared class has its variable written.
    [TestMethod]
    public async Task AnObjectOfAClassThatImplementsTheDeclaredOne_HasItsPropertyLetCalled()
        => await AssertLetAsync(Program(
            "Public Sub Main()",
            "    Dim S As IShape, Plain As IShape",
            "    Set S = New Square",
            "    Set Plain = New IShape",
            "    Debug.Print Sized(S, Plain)",
            "End Sub",
            "Private Function Sized(ByVal S As IShape, ByVal Plain As IShape) As Long",
            "    Dim I As Long",
            "    For I = 1 To 2",
            "        S.Size = I",
            "        Plain.Size = I * 10",
            "    Next",
            "    Sized = S.Size + Plain.Size",
            "End Function"), "Sized", supportCalls: 0, expected: "square 1 ; square 2 ; 22");

    // one member access, of a variable that refers to one object, then another, in turn: each write and each read is of the object the variable refers to
    // then, the variable found again for each.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task OneAccess_OfObjectsInTurn_WritesAndReadsTheVariableOfEach()
        => await AssertLetAsync(Program(
            "Public Sub Main()",
            "    Dim A As Point, B As Point",
            "    Set A = New Point",
            "    Set B = New Point",
            "    Debug.Print InTurn(A, B, 6)",
            "    Debug.Print A.X; B.X",
            "End Sub",
            "Private Function InTurn(ByVal A As Point, ByVal B As Point, ByVal N As Long) As Long",
            "    Dim I As Long, P As Point",
            "    For I = 1 To N",
            "        If I Mod 2 = 1 Then Set P = A Else Set P = B",
            "        P.X = P.X + I",
            "    Next",
            "    InTurn = A.X * 100 + B.X",
            "End Function"), "InTurn", supportCalls: 0, expected: "912 ; 9  12");

    // one member access, of a variable that refers in turn to an object of a class that implements the declared one and to one of the declared class: the
    // first has its Property Let called each time, the second its variable written.
    [TestMethod]
    public async Task OneAccess_OfAnImplementingObjectAndADeclaredOneInTurn_CallsTheLetOrWritesTheVariable()
        => await AssertLetAsync(Program(
            "Public Sub Main()",
            "    Dim S As IShape, Plain As IShape",
            "    Set S = New Square",
            "    Set Plain = New IShape",
            "    Debug.Print Mixed(S, Plain)",
            "End Sub",
            "Private Function Mixed(ByVal S As IShape, ByVal Plain As IShape) As Long",
            "    Dim I As Long, Q As IShape",
            "    For I = 1 To 4",
            "        If I Mod 2 = 1 Then Set Q = S Else Set Q = Plain",
            "        Q.Size = I",
            "    Next",
            "    Mixed = S.Size * 10 + Plain.Size",
            "End Function"), "Mixed", supportCalls: 0, expected: "square 1 ; square 3 ; 34");

    // an object variable declared As New holds no object until its member is used: the interpreter makes it, then writes the variable; one that holds Nothing
    // is error 91, at the statement.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnObjectVariableWithNoObject_IsTheInterpreters_WhichMakesItOrRaisesError91()
        => await AssertLetAsync(Program(
            "Public Sub Main()",
            "    Unset",
            "End Sub",
            "Private Sub Unset()",
            "    Dim Q As New Point, P As Point",
            "    Q.X = 5",
            "    Debug.Print Q.X",
            "    P.X = 1",
            "    Debug.Print \"not here\"",
            "End Sub"), "Unset", supportCalls: 0, expected: "5 | 91 VBR00091");

    // a Variant public variable holding an object, given a number: the object it held is let go of, and terminates, as the interpreter writes the cell.
    [TestMethod]
    public async Task AVariantPublicVariableHoldingAnObject_IsWrittenByTheInterpreter_AndTheObjectTerminates()
        => await AssertLetAsync(Program(
            "Public Sub Main()",
            "    Dim P As Point",
            "    Set P = New Point",
            "    Replaced P",
            "    Debug.Print P.V",
            "End Sub",
            "Private Sub Replaced(ByVal P As Point)",
            "    Set P.V = New Noisy",
            "    P.V = 5",
            "    Debug.Print \"after\"",
            "End Sub"), "Replaced", supportCalls: 2, expected: "gone ; after ; 5");

    // a Property Let whose value parameter is ByRef is given the value, not the variable: what it assigns to its parameter leaves the variable as it was.
    [TestMethod]
    public async Task APropertyLetsByRefValueParameter_LeavesTheVariableGivenAsItWas()
        => await AssertLetAsync(Program(
            "Public Sub Main()",
            "    Dim P As Point",
            "    Set P = New Point",
            "    Debug.Print Bumped(P)",
            "End Sub",
            "Private Function Bumped(ByVal P As Point) As Long",
            "    Dim I As Long",
            "    I = 3",
            "    P.Bump = I",
            "    Bumped = I * 100 + P.X",
            "End Function"), "Bumped", supportCalls: 0, expected: "303");

    // the value is evaluated before the object, as the interpreter evaluates it: a function that Sets the variable to another object, called for the
    // value, has the value written to that other object.
    [TestMethod]
    public async Task TheValueIsEvaluatedBeforeTheObject_WhichAFunctionCalledForIt_MayChange()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim P As Point, First As Point",
            "    Set P = New Point",
            "    Set First = P",
            "    P.X = Swap(P)",
            "    Debug.Print First.X; P.X",
            "End Sub",
            "Private Function Swap(ByRef Q As Point) As Long",
            "    Set Q = New Point",
            "    Swap = 7",
            "End Function"), Classes, "0  7");

    // one variable referring to two objects in turn, then to a new object at each turn: each write and read is of the object the variable refers to then.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AVariableReferringToAnotherObject_WritesThatObjectsVariable()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Alternated(); Renewed()",
            "End Sub",
            "Private Function Alternated() As Long",
            "    Dim A As Point, B As Point, P As Point, I As Long",
            "    Set A = New Point",
            "    Set B = New Point",
            "    For I = 1 To 6",
            "        If I Mod 2 = 0 Then",
            "            Set P = A",
            "        Else",
            "            Set P = B",
            "        End If",
            "        P.X = P.X + I",
            "    Next",
            "    Alternated = A.X * 100 + B.X",
            "End Function",
            "Private Function Renewed() As Long",
            "    Dim P As Point, I As Long, T As Long",
            "    For I = 1 To 6",
            "        Set P = New Point",
            "        P.X = P.X + I",
            "        T = T + P.X",
            "    Next",
            "    Renewed = T",
            "End Function"), Classes, "1209  21");
}
