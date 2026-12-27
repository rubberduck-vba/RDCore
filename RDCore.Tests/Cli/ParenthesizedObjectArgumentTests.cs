using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An object in parentheses (<strong>MS-VBAL §5.6.6</strong>) is what its default member returns, read once, whether an object variable or a <c>Variant</c>
/// holds it. The object a <c>Variant</c> expression in parentheses holds is given instead to a member reached through an <c>Object</c>, to a <c>Variant</c>
/// parameter passed by value, and to any <c>Variant</c> parameter when a call returned it. Each row is what MS-VBA does (observed in Excel, 64-bit), but for
/// the ones whose comment says they are not recorded.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §5.6.6 Parenthesized Expressions")]
public sealed class ParenthesizedObjectArgumentTests
{
    // HasDef's default property is a Long, and counts its reads; NoDef has none. Taker notes the type of what it is given.
    private static readonly (string Name, string Source)[] Classes =
    [
        ("HasDef", ClassModule("HasDef", "Option Explicit", "Public Reads As Long",
            "Public Property Get V() As Long", "Attribute V.VB_UserMemId = 0", "    Reads = Reads + 1", "    V = 5", "End Property")),
        ("NoDef", ClassModule("NoDef", "Option Explicit", "Public N As Long")),
        ("ITaker", ClassModule("ITaker", "Option Explicit", "Public Sub Take(ByVal x As Variant)", "End Sub")),
        ("Sheet", ClassModule("Sheet", "Option Explicit", "Public Cell As Object",
            "Public Property Get Range(ByVal address As String) As Object", "    Set Range = Cell", "End Property")),
        ("Taker", ClassModule("Taker", "Option Explicit", "Implements ITaker", "Public Got As String",
            "Private Sub ITaker_Take(ByVal x As Variant)", "    Got = TypeName(x)", "End Sub",
            "Public Property Get PG(ByVal i As Variant) As Variant", "    Got = TypeName(i)", "    PG = 1", "End Property",
            "Public Property Let PI(ByVal i As Variant, ByVal x As Variant)", "    Got = TypeName(i)", "End Property",
            "Public Property Get Item(ByRef i As Variant) As Variant", "Attribute Item.VB_UserMemId = 0", "    Item = 1", "End Property",
            "Public Property Let Item(ByRef i As Variant, ByVal x As Variant)", "Attribute Item.VB_UserMemId = 0", "    Got = TypeName(i)", "End Property",
            "Public Sub PM(ParamArray x() As Variant)", "    Got = TypeName(x(0))", "End Sub",
            "Public Sub L(ByRef x As Variant)", "    Got = TypeName(x)", "    x = 9", "End Sub",
            "Public Sub LV(ByVal x As Variant)", "    Got = TypeName(x)", "End Sub",
            "Public Sub LV2(ByVal x As Variant, ByVal y As Variant)", "    Got = TypeName(x) & \",\" & TypeName(y)", "End Sub",
            "Public Sub PutNine(ByRef x As Variant)", "    Got = x(0)", "    x(0) = 9", "End Sub",
            "Public Sub FirstOf(ByVal x As Variant, ByVal y As Variant)", "    Got = x(0)", "End Sub",
            "Public Sub LO(ByVal x As Object)", "    Got = TypeName(x)", "End Sub",
            "Public Sub LG(ByVal x As Long)", "    Got = TypeName(x) & \" \" & x", "End Sub",
            "Public Function F(ByRef x As Variant) As String", "    Got = TypeName(x)", "    F = Got", "End Function",
            "Public Property Let PL(ByVal x As Variant)", "    Got = TypeName(x)", "End Property",
            "Public Property Set PS(ByVal x As Variant)", "    Got = TypeName(x)", "End Property")),
        ("Keeper", ClassModule("Keeper", "Option Explicit", "Public V As Variant", "Public T As Taker")),
    ];

