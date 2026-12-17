using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A statement compiled code gives up on halfway, which the interpreter runs from its start: nothing a program can see ran before that, and no loop or
/// selector is compiled code's that the statement didn't give it.
/// </summary>
[TestClass]
public sealed class CompiledGiveUpTests
{
    // the default member is 2 the first time it is read, then 3: one read twice gives another answer.
    private static readonly (string Name, string Source)[] Counter =
    [
        ("Counter", ClassModule("Counter",
            "Option Explicit",
            "Private mCount As Long",
            "Public Property Get Value() As Long",
            "Attribute Value.VB_UserMemId = 0",
            "    mCount = mCount + 1",
            "    Value = mCount + 1",
            "End Property",
            "Public Property Get Count() As Long",
            "    Count = mCount",
            "End Property")),
    ];

    private static string Module(params string[] lines) => Program([
        "Option Explicit",
        "Private Type TItem", "    N As Long", "    V As Variant", "End Type",
        "Private C As Counter",
        "Private Common As Long",
        "Public Sub Main()",
        "    Set C = New Counter",
        "    Common = 4",
        "    Walk C",
        "    Debug.Print \"|\"; C.Count",
        "End Sub",
        "Private Function Returned() As Variant",
        "    Set Returned = C",
        "End Function",
        "Private Function Half() As Double",
        "    Half = 0.5",
        "End Function",
        "Private Function One() As Long",
        "    One = 1",
        "End Function",
        "Private Sub Take(ByVal N As Long, ByVal M As Long)",
        "    Debug.Print N; M;",
        "End Sub",
        .. lines]);

    [TestMethod]
    [DataRow("R = Len(CStr(X)) + P.V", " 6 | 1 ", DisplayName = "in a String")]
    [DataRow("R = Len(CStr(W(1))) + P.V", " 6 | 1 ", DisplayName = "an element of an array of Variants")]
    [DataRow("R = VarType(X) + P.V", " 8 | 1 ", DisplayName = "the type of what it returns")]
    [DataRow("If Len(CStr(X)) + P.V = 6 Then R = 7", " 7 | 1 ", DisplayName = "a condition")]
    [DataRow("Take P.V, Len(CStr(X))", " 5  1  0 | 1 ", DisplayName = "an argument")]
    [DataRow("P.N = Len(CStr(X)) + P.V: R = P.N", " 6 | 1 ", DisplayName = "a Let of a field")]
    public async Task ADefaultMemberALibraryFunctionReads_IsReadOnce(string body, string expected)
        => await AssertAlikeAsync(Module([
            "Private Sub Walk(ByVal X As Variant)",
            "    Dim P As TItem, W(1 To 1) As Variant, R As Long",
            "    Set W(1) = X",
            "    P.V = \"5\"",
            .. body.Split(": ").Select(line => "    " + line),
            "    Debug.Print R;",
            "End Sub"]), Counter, expected: expected);

    [TestMethod]
    [DataRow("Abs(X)", DisplayName = "of a variable's object")]
    [DataRow("Len(Returned())", DisplayName = "of the object a function returns")]
    public async Task ADefaultMember_IsReadOnce_BeforeAnElementOutsideItsArray(string read)
        => await AssertAlikeAsync(Module(
            "Private Sub Walk(ByVal X As Variant)",
            "    Dim Z(1 To 3) As Long, R As Long",
            "    On Error Resume Next",
            $"    R = {read} + Z(9)",
            "    Debug.Print R; Err.Number;",
            "End Sub"), Counter, expected: " 0  9 | 1 ");

    // the array the default member redimensions is the one there was before: the element is found after the value, and its subscript before the member runs.
    [TestMethod]
    public async Task ADefaultMemberThatRedimensionsTheArray_WritesTheElementTheInterpreterWrites()
        => await AssertAlikeAsync(Program(
            "Option Explicit",
            "Public A() As Long",
            "Public Sub Main()",
            "    Dim X As Variant",
            "    ReDim A(1 To 3)",
            "    Set X = New Renewer",
            "    A(Len(CStr(X))) = Len(CStr(X)) + 4",
            "    Debug.Print UBound(A); A(1)",
            "End Sub"), [("Renewer", ClassModule("Renewer",
                "Option Explicit",
                "Public Property Get Value() As Long",
                "Attribute Value.VB_UserMemId = 0",
                "    ReDim A(1 To UBound(A) + 1)",
                "End Property"))]);

