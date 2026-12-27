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

    // Box has a default property, Bare has none. Reader is given a param array as a member of a class.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Box", ClassModule("Box",
            "Option Explicit",
            "Private held As Long",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = held", "End Property",
            "Public Property Let Value(ByVal n As Long)", "    held = n", "End Property")),
        ("Bare", ClassModule("Bare", "Option Explicit", "Public N As Long")),
        ("Reader", ClassModule("Reader",
            "Option Explicit",
            "Public Function ValueOf(ParamArray a() As Variant) As String", "    ValueOf = CStr(a(0).Value)", "End Function",
            "Public Function TextOf(ParamArray a() As Variant) As String", "    TextOf = a(0)", "End Function")),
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

    #region an element that is an array

    private const string PutItem = "Private Sub PutItem(ParamArray a() As Variant) ;;     a(0)(0) = 88 ;; End Sub";

    [TestMethod]
    [DataRow("Dim x(1) As Long ;; x(0) = 5 ;; PutItem x ;; P Err.Number ;; P x(0)", "0|88|", DisplayName = "with fixed bounds")]
    [DataRow("Dim x() As Long ;; ReDim x(1) ;; x(0) = 5 ;; PutItem x ;; P Err.Number ;; P x(0)", "0|88|", DisplayName = "resizable")]
    [DataRow("Dim x() As String ;; ReDim x(1) ;; PutItem x ;; P Err.Number ;; P x(0)", "0|88|", DisplayName = "of Strings")]
    [DataRow("Dim x() As Variant ;; ReDim x(1) ;; PutItem x ;; P Err.Number ;; P x(0)", "0|88|", DisplayName = "of Variants")]
    [DataRow("Dim v As Variant ;; v = Array(5, 6) ;; PutItem v ;; P Err.Number ;; P v(0)", "0|88|", DisplayName = "held by a Variant")]
    [DataRow("Dim x(1) As Long ;; x(0) = 5 ;; Outer x ;; P Err.Number ;; P x(0)", "0|88|", DisplayName = "passed on from another param array")]
    [DataRow("Dim x(1) As Long, i As Long, n As Long ;; For i = 0 To 1 ;; x(i) = 5 ;; n = n + x(i) ;; Next ;; PutItem x ;; For i = 0 To 1 ;; n = n + x(i) ;; Next ;; P n",
        "103|", DisplayName = "read in a loop before and after the call")]
    public async Task AnElementOfAnArrayGivenToAParamArray_IsWrittenInTheCallersArray(string body, string expected)
        => await AssertInBothEnginesAsync(expected,
            PutItem + " ;; Private Sub Outer(ParamArray b() As Variant) ;;     PutItem b(0) ;; End Sub", body);

    [TestMethod]
    public async Task AnObjectSetInAnArrayGivenToAParamArray_IsSetInTheCallersArray()
        => await AssertInBothEnginesAsync("0|Bare|",
            "Private Sub PutObject(ParamArray a() As Variant) ;;     Set a(0)(0) = New Bare ;; End Sub",
            "Dim x(1) As Object ;; PutObject x ;; P Err.Number ;; P TypeName(x(0))");

    [TestMethod]
    public async Task TheArrayAssignedToAVariantFromTheElement_IsACopy()
        => await AssertInBothEnginesAsync("0|5|",
            "Private Sub Keep(ParamArray a() As Variant) ;;     Dim c As Variant ;;     c = a(0) ;;     c(0) = 1 ;; End Sub",
            "Dim x(1) As Long ;; x(0) = 5 ;; Keep x ;; P Err.Number ;; P x(0)");

    // what the element is assigned from: longs is 3 To 6, shorts another element type, held a Variant.
    private const string PutWhole = "Private longs() As Long ;; Private shorts() As Integer ;; Private held As Variant"
        + " ;; Private Sub PutWhole(ParamArray a() As Variant) ;;     {0} ;; End Sub";

    private const string Resizable = "Dim x() As Long ;; ReDim x(1) ;; x(0) = 5";
    private const string FixedBounds = "Dim x(1) As Long ;; x(0) = 5";

    [TestMethod]
    [DataRow("a(0) = 99", Resizable, "458|1|5|", DisplayName = "a number")]
    [DataRow("a(0) = 99", FixedBounds, "458|1|5|", DisplayName = "a number, to fixed bounds")]
    [DataRow("a(0) = Array(1, 2)", Resizable, "458|1|5|", DisplayName = "an array of Variants")]
    [DataRow("a(0) = Empty", Resizable, "458|1|5|", DisplayName = "Empty")]
    [DataRow("a(0) = shorts", Resizable + " ;; ReDim shorts(1)", "458|1|5|", DisplayName = "an array of Integers")]
    [DataRow("Set a(0) = New Bare", Resizable, "13|1|5|", DisplayName = "Set")]
    public async Task WhatIsNoArrayOfTheElementType_AssignedToAnElementThatIsAnArray_IsAnError_AndTheArrayIsUnchanged(
        string assignment, string declaration, string expected)
        => await AssertInBothEnginesAsync(expected, string.Format(PutWhole, assignment), declaration + " ;; PutWhole x ;; P Err.Number ;; P UBound(x) ;; P x(0)");

    // RD-VBAL §5.3.1.11: MS-VBA raises no error, and leaves zeros in the array.
    [TestMethod]
    public async Task AnArrayAssignedToAnElementThatIsAnArrayWithFixedBounds_IsError458()
        => await AssertInBothEnginesAsync("458|1|5|", string.Format(PutWhole, "a(0) = longs"),
            "ReDim longs(1) ;; longs(0) = 7 ;; " + FixedBounds + " ;; PutWhole x ;; P Err.Number ;; P UBound(x) ;; P x(0)");

    [TestMethod]
    [DataRow("a(0) = longs", DisplayName = "an array of the element type")]
    [DataRow("a(0) = held", DisplayName = "a Variant that holds one")]
    public async Task AnArrayOfTheElementType_AssignedToAnElementThatIsAResizableArray_IsCopiedIntoIt(string assignment)
        => await AssertInBothEnginesAsync("0|3|6|7|", string.Format(PutWhole, assignment),
            "ReDim longs(3 To 6) ;; longs(3) = 7 ;; held = longs ;; " + Resizable
            + " ;; PutWhole x ;; P Err.Number ;; longs(3) = 8 ;; held(3) = 8 ;; P LBound(x) ;; P UBound(x) ;; P x(3)");

    #endregion

    #region an element that is a fixed-length String

    private const string PutText = "Private Type Texts ;;     F As String * 3 ;;     G(1) As String * 3 ;; End Type"
        + " ;; Private Sub PutText(ParamArray a() As Variant) ;;     a(0) = \"abcd\" ;; End Sub";

    [TestMethod]
    [DataRow("Dim s As String * 3 ;; s = \"xyz\" ;; PutText s ;; P Err.Number ;; P s", "0|abc|", DisplayName = "a variable")]
    [DataRow("Dim s(2) As String * 3 ;; s(1) = \"xyz\" ;; PutText s(1) ;; P Err.Number ;; P s(1)", "0|abc|", DisplayName = "an element of an array")]
    [DataRow("Dim r As Texts ;; r.F = \"xyz\" ;; PutText r.F ;; P Err.Number ;; P r.F", "0|abc|", DisplayName = "a field of a record")]
    [DataRow("Dim r As Texts ;; r.G(0) = \"xyz\" ;; PutText r.G(0) ;; P Err.Number ;; P r.G(0)", "0|abc|", DisplayName = "an element of a field")]
    [DataRow("Dim s As String * 3 ;; s = \"xyz\" ;; PutText (s) ;; P Err.Number ;; P s", "0|xyz|", DisplayName = "in parentheses, a copy")]
    [DataRow("Dim s As String * 3 ;; s = \"xyz\" ;; Outer s ;; P Err.Number ;; P s", "0|abc|", DisplayName = "passed on to a Variant parameter")]
    public async Task AFixedLengthStringGivenToAParamArray_IsAssignedFittedToItsLength(string body, string expected)
        => await AssertInBothEnginesAsync(expected, PutText
            + " ;; Private Sub Outer(ParamArray b() As Variant) ;;     Assign b(0) ;; End Sub"
            + " ;; Private Sub Assign(ByRef x As Variant) ;;     x = \"abcd\" ;; End Sub", body);

    [TestMethod]
    public async Task AFixedLengthStringGivenTwice_KeepsTheLastAssignment()
        => await AssertInBothEnginesAsync("yyyy|",
            "Private Sub PutBoth(ParamArray a() As Variant) ;;     a(0) = \"xxxx\" ;;     a(1) = \"yyyy\" ;; End Sub",
            "Dim s As String * 4 ;; PutBoth s, s ;; P s");

    #endregion

    #region a variable that a later argument assigns

    // ValueOf reads an object's value, TextOf a String, each in the procedure given the arguments; SwapBox and SwapText assign the variable they are given.
    private const string Later = "Private Function SwapBox(ByRef c As Box) As Long ;;     Set c = New Box ;;     c.Value = 2 ;; End Function"
        + " ;; Private Function SwapObject(ByRef c As Object) As Long ;;     Set c = New Box ;;     c.Value = 2 ;; End Function"
        + " ;; Private Function SwapText(ByRef s As String) As Long ;;     s = \"two\" ;; End Function"
        + " ;; Private Function ValueOf(ParamArray a() As Variant) As String ;;     ValueOf = CStr(a(0).Value) ;; End Function"
        + " ;; Private Function TextOf(ParamArray a() As Variant) As String ;;     TextOf = a(0) ;; End Function"
        + " ;; Private Sub PrintValue(ParamArray a() As Variant) ;;     P a(0).Value ;; End Sub"
        + " ;; Private Sub PrintText(ParamArray a() As Variant) ;;     P a(0) ;; End Sub"
        + " ;; Private Property Get ValueIn(ParamArray a() As Variant) As String ;;     ValueIn = CStr(a(0).Value) ;; End Property"
        + " ;; Private Sub PutValue(ParamArray a() As Variant) ;;     a(0) = 96 ;; End Sub"
        + " ;; Private Sub PutText(ParamArray a() As Variant) ;;     a(0) = \"abcd\" ;;     P a(0) ;; End Sub";

    private const string OneBox = "Dim c As Box ;; Set c = New Box ;; ";

    // the later argument lets go of the variable's reference to the object, its only one.
    [TestMethod]
    [DataRow("P ValueOf(c, SwapBox(c))", DisplayName = "a Function")]
    [DataRow("PrintValue c, SwapBox(c)", DisplayName = "a Sub")]
    [DataRow("P ValueIn(c, SwapBox(c))", DisplayName = "a Property Get")]
    [DataRow("Dim v As Variant ;; v = VBA.Array(c, SwapBox(c)) ;; P v(0).Value", DisplayName = "VBA.Array")]
    [DataRow("Dim o As Object ;; Set o = Choose(1, c, SwapBox(c)) ;; P o.Value", DisplayName = "Choose")]
    [DataRow("Dim o As Object ;; Set o = Switch(True, c, True, SwapBox(c)) ;; P o.Value", DisplayName = "Switch")]
    public async Task AnObjectOfAClass_ReplacedByALaterArgument_IsTheOneTheVariableHeldWhereItIsWritten(string call)
        => await AssertInBothEnginesAsync("0|", Later, OneBox + call);

    [TestMethod]
    [DataRow("P TextOf(s, SwapText(s))", DisplayName = "a Function")]
    [DataRow("PrintText s, SwapText(s)", DisplayName = "a Sub")]
    [DataRow("P Choose(1, s, SwapText(s))", DisplayName = "Choose")]
    [DataRow("P Switch(True, s, True, SwapText(s))", DisplayName = "Switch")]
    public async Task AFixedLengthString_AssignedByALaterArgument_IsReadWhereItIsWritten(string call)
        => await AssertInBothEnginesAsync("one|", Later, "Dim s As String * 3 ;; s = \"one\" ;; " + call);

    [TestMethod]
    [DataRow(OneBox + "Dim r As New Reader ;; P r.ValueOf(c, SwapBox(c))", "2|", DisplayName = "an object, given to a member of a class")]
    [DataRow("Dim s As String * 3, r As New Reader ;; s = \"one\" ;; P r.TextOf(s, SwapText(s))", "two|", DisplayName = "a fixed-length String, given to a member of a class")]
    [DataRow("Dim c As Object ;; Set c = New Box ;; P ValueOf(c, SwapObject(c))", "2|", DisplayName = "a variable declared As Object")]
    public async Task AVariable_AssignedByALaterArgument_IsReadAfterIt(string body, string expected)
        => await AssertInBothEnginesAsync(expected, Later, body);

    // the later argument's change to the variable stays (RD-VBAL §5.3.1.5), and the procedure's own is written over it.
    [TestMethod]
    [DataRow("Dim s As String * 3 ;; s = \"one\" ;; PutText s, SwapText(s) ;; P s", "abc|abc|", DisplayName = "the element assigned")]
    [DataRow("Dim s As String * 3 ;; s = \"one\" ;; PrintText s, SwapText(s) ;; P s", "one|two|", DisplayName = "the element read only")]
    public async Task WhatTheProcedureAssignsToAnElementReadWhereItIsWritten_IsAssignedToTheVariable(string body, string expected)
        => await AssertInBothEnginesAsync(expected, Later, body);

    #endregion
}