    // what the statement gave, its error, how often the default property of h was read, and the type of what v holds after it.
    private static async Task AssertInBothEnginesAsync(string held, string statement, string expected)
    {
        var program = StandardModule("Program", "Option Explicit",
            "Private Type TRecord", "    V As Variant", "End Type",
            "Private t As Taker, o As Object, g As Variant",
            "Private Sub P(ByRef x As Variant)", "    t.Got = TypeName(x)", "    x = 9", "End Sub",
            "Private Sub PV(ByVal x As Variant)", "    t.Got = TypeName(x)", "End Sub",
            "Private Sub PA(ParamArray x() As Variant)", "    t.Got = TypeName(x(0))", "End Sub",
            "Private Property Get PI(ByVal i As Variant) As Variant", "    PI = 1", "End Property",
            "Private Property Let PI(ByVal i As Variant, ByVal x As Variant)", "    t.Got = TypeName(i)", "End Property",
            "Private Property Get Map() As Object", "    Set Map = o", "End Property",
            "Private Property Get Kept() As Variant", "    Set Kept = g", "End Property",
            "Private Function Own(ByVal x As Variant) As Variant", "    Set Own = x", "    P (Own)", "End Function",
            "Private Sub Relay(ByRef x As Variant)", "    o.L (x)", "End Sub",
            "Private Function Made(ByVal x As Variant) As Variant", "    Set Made = x", "End Function",
            "Private Function MadeObject(ByVal x As Object) As Object", "    Set MadeObject = x", "End Function",
            "Private Function Idx() As Long", "    Idx = 0", "End Function",
            "Private Function Numbered(ByRef x As Variant) As Long", "    x = 7", "End Function",
            "Private Function Filled(ByRef x As Variant) As Long", "    x(0) = 7", "End Function",
            "Public Sub Main()",
            "    Dim v As Variant, w As Variant, ob As Object, h As HasDef, n As NoDef, k As Keeper, a(0) As Variant, b() As Long",
            "    Dim c As Collection, d As Object, ws As Object, it As ITaker, r As TRecord",
            "    Set c = New Collection",
            "    Set d = New Collection",
            "    Set ws = New Sheet",
            "    Set k = New Keeper",
            "    Set t = New Taker",
            "    Set o = t",
            "    Set it = t",
            "    Set h = New HasDef",
            "    Set n = New NoDef",
            "    w = \"unassigned\"",
            $"    Set v = {held}",
            $"    Set ob = {held}",
            "    d.Add ob, \"a\"",
            "    Set ws.Cell = ob",
            "    On Error Resume Next",
            $"    {statement}",
            "    Debug.Print t.Got & \"|\" & Err.Number & \"|\" & h.Reads & \"|\" & TypeName(v)",
            "End Sub");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, string.Join(" / ", await RunAsync(Classes, program, engine)), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow("h", "P (v)", "Long|0|1|HasDef", DisplayName = "an argument")]
    [DataRow("n", "P (v)", "|438|0|NoDef", DisplayName = "an argument, no default member")]
    [DataRow("Nothing", "P (v)", "|91|0|Nothing", DisplayName = "an argument, Nothing")]
    [DataRow("h", "w = (v): t.Got = TypeName(w)", "Long|0|1|HasDef", DisplayName = "the value of an assignment")]
    [DataRow("n", "w = (v): t.Got = TypeName(w)", "String|438|0|NoDef", DisplayName = "the value of an assignment, no default member")]
    [DataRow("Nothing", "w = (v): t.Got = TypeName(w)", "String|91|0|Nothing", DisplayName = "the value of an assignment, Nothing")]
    [DataRow("h", "t.Got = TypeName((v))", "Long|0|1|HasDef", DisplayName = "TypeName")]
    [DataRow("n", "t.Got = TypeName((v))", "|438|0|NoDef", DisplayName = "TypeName, no default member")]
    [DataRow("Nothing", "t.Got = TypeName((v))", "|91|0|Nothing", DisplayName = "TypeName, Nothing")]
    [DataRow("h", "CallByName o, \"L\", VbMethod, (v)", "Long|0|1|HasDef", DisplayName = "CallByName")]
    [DataRow("n", "CallByName o, \"L\", VbMethod, (v)", "|438|0|NoDef", DisplayName = "CallByName, no default member")]
    [DataRow("Nothing", "CallByName o, \"L\", VbMethod, (v)", "|91|0|Nothing", DisplayName = "CallByName, Nothing")]
    [DataRow("h", "CallByName o, \"L\", VbMethod, (ob)", "Long|0|1|HasDef", DisplayName = "CallByName, an Object variable")]
    public async Task AnObjectInParentheses_IsItsDefaultMembersValue(string held, string statement, string expected)
        => await AssertInBothEnginesAsync(held, statement, expected);

