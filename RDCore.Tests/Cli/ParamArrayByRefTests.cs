using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.3.1.5</strong> A param array "behaves as if it was an array whose elements were 'byref' &lt;positional-param&gt; elements whose declared
/// types were Variant": an element given a variable is that variable, which what the procedure assigns to the element is assigned to, as the variable is
/// declared.
/// </summary>
/// <remarks>
/// Each expected outcome is what MS-VBA printed for the same code, in Excel (64-bit, en-US).
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.5 Parameter Lists")]
public sealed class ParamArrayByRefTests
{
    private const string Bump = "Private Sub Bump(ParamArray a() As Variant) ;;     a(0) = a(0) + 1 ;; End Sub";

    // the procedures of the case, then the statements of Main, each printing with P.
    private static async Task<string> RunAsync(string procedures, string body)
        => (await ModuleWorkspace.RunAsync([], Program(procedures, body))).Last();

    // the same, with the classes, in the interpreter and in the compiled engine.
    private static async Task AssertInBothEnginesAsync(string expected, string procedures, string body)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, (await ModuleWorkspace.RunAsync(Classes, Program(procedures, body), engine)).LastOrDefault(), $"{engine}");
        }
    }

    // Box has a default property, Bare has none.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Box", ClassModule("Box",
            "Option Explicit",
            "Private held As Long",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = held", "End Property",
            "Public Property Let Value(ByVal n As Long)", "    held = n", "End Property")),
        ("Bare", ClassModule("Bare", "Option Explicit", "Public N As Long")),
    ];

    private static string Program(string procedures, string body)
        => string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Private acc As String",
            string.Join("\r\n", procedures.Split(" ;; ")),
            "Private Sub P(ByVal x As Variant)", "    acc = acc & CStr(x) & \"|\"", "End Sub",
            "Public Sub Main()",
            "    On Error Resume Next",
            "    " + string.Join("\r\n    ", body.Split(" ;; ")),
            "    Debug.Print acc",
            "End Sub",
            string.Empty);

    [TestMethod]
    [DataRow(Bump, "Dim n As Variant ;; n = 1 ;; Bump n ;; P n", "2|", DisplayName = "a Variant variable")]
    [DataRow(Bump, "Dim n As Long ;; n = 1 ;; Bump n ;; P n ;; P TypeName(n)", "2|Long|", DisplayName = "a Long variable stays a Long")]
    [DataRow("Private Sub Bump(ParamArray a() As Variant) ;;     a(1) = a(1) + 1 ;; End Sub", "Dim x(2) As Long ;; x(1) = 5 ;; Bump 0, x(1) ;; P x(1)", "6|",
        DisplayName = "an element of an array")]
    [DataRow(Bump + " ;; Private Sub Outer(ParamArray b() As Variant) ;;     Bump b(0) ;; End Sub", "Dim n As Variant ;; n = 1 ;; Outer n ;; P n", "2|",
        DisplayName = "an element of a param array, passed on")]
    public async Task AVariableGivenToAParamArray_IsTheVariable(string procedures, string body, string expected)
        => Assert.AreEqual(expected, await RunAsync(procedures, body));

    [TestMethod]
    [DataRow(Bump, "Dim n As Variant ;; n = 1 ;; Bump (n) ;; P n", "1|", DisplayName = "in parentheses")]
    [DataRow(Bump, "Dim n As Variant ;; n = 1 ;; Bump n + 0 ;; P n", "1|", DisplayName = "an expression")]
    public async Task AValueGivenToAParamArray_IsACopy(string procedures, string body, string expected)
        => Assert.AreEqual(expected, await RunAsync(procedures, body));

    private const string Stash = "Private Sub Stash(ParamArray a() As Variant) ;;     a(0) = {0} ;; End Sub";

    [TestMethod]
    [DataRow("\"abc\"", "Dim n As Long ;; n = 1 ;; Stash n ;; P Err.Number ;; P n", "13|1|", DisplayName = "what a Long cannot hold is a type mismatch")]
    [DataRow("\"7\"", "Dim n As Long ;; n = 1 ;; Stash n ;; P Err.Number ;; P n ;; P TypeName(n)", "0|7|Long|", DisplayName = "let-coerced to a Long")]
    [DataRow("3.5", "Dim s As String ;; s = \"x\" ;; Stash s ;; P s ;; P TypeName(s)", "3.5|String|", DisplayName = "let-coerced to a String")]
    public async Task WhatIsAssignedToTheElement_IsLetCoercedToTheVariablesDeclaredType(string value, string body, string expected)
        => Assert.AreEqual(expected, await RunAsync(string.Format(Stash, value), body));

    // an element passed on by reference is the variable: what the procedure it is passed to assigns to its parameter is let-coerced to the
    // variable's type.
    private const string PassedOn = "Private Sub Outer(ParamArray b() As Variant) ;;     Assign b(0) ;; End Sub"
        + " ;; Private Sub Assign(ByRef x As Variant) ;;     x = {0} ;; End Sub"
        + " ;; Private Sub Outer2(ParamArray b() As Variant) ;;     Middle b(0) ;; End Sub"
        + " ;; Private Sub Middle(ByRef y As Variant) ;;     Assign y ;; End Sub";

    // Excel-verified.
    [TestMethod]
    [DataRow("x + 0.75", "Dim n As Long ;; n = 1 ;; Outer n ;; P n ;; P TypeName(n)", "2|Long|", DisplayName = "a Long, given a Double")]
    [DataRow("\"abc\"", "Dim n As Long ;; n = 1 ;; Outer n ;; P Err.Number ;; P n", "13|1|", DisplayName = "what a Long cannot hold is a type mismatch")]
    [DataRow("3", "Dim d As VbDayOfWeek ;; d = 1 ;; Outer d ;; P d", "3|", DisplayName = "an Enum variable")]
    [DataRow("x + 0.75", "Dim n As Long ;; n = 1 ;; Outer2 n ;; P n ;; P TypeName(n)", "2|Long|", DisplayName = "a Long, passed on twice")]
    [DataRow("5", "Dim s As String ;; s = \"a\" ;; Outer s ;; P s ;; P TypeName(s)", "5|String|", DisplayName = "a String variable, given a Long")]
    public async Task WhatIsAssignedToAnElementPassedOn_IsLetCoercedToTheVariablesDeclaredType(string value, string body, string expected)
        => Assert.AreEqual(expected, await RunAsync(string.Format(PassedOn, value), body));

    [TestMethod]
    public async Task AnObjectSetToTheElement_IsSetToTheVariable()
        => Assert.AreEqual("Collection|", await RunAsync(
            "Private Sub Stash(ParamArray a() As Variant) ;;     Set a(0) = New Collection ;; End Sub", "Dim v As Variant ;; v = 1 ;; Stash v ;; P TypeName(v)"));

    // P10: what the element reads as is a Variant holding the variable's value, of the type the variable is declared.
    [TestMethod]
    public async Task TheElement_ReadsAsAVariantOfTheVariablesType()
        => Assert.AreEqual("Long:3|Integer:2|", await RunAsync(
            "Private Function Peek(ParamArray a() As Variant) As String ;;     Peek = TypeName(a(0)) & \":\" & VarType(a(0)) ;; End Function",
            "Dim n As Long ;; P Peek(n) ;; Dim i As Integer ;; P Peek(i)"));

    // P11 (with names that do not hide P): every element of the array is its own argument's.
    [TestMethod]
    public async Task EveryElement_IsItsOwnArgument()
        => Assert.AreEqual("4|6|", await RunAsync(
            "Private Sub Twice(ParamArray a() As Variant) ;;     Dim k As Long ;;     For k = 0 To UBound(a) ;;         a(k) = a(k) * 2 ;;     Next ;; End Sub",
            "Dim u As Variant, w As Variant ;; u = 2 ;; w = 3 ;; Twice u, w, 4 ;; P u ;; P w"));

    #region an element that is an object variable, or a field of a record

    private const string Records = "Private Type Holder ;;     V As Variant ;;     O As Box ;; End Type ;; Private m As Holder";
    private const string LetElement = Records + " ;; Private Sub PutValue(ParamArray a() As Variant) ;;     a(0) = 96 ;; End Sub";

    [TestMethod]
    [DataRow("Dim c As Box ;; Set c = New Box ;; PutValue c ;; P Err.Number ;; P c.Value", "0|96|", DisplayName = "the default property of a class")]
    [DataRow("Dim c As Object ;; Set c = New Box ;; PutValue c ;; P Err.Number ;; P c.Value", "0|96|", DisplayName = "As Object")]
    [DataRow("Set m.O = New Box ;; PutValue m.O ;; P Err.Number ;; P m.O.Value", "0|96|", DisplayName = "a field of a record")]
    [DataRow("Dim c As Bare ;; Set c = New Bare ;; PutValue c ;; P Err.Number", "438|", DisplayName = "a class with no default property")]
    [DataRow("Dim c As Box ;; PutValue c ;; P Err.Number", "91|", DisplayName = "Nothing")]
    public async Task AValueLetToAnElementThatIsAnObjectVariable_IsLetToTheObjectsDefaultProperty(string body, string expected)
        => await AssertInBothEnginesAsync(expected, LetElement, body);

    [TestMethod]
    [DataRow("m.V = 1 ;; PutValue m.V ;; P Err.Number ;; P m.V", "0|96|", DisplayName = "a field of a variable")]
    [DataRow("Dim rs(1 To 2) As Holder ;; rs(1).V = 1 ;; PutValue rs(1).V ;; P Err.Number ;; P rs(1).V", "0|96|", DisplayName = "a field of an element")]
    public async Task AValueLetToAnElementThatIsAVariantField_IsLetToTheField(string body, string expected)
        => await AssertInBothEnginesAsync(expected, LetElement, body);

    [TestMethod]
    [DataRow("PutNew m.V ;; P Err.Number ;; P m.V.Value", "0|7|", DisplayName = "a Variant field")]
    [DataRow("Dim rs(1 To 2) As Holder ;; PutNew rs(1).V ;; P Err.Number ;; P rs(1).V.Value", "0|7|", DisplayName = "a Variant field of an element")]
    [DataRow("PutNew m.O ;; P Err.Number ;; P m.O.Value", "0|7|", DisplayName = "a field of the class")]
    [DataRow("Set m.O = New Box ;; m.O.Value = 1 ;; PutBare m.O ;; P Err.Number ;; P m.O.Value", "13|1|", DisplayName = "an object of another class")]
    public async Task AnObjectSetToAnElementThatIsAField_IsSetToTheField(string body, string expected)
        => await AssertInBothEnginesAsync(expected, Records
            + " ;; Private Sub PutNew(ParamArray a() As Variant) ;;     Set a(0) = New Box ;;     a(0).Value = 7 ;; End Sub"
            + " ;; Private Sub PutBare(ParamArray a() As Variant) ;;     Set a(0) = New Bare ;; End Sub", body);

    #endregion
}