    // a ParamArray given a Variant parameter that is its caller's Long is the interpreter's to collect, once the call before it is made.
    [TestMethod]
    public async Task ACallBeforeAParamArrayTheInterpreterCollects_IsMadeOnce()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim L As Long",
            "    L = 4",
            "    Walk L",
            "End Sub",
            "Private Sub Walk(V As Variant)",
            "    Many Called(), V",
            "End Sub",
            "Private Function Called() As Long",
            "    Debug.Print \"called\";",
            "    Called = 1",
            "End Function",
            "Private Sub Many(ByVal First As Long, ParamArray Rest() As Variant)",
            "    Debug.Print First; Rest(0)",
            "End Sub"), expected: "called 1  4 ");

    // the value of a Let is evaluated before the subscripts call (MS-VBAL §5.4.3.8): one that fails calls nothing, and one computed is computed of what was there.
    // A variable, an element or a public variable is read as it is assigned, after them, as the interpreter reads it.
    [TestMethod]
    [DataRow("A(Moved()) = 1 \\ Zero", " 0  1 | 11 ", DisplayName = "a division by 0")]
    [DataRow("A(Moved()) = B(9)", " 0  1 | 9 ", DisplayName = "an element outside its array")]
    [DataRow("A(Moved()) = K + 0", " 1  6 | 0 ", DisplayName = "an operation")]
    [DataRow("A(Moved()) = (K)", " 1  6 | 0 ", DisplayName = "a variable in parentheses")]
    [DataRow("A(Moved()) = K", " 6  6 | 0 ", DisplayName = "a variable")]
    [DataRow("A(Moved()) = B(1)", " 6  6 | 0 ", DisplayName = "an element")]
    [DataRow("A(Moved()) = P.N", " 6  6 | 0 ", DisplayName = "a field of a record")]
    public async Task TheValueOfALet_IsEvaluatedBeforeTheSubscriptsCall(string let, string expected)
        => await AssertAlikeAsync(Program(
            "Option Explicit",
            "Private Type TItem", "    N As Long", "End Type",
            "Private P As TItem",
            "Private B(1 To 1) As Long",
            "Private K As Long",
            "Public Sub Main()",
            "    K = 1",
            "    B(1) = 1",
            "    P.N = 1",
            "    Walk",
            "End Sub",
            "Private Sub Walk()",
            "    Dim A(1 To 3) As Long, Zero As Long",
            "    On Error Resume Next",
            $"    {let}",
            "    Debug.Print A(2); K; \"|\"; Err.Number",
            "End Sub",
            "Private Function Moved() As Long",
            "    K = K + 5",
            "    B(1) = B(1) + 5",
            "    P.N = P.N + 5",
            "    Moved = 2",
            "End Function"), expected: expected);

    // the items of a Debug.Print before one that fails are written (MS-VBAL §5.4.5.8).
    [TestMethod]
    [DataRow("1; CByte(N)", DisplayName = "a number")]
    [DataRow("One(); CByte(N)", DisplayName = "what a function returns")]
    public async Task AnItemOfADebugPrintThatFails_IsAfterTheItemsBeforeIt(string items)
        => await AssertAlikeAsync(Module(
            "Private Sub Walk(ByVal X As Variant)",
            "    Dim N As Long",
            "    N = 300",
            "    On Error Resume Next",
            $"    Debug.Print {items}",
            "    Debug.Print Err.Number;",
            "End Sub"), Counter, expected: " 1  6 | 0 ");

    // a function that looks at the object, and not at its default member, is still compiled code's.
    [TestMethod]
    public async Task IsObjectAndTypeName_OfAnObject_AreCalledByCompiledCode()
        => await AssertAlikeAsync(Module(
            "Private Sub Walk(ByVal X As Variant)",
            "    Dim S As String, B As Boolean",
            "    B = IsObject(X)",
            "    S = TypeName(X)",
            "    If B Then Debug.Print S;",
            "End Sub"), "Walk", recoveries: 0, classes: Counter, expected: "Counter| 0 ");

    // MS-VBAL §5.4.2.3: a For whose statement the interpreter runs, after all, counts to the end the interpreter gave it.
    [TestMethod]
    [DataRow("For J = CLng(Half() * 2) To P.N", DisplayName = "to a field of a record")]
    [DataRow("For J = CLng(Half() * 2) To Z(1)", DisplayName = "to an element of an array")]
    [DataRow("For J = CLng(Half() * 2) To Common", DisplayName = "to a variable of the module")]
    [DataRow("For J = P.N - 3 To CLng(Half() * 8)", DisplayName = "from a field of a record")]
    [DataRow("For J = 1 To P.N Step CLng(Half() * 2)", DisplayName = "by what a function returns")]
    public async Task AForTheInterpreterOpens_RunsToItsEnd(string opener)
        => await AssertAlikeAsync(Module(
            "Private Sub Walk(ByVal X As Variant)",
            "    Dim P As TItem, Z(1 To 1) As Long, J As Long, R As Long",
            "    P.N = 4",
            "    Z(1) = 4",
            $"    {opener}",
            "        R = R + J",
            "    Next",
            "    Debug.Print R; J;",
            "End Sub"), Counter, expected: " 10  5 | 0 ");

    // MS-VBAL §5.4.2.10: the same of a Select Case, whose Cases compare the selector the interpreter evaluated.
    [TestMethod]
    [DataRow("Select Case CLng(Half() * 2) + P.N", DisplayName = "a field of a record")]
    [DataRow("Select Case CLng(Half() * 2) + Common", DisplayName = "a variable of the module")]
    public async Task ASelectTheInterpreterOpens_IsComparedWithItsSelector(string opener)
        => await AssertAlikeAsync(Module(
            "Private Sub Walk(ByVal X As Variant)",
            "    Dim P As TItem, R As Long",
            "    P.N = 4",
            $"    {opener}",
            "        Case 0: R = 1",
            "        Case 5: R = 2",
            "        Case Else: R = 3",
            "    End Select",
            "    Debug.Print R;",
            "End Sub"), Counter, expected: " 2 | 0 ");

    // the same of a String: the selector the interpreter evaluated is "44", which the first Case is equal to, and the second is not.
    [TestMethod]
    public async Task ASelectTheInterpreterOpens_OfAString_IsComparedWithItsSelector()
        => await AssertAlikeAsync(Program(
            "Option Explicit",
            "Private Type TItem", "    S As String", "End Type",
            "Public Sub Main()",
            "    Dim P As TItem, R As Long",
            "    P.S = \"4\"",
            "    Select Case FS(\"4\") & P.S",
            "        Case \"44\": R = 1",
            "        Case \"4\": R = 2",
            "        Case Else: R = 3",
            "    End Select",
            "    Debug.Print R;",
            "End Sub",
            "Private Function FS(ByVal T As String) As String",
            "    FS = T",
            "End Function"), expected: " 1 ");

    // a call made before the object is declined is known: the interpreter, which runs the statement, makes no call of it again.
    [TestMethod]
    [DataRow("Called() + Abs(X)", DisplayName = "before it")]
    [DataRow("Abs(X) + Called()", DisplayName = "after it")]
    public async Task ACallNextToAnObjectDeclined_IsMadeOnce(string sum)
        => await AssertAlikeAsync(Module(
            "Private Sub Walk(ByVal X As Variant)",
            "    Dim R As Long",
            $"    R = {sum}",
            "    Debug.Print R;",
            "End Sub",
            "Private Function Called() As Long",
            "    Debug.Print \"called\";",
            "    Called = 1",
            "End Function"), Counter, expected: "called 3 | 1 ");

    // MS-VBAL §5.4.3.8: the subscripts of the array a Variant holds are evaluated before the value, which then reads what their calls changed.
    [TestMethod]
    public async Task ALetToTheArrayAVariantHolds_EvaluatesItsSubscriptsFirst()
        => await AssertAlikeAsync(Program(
            "Option Explicit",
            "Public Sub Main()",
            "    Dim W As Variant, G As Long",
            "    G = 5",
            "    W = Array(0, 0, 0, 0, 0, 0)",
            "    W(Shrink(G)) = G + 0",
            "    Debug.Print W(4); G;",
            "End Sub",
            "Private Function Shrink(ByRef N As Long) As Long",
            "    N = N - 1",
            "    Shrink = N",
            "End Function"), expected: " 4  4 ");
}