    // what a call returned, assigned: the rule of a Variant variable's object. Excel has it for the Choose of a Range; the others are not recorded.
    [TestMethod]
    [DataRow("h", "w = (Choose(1, v, 2)): t.Got = TypeName(w)", "Long|0|1|HasDef", DisplayName = "Choose")]
    [DataRow("n", "w = (Choose(1, v, 2)): t.Got = TypeName(w)", "String|438|0|NoDef", DisplayName = "Choose, no default member")]
    [DataRow("h", "w = (IIf(True, v, 0)): t.Got = TypeName(w)", "Long|0|1|HasDef", DisplayName = "IIf")]
    [DataRow("n", "w = (IIf(True, v, 0)): t.Got = TypeName(w)", "String|438|0|NoDef", DisplayName = "IIf, no default member")]
    [DataRow("h", "w = (Switch(True, v)): t.Got = TypeName(w)", "Long|0|1|HasDef", DisplayName = "Switch")]
    [DataRow("n", "w = (Switch(True, v)): t.Got = TypeName(w)", "String|438|0|NoDef", DisplayName = "Switch, no default member")]
    [DataRow("h", "w = (CVar(v)): t.Got = TypeName(w)", "Long|0|1|HasDef", DisplayName = "CVar")]
    [DataRow("n", "w = (CVar(v)): t.Got = TypeName(w)", "String|438|0|NoDef", DisplayName = "CVar, no default member")]
    [DataRow("h", "c.Add v: w = (c(1)): t.Got = TypeName(w)", "Long|0|1|HasDef", DisplayName = "an item of a Collection")]
    [DataRow("n", "c.Add v: w = (c(1)): t.Got = TypeName(w)", "String|438|0|NoDef", DisplayName = "an item of a Collection, no default member")]
    [DataRow("h", "Set g = v: w = (Kept): t.Got = TypeName(w)", "Long|0|1|HasDef", DisplayName = "a Property Get As Variant")]
    [DataRow("n", "Set g = v: w = (Kept): t.Got = TypeName(w)", "String|438|0|NoDef", DisplayName = "a Property Get As Variant, no default member")]
    public async Task AnObjectACallReturned_InParentheses_IsItsDefaultMembersValue(string held, string statement, string expected)
        => await AssertInBothEnginesAsync(held, statement, expected);

    [TestMethod]
    [DataRow("h", "o.L (v)", "HasDef|0|0|HasDef", DisplayName = "a ByRef Variant parameter")]
    [DataRow("n", "o.L (v)", "NoDef|0|0|NoDef", DisplayName = "a ByRef Variant parameter, no default member")]
    [DataRow("Nothing", "o.L (v)", "Nothing|0|0|Nothing", DisplayName = "a ByRef Variant parameter, Nothing")]
    [DataRow("h", "o.LV (v)", "HasDef|0|0|HasDef", DisplayName = "a ByVal Variant parameter")]
    [DataRow("n", "o.LV (v)", "NoDef|0|0|NoDef", DisplayName = "a ByVal Variant parameter, no default member")]
    [DataRow("Nothing", "o.LV (v)", "Nothing|0|0|Nothing", DisplayName = "a ByVal Variant parameter, Nothing")]
    [DataRow("h", "o.LO (v)", "HasDef|0|0|HasDef", DisplayName = "an Object parameter")]
    [DataRow("n", "o.LO (v)", "NoDef|0|0|NoDef", DisplayName = "an Object parameter, no default member")]
    [DataRow("h", "o.LG (v)", "Long 5|0|1|HasDef", DisplayName = "a Long parameter")]
    [DataRow("n", "o.LG (v)", "|13|0|NoDef", DisplayName = "a Long parameter, no default member")]
    [DataRow("h", "w = o.F((v))", "HasDef|0|0|HasDef", DisplayName = "a function called in an expression")]
    [DataRow("n", "w = o.F((v))", "NoDef|0|0|NoDef", DisplayName = "a function called in an expression, no default member")]
    [DataRow("h", "w = o.PG((v))", "HasDef|0|0|HasDef", DisplayName = "the index of a property read")]
    [DataRow("n", "w = o.PG((v))", "NoDef|0|0|NoDef", DisplayName = "the index of a property read, no default member")]
    [DataRow("h", "v = 5: o.L (v)", "Integer|0|0|Integer", DisplayName = "a number")]
    [DataRow("h", "v = \"x\": o.L (v)", "String|0|0|String", DisplayName = "a String")]
    [DataRow("h", "v = Null: o.L (v)", "Null|0|0|Null", DisplayName = "Null")]
    [DataRow("h", "ReDim b(1): v = b: o.L (v)", "Long()|0|0|Long()", DisplayName = "an array of Long")]
    [DataRow("h", "o.L ((v))", "HasDef|0|0|HasDef", DisplayName = "two pairs of parentheses")]
    [DataRow("n", "o.L ((v))", "NoDef|0|0|NoDef", DisplayName = "two pairs of parentheses, no default member")]
    [DataRow("h", "o.L x:=(v)", "HasDef|0|0|HasDef", DisplayName = "a named argument")]
    [DataRow("n", "o.L x:=(v)", "NoDef|0|0|NoDef", DisplayName = "a named argument, no default member")]
    [DataRow("h", "Call o.L((v))", "HasDef|0|0|HasDef", DisplayName = "a Call statement")]
    [DataRow("n", "Call o.L((v))", "NoDef|0|0|NoDef", DisplayName = "a Call statement, no default member")]
    [DataRow("h", "Set a(0) = v: o.L (a(0))", "HasDef|0|0|HasDef", DisplayName = "an element of an array")]
    [DataRow("n", "Set a(0) = v: o.L (a(0))", "NoDef|0|0|NoDef", DisplayName = "an element of an array, no default member")]
    [DataRow("h", "Set k.V = v: o.L (k.V)", "HasDef|0|0|HasDef", DisplayName = "a public variable of an object")]
    [DataRow("n", "Set k.V = v: o.L (k.V)", "NoDef|0|0|NoDef", DisplayName = "a public variable of an object, no default member")]
    [DataRow("h", "o.L (Made(v))", "HasDef|0|0|HasDef", DisplayName = "what a function returns")]
    [DataRow("n", "o.L (Made(v))", "NoDef|0|0|NoDef", DisplayName = "what a function returns, no default member")]
    [DataRow("h", "o.PL = (v)", "HasDef|0|0|HasDef", DisplayName = "the value a property is let")]
    [DataRow("n", "o.PL = (v)", "NoDef|0|0|NoDef", DisplayName = "the value a property is let, no default member")]
    [DataRow("h", "Set o.PS = (v)", "HasDef|0|0|HasDef", DisplayName = "the object a property is set to")]
    [DataRow("n", "Set o.PS = (v)", "NoDef|0|0|NoDef", DisplayName = "the object a property is set to, no default member")]
    public async Task AVariantInParentheses_GivenToALateBoundMember_IsTheObjectItHolds(string held, string statement, string expected)
        => await AssertInBothEnginesAsync(held, statement, expected);

    [TestMethod]
    [DataRow("h", "o.L (ob)", "Long|0|1|HasDef", DisplayName = "an Object variable")]
    [DataRow("n", "o.L (ob)", "|438|0|NoDef", DisplayName = "an Object variable, no default member")]
    [DataRow("Nothing", "o.L (ob)", "|91|0|Nothing", DisplayName = "an Object variable, Nothing")]
    [DataRow("h", "o.L (h)", "Long|0|1|HasDef", DisplayName = "a variable of a class")]
    [DataRow("n", "o.L (n)", "|438|0|NoDef", DisplayName = "a variable of a class, no default member")]
    [DataRow("h", "o.LO (ob)", "|13|1|HasDef", DisplayName = "an Object parameter")]
    [DataRow("n", "o.LO (ob)", "|438|0|NoDef", DisplayName = "an Object parameter, no default member")]
    [DataRow("h", "o.LG (ob)", "Long 5|0|1|HasDef", DisplayName = "a Long parameter")]
    [DataRow("n", "o.LG (ob)", "|438|0|NoDef", DisplayName = "a Long parameter, no default member")]
    public async Task AnObjectVariableInParentheses_GivenToALateBoundMember_IsItsDefaultMembersValue(string held, string statement, string expected)
        => await AssertInBothEnginesAsync(held, statement, expected);

    // ws.Range("A1") is an object a late-bound call returned: a class stands in for the worksheet of the Excel program.
    [TestMethod]
    [DataRow("h", "c.Add (v): t.Got = TypeName(c(1))", "Long|0|1|HasDef", DisplayName = "Collection.Add, a Variant variable")]
    [DataRow("h", "c.Add (ob): t.Got = TypeName(c(1))", "Long|0|1|HasDef", DisplayName = "Collection.Add, an Object variable")]
    [DataRow("h", "c.Add (h): t.Got = TypeName(c(1))", "Long|0|1|HasDef", DisplayName = "Collection.Add, a variable of a class")]
    [DataRow("h", "c.Add (d(\"a\")): t.Got = TypeName(c(1))", "HasDef|0|0|HasDef", DisplayName = "Collection.Add, an item of a late-bound object")]
    [DataRow("h", "c.Add (Made(v)): t.Got = TypeName(c(1))", "HasDef|0|0|HasDef", DisplayName = "Collection.Add, what a function As Variant returns")]
    [DataRow("h", "c.Add (MadeObject(ob)): t.Got = TypeName(c(1))", "Long|0|1|HasDef", DisplayName = "Collection.Add, what a function As Object returns")]
    [DataRow("h", "c.Add (ws.Range(\"A1\")): t.Got = TypeName(c(1))", "HasDef|0|0|HasDef", DisplayName = "Collection.Add, what a late-bound member returns")]
    [DataRow("h", "PV (v)", "HasDef|0|0|HasDef", DisplayName = "a ByVal parameter, a Variant variable")]
    [DataRow("h", "PV (d(\"a\"))", "HasDef|0|0|HasDef", DisplayName = "a ByVal parameter, an item of a late-bound object")]
    [DataRow("h", "PV (Made(v))", "HasDef|0|0|HasDef", DisplayName = "a ByVal parameter, what a function As Variant returns")]
    [DataRow("h", "PV (ws.Range(\"A1\"))", "HasDef|0|0|HasDef", DisplayName = "a ByVal parameter, what a late-bound member returns")]
    [DataRow("h", "P (d(\"a\"))", "HasDef|0|0|HasDef", DisplayName = "a ByRef parameter, an item of a late-bound object")]
    [DataRow("h", "t.LV (v)", "HasDef|0|0|HasDef", DisplayName = "a class's ByVal parameter, a Variant variable")]
    [DataRow("h", "t.LV (d(\"a\"))", "HasDef|0|0|HasDef", DisplayName = "a class's ByVal parameter, an item of a late-bound object")]
    [DataRow("h", "t.L (v)", "Long|0|1|HasDef", DisplayName = "a class's ByRef parameter, a Variant variable")]
    [DataRow("n", "t.L (v)", "|438|0|NoDef", DisplayName = "a class's ByRef parameter, a Variant variable, no default member")]
    [DataRow("h", "t.L (ob)", "Long|0|1|HasDef", DisplayName = "a class's ByRef parameter, an Object variable")]
    [DataRow("n", "t.L (ob)", "|438|0|NoDef", DisplayName = "a class's ByRef parameter, an Object variable, no default member")]
    [DataRow("h", "t.L (h)", "Long|0|1|HasDef", DisplayName = "a class's ByRef parameter, a variable of a class")]
    [DataRow("n", "t.L (n)", "|438|0|NoDef", DisplayName = "a class's ByRef parameter, a variable of a class, no default member")]
    [DataRow("n", "c.Add (v): If c.Count > 0 Then t.Got = TypeName(c(1))", "|438|0|NoDef", DisplayName = "Collection.Add, no default member")]
    [DataRow("Nothing", "c.Add (v): If c.Count > 0 Then t.Got = TypeName(c(1))", "|91|0|Nothing", DisplayName = "Collection.Add, Nothing")]
    [DataRow("n", "PV (v)", "NoDef|0|0|NoDef", DisplayName = "a ByVal parameter, no default member")]
    [DataRow("Nothing", "PV (v)", "Nothing|0|0|Nothing", DisplayName = "a ByVal parameter, Nothing")]
    [DataRow("n", "t.LV (v)", "NoDef|0|0|NoDef", DisplayName = "a class's ByVal parameter, no default member")]
    [DataRow("Nothing", "t.LV (v)", "Nothing|0|0|Nothing", DisplayName = "a class's ByVal parameter, Nothing")]
    [DataRow("h", "PV (ob)", "Long|0|1|HasDef", DisplayName = "a ByVal parameter, an Object variable")]
    [DataRow("h", "PV (h)", "Long|0|1|HasDef", DisplayName = "a ByVal parameter, a variable of a class")]
    [DataRow("h", "PV (MadeObject(ob))", "Long|0|1|HasDef", DisplayName = "a ByVal parameter, what a function As Object returns")]
    [DataRow("h", "Set a(0) = v: P (a(0))", "Long|0|1|HasDef", DisplayName = "a ByRef parameter, an element of an array")]
    [DataRow("h", "Set r.V = v: P (r.V)", "Long|0|1|HasDef", DisplayName = "a ByRef parameter, a field of a record")]
    [DataRow("h", "v = Array(h): P (v(0))", "Long|0|1|Variant()", DisplayName = "a ByRef parameter, an element of an array a Variant holds")]
    [DataRow("h", "Set k.V = v: P (k.V)", "HasDef|0|0|HasDef", DisplayName = "a ByRef parameter, a public variable of an object")]
    [DataRow("h", "t.PI((v)) = 1", "HasDef|0|0|HasDef", DisplayName = "the ByVal index of a property let, a Variant variable")]
    [DataRow("h", "t.PI((Made(v))) = 1", "HasDef|0|0|HasDef", DisplayName = "the ByVal index of a property let, what a function As Variant returns")]
    [DataRow("h", "PA (Made(v))", "HasDef|0|0|HasDef", DisplayName = "a ParamArray, what a function As Variant returns")]
    [DataRow("h", "Call Own(v)", "Long|0|1|HasDef", DisplayName = "a ByRef parameter, a function's own name in its body")]
    public async Task AnObjectInParentheses_GivenToAVariantParameterBoundEarly_FollowsTheParameterAndWhatIsEnclosed(string held, string statement, string expected)
        => await AssertInBothEnginesAsync(held, statement, expected);

    // not recorded in Excel: other forms of the calls above.
    [TestMethod]
    [DataRow("Nothing", "t.L (v)", "|91|0|Nothing", DisplayName = "a class's ByRef parameter, Nothing")]
    [DataRow("n", "PA (v)", "|438|0|NoDef", DisplayName = "a ParamArray, a Variant variable, no default member")]
    [DataRow("h", "t.PM (Made(v))", "HasDef|0|0|HasDef", DisplayName = "a class's ParamArray, what a function As Variant returns")]
    [DataRow("n", "c.Add (d(\"a\")): t.Got = TypeName(c(1))", "NoDef|0|0|NoDef", DisplayName = "Collection.Add, an item with no default member")]
    [DataRow("h", "it.Take (v)", "HasDef|0|0|HasDef", DisplayName = "a ByVal parameter of an interface's member")]
    [DataRow("h", "Set k.T = t: k.T.PI((v)) = 1", "HasDef|0|0|HasDef", DisplayName = "the ByVal index of a property let of a public variable's object")]
    [DataRow("h", "Set a(0) = v: t.PI((a(Idx()))) = 1", "HasDef|0|0|HasDef", DisplayName = "the ByVal index of a property let, an element whose index calls")]
    [DataRow("h", "PI((v)) = 1", "HasDef|0|0|HasDef", DisplayName = "the ByVal index of a property let of a module, by its bare name")]
    public async Task AnObjectInParentheses_GivenToAVariantParameterBoundEarly_IsGivenOrReadWhateverItIs(string held, string statement, string expected)
        => await AssertInBothEnginesAsync(held, statement, expected);

    // the element the member reads, then the caller's after the call: the member is given a copy of the array (MS-VBAL §5.6.6), made when the argument is
    // evaluated. Not recorded in Excel.
    [TestMethod]
    [DataRow("h", "ReDim b(1): b(0) = 1: o.PutNine (b): t.Got = t.Got & b(0)", "11|0|0|HasDef", DisplayName = "an array variable")]
    [DataRow("h", "v = Array(1, 2): o.PutNine (v): t.Got = t.Got & v(0)", "11|0|0|Variant()", DisplayName = "a Variant that holds an array")]
    [DataRow("h", "v = Array(1, 2): o.FirstOf (v), Filled(v): t.Got = t.Got & v(0)", "17|0|0|Variant()", DisplayName = "an argument after it writes an element")]
    public async Task AnArrayInParentheses_GivenToALateBoundMember_IsACopy(string held, string statement, string expected)
        => await AssertInBothEnginesAsync(held, statement, expected);

    // an array in parentheses is an array of the same element type, whatever it is given to (MS-VBAL §5.6.6). Not recorded in Excel.
    [TestMethod]
    [DataRow("h", "ReDim b(1): P (b)", "Long()|0|0|HasDef", DisplayName = "a Long()")]
    [DataRow("h", "ReDim b(1): v = b: P (v)", "Long()|0|0|Long()", DisplayName = "a Variant that holds a Long()")]
    [DataRow("h", "Dim y(1) As Byte: P (y)", "Byte()|0|0|HasDef", DisplayName = "a fixed-size Byte()")]
    [DataRow("h", "ReDim b(1): w = (b): t.Got = TypeName(w)", "Long()|0|0|HasDef", DisplayName = "the value of an assignment")]
    [DataRow("h", "ReDim b(1): b(0) = 1: t.PutNine (b): t.Got = t.Got & b(0)", "11|0|0|HasDef", DisplayName = "a member that writes an element")]
    public async Task AnArrayInParentheses_KeepsItsElementType(string held, string statement, string expected)
        => await AssertInBothEnginesAsync(held, statement, expected);

    // not recorded in Excel: what the declared type of the expression, and the order the arguments of a late-bound call are evaluated in, make of each.
    [TestMethod]
    [DataRow("h", "With o: .L (v): End With", "HasDef|0|0|HasDef", DisplayName = "a member of the object of a With block")]
    [DataRow("n", "With o: .L (v): End With", "NoDef|0|0|NoDef", DisplayName = "a member of the object of a With block, no default member")]
    [DataRow("n", "Set v = New NoDef: o.LV2 (v), Numbered(v)", "NoDef,Long|0|0|Integer", DisplayName = "an argument after it assigns the variable")]
    [DataRow("h", "Relay ob", "HasDef|0|0|HasDef", DisplayName = "a ByRef Variant parameter given an Object variable")]
    [DataRow("h", "o.L (MadeObject(ob))", "Long|0|1|HasDef", DisplayName = "what a function As Object returns")]
    [DataRow("h", "o((v)) = Idx()", "HasDef|0|0|HasDef", DisplayName = "the index of the default member of an Object, the value a call")]
    [DataRow("h", "o((v)) = 1", "HasDef|0|0|HasDef", DisplayName = "the index of the default member of an Object")]
    [DataRow("h", "Map((v)) = Idx()", "HasDef|0|0|HasDef", DisplayName = "the index of the default member of what a property with no parameter returns")]
    [DataRow("h", "v = Array(0, 0, 0, 0, 0, 0): v((h)) = Idx(): t.Got = TypeName(v(5))", "Long|0|1|Variant()",
        DisplayName = "a subscript of an array a Variant holds")]
    [DataRow("n", "Set o = Nothing: o.L (v)", "|91|0|NoDef", DisplayName = "the object the member is called on is Nothing")]
    public async Task AnObjectInParentheses_GivenToAMember_FollowsTheDeclaredTypeOfWhatIsEnclosed(string held, string statement, string expected)
        => await AssertInBothEnginesAsync(held, statement, expected);

    // what §5.6.6 says of an operand, and what §5.6.9.5 says of a Variant compared with a String. The comparison is not recorded in Excel; the one operand
    // that is, (v) + 1, gave a Double, 0, with one read: why is not measured.
    [TestMethod]
    [DataRow("h", "w = (v) + 1: t.Got = TypeName(w)", "Long|0|1|HasDef", DisplayName = "an operand")]
    [DataRow("h", "t.Got = ((v) = \"5.0\")", "False|0|1|HasDef", DisplayName = "compared with a String, as text")]
    public async Task AVariantInParentheses_HoldingAnObject_IsAVariantOperand(string held, string statement, string expected)
        => await AssertInBothEnginesAsync(held, statement, expected);
}
