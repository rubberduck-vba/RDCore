using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>CallByName</c> (<strong>MS-VBAL §6.1.2.8.1.1</strong>) calls a member of an object by its name, late-bound: the member is found on the default interface of the
/// object's class, and invoked as a call written in source invokes it.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.8.1.1 CallByName")]
public sealed class CallByNameTests
{
    private static readonly (string Name, string Source)[] Calculator =
    [
        ("Calculator", ClassModule("Calculator",
            "Option Explicit",
            "Public Total As Long",
            "Private mName As String",
            "Private mFriend As Object",
            "Public Function Add(ByVal a As Long, ByVal b As Long) As Long",
            "    Add = a + b",
            "End Function",
            "Public Function Greet(Optional ByVal who As String) As String",
            "    Greet = \"Hello \" & who",
            "End Function",
            "Public Sub Accumulate(ByVal amount As Long)",
            "    Total = Total + amount",
            "End Sub",
            "Public Property Get Name() As String",
            "    Name = mName",
            "End Property",
            "Public Property Let Name(ByVal value As String)",
            "    mName = value",
            "End Property",
            "Public Property Get Buddy() As Object",
            "    Set Buddy = mFriend",
            "End Property",
            "Public Property Set Buddy(ByVal value As Object)",
            "    Set mFriend = value",
            "End Property")),
    ];

    private static Task<string[]> Run(params string[] lines)
        => RunAsync(Calculator, $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim c As Calculator\r\nSet c = New Calculator\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n");

    [TestMethod]
    public async Task AFunction_IsCalledAsAMethod_WithItsArgumentsCoercedToItsParameters()
        => CollectionAssert.AreEqual(new[] { "5", "42" }, await Run(
            "Debug.Print CallByName(c, \"Add\", VbMethod, 2, 3)",
            "Debug.Print CallByName(c, \"add\", VbMethod, \"40\", 2)"));

    [TestMethod]
    public async Task ASub_IsCalledAsAMethod_ForWhatItDoes()
        => CollectionAssert.AreEqual(new[] { "10" }, await Run(
            "CallByName c, \"Accumulate\", VbMethod, 4",
            "CallByName c, \"Accumulate\", VbMethod, 6",
            "Debug.Print c.Total"));

    [TestMethod]
    public async Task AProperty_IsLetAndGot_ByName()
        => CollectionAssert.AreEqual(new[] { "Duck", "Duck" }, await Run(
            "CallByName c, \"Name\", VbLet, \"Duck\"",
            "Debug.Print CallByName(c, \"Name\", VbGet)",
            "Debug.Print c.Name"));

    // the value assigned is the last argument, and the property's last parameter, whatever Optional index parameters come before it - Microsoft Forms' List(Optional
    // pvargIndex, Optional pvargColumn), which MVVM's bindings assign by name.
    [TestMethod]
    [DataRow("CallByName t, \"Item\", VbLet, \"v\"", "7 v", DisplayName = "the index omitted")]
    [DataRow("CallByName t, \"Item\", VbLet, 2, \"w\"", "2 w", DisplayName = "the index given")]
    [DataRow("Set o = New Collection: CallByName t, \"Thing\", VbSet, o", "7 Collection", DisplayName = "Set, the index omitted")]
    public async Task APropertyWithAnOptionalIndex_IsAssignedTheLastArgument_ByName(string call, string printed)
        => CollectionAssert.AreEqual(new[] { printed }, await RunAsync(
            [("Table", ClassModule("Table", "Option Explicit",
                "Public Property Let Item(Optional ByVal Index As Long = 7, ByVal RHS As Variant)", "    Debug.Print Index & \" \" & RHS", "End Property",
                "Public Property Set Thing(Optional ByVal Index As Long = 7, ByVal RHS As Object)", "    Debug.Print Index & \" \" & TypeName(RHS)", "End Property"))],
            $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim t As New Table\r\nDim o As Object\r\n{call}\r\nEnd Sub\r\n"));

    [TestMethod]
    public async Task AnObjectProperty_IsSet_ByName()
        => CollectionAssert.AreEqual(new[] { "set", "True" }, await Run(
            "Dim other As Calculator",
            "Set other = New Calculator",
            "CallByName c, \"Buddy\", VbSet, other",
            "Debug.Print \"set\"",
            "Dim same As Boolean",
            "same = (c.Buddy Is other)",
            "Debug.Print same"));

    [TestMethod]
    public async Task APublicVariable_IsGot_ByName()
        => CollectionAssert.AreEqual(new[] { "7" }, await Run(
            "c.Total = 7",
            "Debug.Print CallByName(c, \"Total\", VbGet)"));

    [TestMethod]
    public async Task AnOmittedOptionalArgument_ThatDeclaresNoDefault_IsItsTypesDefault()
        => CollectionAssert.AreEqual(new[] { "Hello", "Hello you" }, await Run(
            "Debug.Print CallByName(c, \"Greet\", VbMethod)",
            "Debug.Print CallByName(c, \"Greet\", VbMethod, \"you\")"));

    [TestMethod]
    public async Task AnObject_PassedToAParamArray_IsTheObject_NotItsDefaultValue()
        => CollectionAssert.AreEqual(new[] { "9" }, await RunAsync(Calculator,
            "Attribute VB_Name = \"Program\"\r\n" +
            "Private Function First(ParamArray items() As Variant) As Long\r\nDim item As Calculator\r\nSet item = items(0)\r\nFirst = item.Total\r\nEnd Function\r\n" +
            "Public Sub Main()\r\nDim c As Calculator\r\nSet c = New Calculator\r\nc.Total = 9\r\nDebug.Print First(c)\r\nEnd Sub\r\n"));

    private static async Task<string> FailsWith(params string[] lines)
    {
        string? error = null;
        await InspectAsync(Calculator,
            $"Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim c As Calculator\r\nSet c = New Calculator\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n",
            (_, result, _) =>
            {
                Assert.AreEqual(RDCore.SDK.Platform.Protocol.ExecutionOutcome.RuntimeError, result.Outcome, result.ErrorMessage);
                error = result.ErrorCode;
                return Task.CompletedTask;
            });
        return error!;
    }

    [TestMethod]
    public async Task AMemberTheObjectDoesNotHave_IsError438()
        => StringAssert.Contains(await FailsWith("Debug.Print CallByName(c, \"Subtract\", VbMethod, 1, 2)"), "438");

    // MS-VBA, observed in Excel.
    [TestMethod]
    public async Task AFunction_CalledAsAProperty_IsError450()
        => StringAssert.Contains(await FailsWith("CallByName c, \"Add\", VbLet, 1"), "450");

    // MS-VBA, observed in Excel, where a call written in source on Nothing is 91.
    [TestMethod]
    public async Task Nothing_IsError5()
        => Assert.AreEqual("VBR00005", await FailsWith("Set c = Nothing", "Debug.Print CallByName(c, \"Add\", VbMethod, 1, 2)"));

    [TestMethod]
    public async Task TooManyArguments_IsError450()
        => StringAssert.Contains(await FailsWith("Debug.Print CallByName(c, \"Add\", VbMethod, 1, 2, 3)"), "450");

    [TestMethod]
    public async Task AMissingArgument_IsError449()
        => StringAssert.Contains(await FailsWith("Debug.Print CallByName(c, \"Add\", VbMethod, 1)"), "449");

    #region what MS-VBA does, recorded in Excel (oracle\s40 B01-B34)

    private static readonly (string Name, string Source)[] Classes =
    [
        ("Point", ClassModule("Point", "Public X As Long", "Public Inner As Point")),
        ("Opt", ClassModule("Opt",
            "Public Items As Collection",
            "Public Tag As Variant",
            "Public Function F(Optional ByVal n As Long = 7) As Long", "    F = n", "End Function",
            "Public Function G(Optional v As Variant) As Boolean", "    G = IsMissing(v)", "End Function",
            "Public Function K(Optional ByVal d As Double = 2.5, Optional ByVal t As String = \"x\") As String", "    K = d & t", "End Function",
            "Public Function M(ByVal a As Long, Optional ByVal b As Long = 10) As Long", "    M = a + b", "End Function",
            "Public Function V(Optional ByVal x As Variant = 3) As Variant", "    V = x", "End Function")),
    ];

    // runs the statements with `pt` a new Point and `o` a new Opt, an error resumed and printed.
    private static Task<string[]> Probe(params string[] lines)
        => RunAsync(Classes, string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Public Sub Main()",
            "    Dim pt As New Point, o As New Opt",
            "    On Error Resume Next",
            "    " + string.Join("\r\n    ", lines),
            "End Sub",
            string.Empty));

    [TestMethod]
    [DataRow("CallByName pt, \"X\", VbLet, 5", "Debug.Print pt.X", "5")]
    [DataRow("CallByName pt, \"X\", VbLet, \"12\"", "Debug.Print pt.X", "12")]
    [DataRow("CallByName o, \"Tag\", VbLet, \"t\"", "Debug.Print o.Tag", "t")]
    [DataRow("Dim q As New Point: q.X = 9: CallByName pt, \"Inner\", VbSet, q", "Debug.Print pt.Inner.X", "9")]
    [DataRow("CallByName o, \"Items\", VbSet, New Collection", "Debug.Print TypeName(o.Items)", "Collection")]
    [DataRow("CallByName o, \"Tag\", VbSet, New Collection", "Debug.Print TypeName(o.Tag)", "Collection")]
    public async Task APublicVariable_IsAssigned_ByName(string assign, string print, string expected)
        => CollectionAssert.AreEqual(new[] { expected }, await Probe(assign, print));

    [TestMethod]
    [DataRow("CallByName pt, \"X\", VbLet", "446", DisplayName = "no value")]
    [DataRow("CallByName pt, \"X\", VbLet, 1, 2", "451", DisplayName = "two values")]
    [DataRow("CallByName pt, \"X\", VbLet, \"abc\"", "13", DisplayName = "a value of no type the variable can hold")]
    [DataRow("CallByName pt, \"X\", VbSet, New Point", "451", DisplayName = "a Set into a variable that holds no object")]
    [DataRow("CallByName pt, \"X\", VbSet, 1", "451", DisplayName = "a Set of what is no object into a variable that holds no object")]
    [DataRow("CallByName o, \"Items\", VbSet, 5", "13", DisplayName = "a Set of what is no object")]
    [DataRow("CallByName pt, \"Inner\", VbSet, New Collection", "13", DisplayName = "a Set of an object of another class")]
    [DataRow("CallByName pt, \"Inner\", VbLet, 1", "91", DisplayName = "a Let into a variable of an object that is Nothing")]
    [DataRow("Set pt.Inner = New Point: CallByName pt, \"Inner\", VbLet, 1", "438", DisplayName = "a Let into a variable of an object with no default member")]
    [DataRow("CallByName o, \"Tag\", VbLet, New Collection", "450", DisplayName = "a Let of an object whose default member takes arguments")]
    [DataRow("CallByName pt, \"X\", VbMethod", "438", DisplayName = "a variable called as a method")]
    [DataRow("Debug.Print CallByName(o, \"F\", VbGet)", "450", DisplayName = "a function got as a property")]
    [DataRow("Debug.Print CallByName(o, \"M\", VbGet, 1)", "450", DisplayName = "a function got as a property, with an argument")]
    public async Task AnAssignmentOrACallOfTheWrongKind_IsTheErrorMSVBARaises(string statement, string expected)
        => CollectionAssert.AreEqual(new[] { expected }, await Probe(statement, "Debug.Print Err.Number"));

    [TestMethod]
    [DataRow("Debug.Print CallByName(o, \"F\", VbMethod)", "7", DisplayName = "a declared default")]
    [DataRow("Debug.Print CallByName(o, \"G\", VbMethod)", "True", DisplayName = "a Variant that declares none is Missing")]
    [DataRow("Debug.Print CallByName(o, \"K\", VbMethod)", "2.5x", DisplayName = "two declared defaults")]
    [DataRow("Debug.Print CallByName(o, \"K\", VbMethod, 1)", "1x", DisplayName = "the first given, the second its default")]
    [DataRow("Debug.Print CallByName(o, \"M\", VbMethod, 1)", "11", DisplayName = "a required argument and a declared default")]
    [DataRow("Debug.Print CallByName(o, \"V\", VbMethod)", "3", DisplayName = "a Variant's declared default")]
    public async Task AnOmittedOptionalArgument_IsWhatACallWrittenInSourceGivesIt(string statement, string expected)
        => CollectionAssert.AreEqual(new[] { expected }, await Probe(statement));

    #endregion

    #region the wrong accessor, and a public variable of an object (MS-VBA, observed in Excel: callbyname-class-check C169-C252, V001-V252)

    private static readonly (string Name, string Source)[] Accessors =
    [
        ("Widget", ClassModule("Widget", "Option Explicit", "Public X As Long")),
        ("Valued", ClassModule("Valued", "Option Explicit",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Trail = Trail & \"get \"", "    Value = 42", "End Property")),
        ("Holder", ClassModule("Holder", "Option Explicit",
            "Public VO As Object",
            "Public VW As Widget",
            "Public Property Set S(ByVal v As Widget)", "    Trail = Trail & \"set \"", "End Property",
            "Public Property Let L(ByVal v As Widget)", "    Trail = Trail & \"let \"", "End Property",
            "Public Property Get HiddenLet() As Long", "    Trail = Trail & \"get\"", "End Property",
            "Private Property Let HiddenLet(ByVal v As Long)", "    Trail = Trail & \"let\" & v", "End Property",
            "Public Property Get HiddenSet() As Object", "    Trail = Trail & \"get\"", "End Property",
            "Private Property Set HiddenSet(ByVal v As Object)", "    Trail = Trail & \"set\"", "End Property",
            "Private Property Get HiddenGet() As Long", "    Trail = Trail & \"get\"", "End Property",
            "Public Property Let HiddenGet(ByVal v As Long)", "    Trail = Trail & \"let\" & v", "End Property",
            "Private Property Get Hidden() As Long", "    Trail = Trail & \"get\"", "End Property",
            "Private Property Let Hidden(ByVal v As Long)", "    Trail = Trail & \"let\" & v", "End Property",
            "Public Property Get GL() As Long", "    Trail = Trail & \"get \"", "End Property",
            "Public Property Get GV() As Variant", "    Trail = Trail & \"get \"", "    GV = 5", "End Property",
            "Public Property Get GA() As Long", "    Trail = Trail & \"get \"", "End Property",
            "Public Property Let GA(ByVal v As Long)", "    Trail = Trail & \"let \"", "End Property",

            "Public Property Get GH() As Object", "    Set GH = VO", "End Property",
            "Public Property Get GS() As Object", "    Set GS = New Selfish", "End Property",
            "Public Function F() As Long", "    Trail = Trail & \"fun \"", "End Function",
            "Public Sub TakeW(ByVal v As Widget)", "    Trail = TypeName(v)", "End Sub",
            "Public Sub TakeO(ByVal v As Object)", "    Trail = TypeName(v)", "End Sub",
            "Public Sub RefW(v As Widget)", "    Trail = TypeName(v)", "End Sub",
            "Public Sub Skip(Optional x As Object, Optional n As Long)", "    Trail = TypeName(x) & \" \" & n", "End Sub",
            "Public Sub P()", "    Trail = Trail & \"sub \"", "End Sub")),
        ("Cell", ClassModule("Cell", "Option Explicit", "Private mValue As Long",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = mValue", "End Property",
            "Public Property Let Value(ByVal v As Long)", "    mValue = v", "End Property")),
        ("Sealed", ClassModule("Sealed", "Option Explicit",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Trail = Trail & \"get\"", "End Property",
            "Private Property Let Value(ByVal v As Long)", "    Trail = Trail & \"let\" & v", "End Property")),
        ("Selfish", ClassModule("Selfish", "Option Explicit",
            "Public Property Get Value() As Object", "Attribute Value.VB_UserMemId = 0", "    Set Value = Me", "End Property")),
    ];

    // runs the statement with h a Holder whose VO holds an object of the class `holds` and whose VW holds a Widget, then prints the error and what ran.
    private static async Task AssertInBothEngines(string holds, string statement, string expected)
    {
        var program = string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            "Public Trail As String",
            "Public Sub Main()",
            "    Dim h As New Holder",
            $"    Set h.VO = New {holds}: Set h.VW = New Widget",
            "    On Error Resume Next",
            $"    {statement}",
            "    Debug.Print Err.Number & \"|\" & Trail",
            "End Sub",
            string.Empty);

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var told = string.Join(" | ", await RunAsync(Accessors, program, engine));
            Assert.AreEqual(expected, told, engine.ToString());
        }
    }

    [TestMethod]
    [DataRow("CallByName h, \"S\", VbLet, New Widget", "450|", DisplayName = "VbLet of a Set-only property, an object")]
    [DataRow("CallByName h, \"S\", VbLet, 5", "450|", DisplayName = "VbLet of a Set-only property, a number")]
    [DataRow("CallByName h, \"S\", VbLet, Nothing", "450|", DisplayName = "VbLet of a Set-only property, Nothing")]
    [DataRow("CallByName h, \"L\", VbSet, New Widget", "450|", DisplayName = "VbSet of a Let-only property, an object")]
    [DataRow("CallByName h, \"L\", VbSet, 5", "450|", DisplayName = "VbSet of a Let-only property, a number")]
    [DataRow("CallByName h, \"L\", VbSet, Nothing", "450|", DisplayName = "VbSet of a Let-only property, Nothing")]
    [DataRow("CallByName h, \"Missing\", VbLet, 5", "438|", DisplayName = "control: a name that is no member")]
    public Task AnAssignmentByNameThroughTheWrongAccessor_IsError450AndRunsNoAccessor(string statement, string expected)
        => AssertInBothEngines("Widget", statement, expected);

    [TestMethod]
    [DataRow("Widget", "CallByName h, \"VO\", VbLet, Nothing", "91|", DisplayName = "holds no default member, Nothing")]
    [DataRow("Widget", "CallByName h, \"VW\", VbLet, Nothing", "91|", DisplayName = "a variable of a class, Nothing")]
    [DataRow("Widget", "CallByName h, \"VO\", VbLet, 5", "438|", DisplayName = "control: holds no default member, a number")]
    [DataRow("Valued", "CallByName h, \"VO\", VbLet, Nothing", "91|", DisplayName = "holds a read-only default, Nothing")]
    [DataRow("Valued", "CallByName h, \"VO\", VbLet, New Widget", "438|", DisplayName = "control: holds a read-only default, an object with none")]
    public Task ALetByNameOfAPublicVariableOfAnObject_IsTheErrorOfItsValue_AndRunsNoAccessor(string holds, string statement, string expected)
        => AssertInBothEngines(holds, statement, expected);

    // what a parameter of a class or Object takes: an object of its class, Nothing, and Empty for Nothing unless a variable holds it. Anything else is a type
    // mismatch, and the member is not called (MS-VBA, observed in Excel).
    [TestMethod]
    [DataRow("CallByName h, \"TakeW\", VbMethod, New Widget", "0|Widget", DisplayName = "control: an object of the class")]
    [DataRow("CallByName h, \"TakeW\", VbMethod, Nothing", "0|Nothing", DisplayName = "control: Nothing")]
    [DataRow("CallByName h, \"TakeW\", VbMethod, Empty", "0|Nothing", DisplayName = "class parameter, Empty")]
    [DataRow("Dim v As Variant: CallByName h, \"TakeW\", VbMethod, v", "13|", DisplayName = "class parameter, a Variant that holds Empty")]
    [DataRow("CallByName h, \"TakeW\", VbMethod, Null", "13|", DisplayName = "class parameter, Null")]
    [DataRow("CallByName h, \"TakeW\", VbMethod, 5", "13|", DisplayName = "class parameter, a number")]
    [DataRow("CallByName h, \"TakeW\", VbMethod, New Valued", "13|", DisplayName = "class parameter, an object of another class")]
    [DataRow("CallByName h, \"TakeO\", VbMethod, New Valued", "0|Valued", DisplayName = "Object parameter, an object of any class")]
    [DataRow("CallByName h, \"TakeO\", VbMethod, Empty", "0|Nothing", DisplayName = "Object parameter, Empty")]
    [DataRow("CallByName h, \"TakeO\", VbMethod, \"x\"", "13|", DisplayName = "Object parameter, a String")]
    [DataRow("Dim v As Object: Set v = New Widget: CallByName h, \"RefW\", VbMethod, v", "0|Widget",
        DisplayName = "ByRef class parameter, an Object variable that holds one")]
    [DataRow("Dim v As Object: Set v = New Valued: CallByName h, \"RefW\", VbMethod, v", "13|",
        DisplayName = "ByRef class parameter, an Object variable that holds another class")]
    [DataRow("Dim v As New Valued: CallByName h, \"RefW\", VbMethod, v", "13|", DisplayName = "ByRef class parameter, a variable of another class")]
    [DataRow("CallByName h, \"L\", VbLet, Empty", "0|let", DisplayName = "the value of a Property Let, Empty")]
    [DataRow("CallByName h, \"L\", VbLet, Null", "13|", DisplayName = "the value of a Property Let, Null")]
    public Task AnObjectParameter_CalledByName_TakesAnObjectOfItsClass_NothingAndEmpty(string statement, string expected)
        => AssertInBothEngines("Widget", statement, expected);

    // a VbSet of a public variable takes what a parameter does (MS-VBA, observed in Excel). Each variable holds an object before.
    [TestMethod]
    [DataRow("CallByName h, \"VO\", VbSet, Empty: Trail = h.VO Is Nothing", "0|True", DisplayName = "an Object variable, Empty")]
    [DataRow("CallByName h, \"VW\", VbSet, Empty: Trail = h.VW Is Nothing", "0|True", DisplayName = "a variable of a class, Empty")]
    [DataRow("Dim v As Variant: CallByName h, \"VO\", VbSet, v: Trail = h.VO Is Nothing", "13|False",
        DisplayName = "an Object variable, a Variant that holds Empty")]
    [DataRow("CallByName h, \"VO\", VbSet, Null: Trail = h.VO Is Nothing", "13|False", DisplayName = "an Object variable, Null")]
    public Task ASetByNameOfAPublicVariable_TakesEmptyForNothing(string statement, string expected)
        => AssertInBothEngines("Widget", statement, expected);

    // MS-VBA, observed in Excel.
    [TestMethod]
    public Task AnOptionalObjectArgument_SkippedBeforeAnother_IsNothing()
        => AssertInBothEngines("Widget", "CallByName h, \"Skip\", VbMethod, , 4", "0|Nothing 4");


    // observed in Excel: a missing kind is 450, a Let of a property with a Get and no Let goes through what the Get returns, and call types 3 and 0.
    [TestMethod]
    [DataRow("CallByName h, \"GL\", VbSet, New Widget", "450|", DisplayName = "VbSet of a Get-only property")]
    [DataRow("CallByName h, \"GA\", VbSet, New Widget", "450|", DisplayName = "VbSet of a property with a Get and a Let")]
    [DataRow("CallByName h, \"L\", VbGet", "450|", DisplayName = "VbGet of a Let-only property")]
    [DataRow("CallByName h, \"L\", VbMethod", "450|", DisplayName = "VbMethod of a Let-only property")]
    [DataRow("CallByName h, \"GL\", VbMethod", "450|", DisplayName = "VbMethod of a Get-only property")]
    [DataRow("CallByName h, \"GL\", VbLet, 5", "451|get", DisplayName = "VbLet of a Get-only property As Long")]
    [DataRow("CallByName h, \"GV\", VbLet, 5", "451|get", DisplayName = "VbLet of a Get-only Variant holding a number")]
    [DataRow("CallByName h, \"F\", VbMethod Or VbGet", "0|fun", DisplayName = "a Function, as a method or a get")]
    [DataRow("CallByName h, \"GL\", VbMethod Or VbGet", "0|get", DisplayName = "a Property Get, as a method or a get")]
    [DataRow("CallByName h, \"F\", 0", "438|", DisplayName = "no call type, of a Function")]
    [DataRow("CallByName h, \"P\", VbMethod", "0|sub", DisplayName = "control: a Sub as a method")]
    [DataRow("Dim c As New Collection: Trail = CallByName(c, \"Count\", VbMethod)", "0|0", DisplayName = "control: a library's Count as a method")]
    public Task ACallByNameOfAKindTheMemberLacks_IsTheErrorMSVBARaises(string statement, string expected)
        => AssertInBothEngines("Widget", statement, expected);

    // RD-VBAL §5.3.1.1: CallByName runs the accessor of its call type of a property that has a Public one, a Private one too, whatever the variable of the
    // object is declared as (MS-VBA, observed in Excel). The object a public variable holds, assigned through its default member, is inferred.
    [TestMethod]
    [DataRow("CallByName h, \"HiddenLet\", VbLet, 5", "0|let5", DisplayName = "VbLet of a Private Let")]
    [DataRow("CallByName h, \"HiddenSet\", VbSet, New Widget", "0|set", DisplayName = "VbSet of a Private Set")]
    [DataRow("CallByName h, \"HiddenGet\", VbGet", "0|get", DisplayName = "VbGet of a Private Get")]
    [DataRow("CallByName h, \"VO\", VbLet, 5", "0|let5", DisplayName = "VbLet of a variable that holds an object whose default Let is Private")]
    [DataRow("CallByName h, \"Hidden\", VbLet, 5", "438|", DisplayName = "control: every accessor is Private")]
    public Task CallByName_RunsThePrivateAccessorOfAPropertyWithAPublicOne(string statement, string expected)
        => AssertInBothEngines("Sealed", statement, expected);

    // a default member that returns its own object is a Let without end, which MS-VBA was not asked about: it ends as RD-VBA ends a default member that never
    // gives a value. What a Get returns otherwise is LateBoundAssignmentRowsTests'.
    [TestMethod]
    public Task ALetByNameThroughADefaultMemberThatReturnsItself_IsOutOfStackSpace()
        => AssertInBothEngines("Widget", "CallByName h, \"GS\", VbLet, 5", "28|");

    // RD-VBA's answer, as MS-VBAL §5.4.3.8 has a Let of an object: MS-VBA was not asked what the object returned is let. How often the Get runs is not
    // pinned.
    [TestMethod]
    public Task ALetByNameThroughAPropertyGet_AssignsTheDefaultMemberOfWhatItReturns()
        => AssertInBothEngines("Cell", "CallByName h, \"GH\", VbLet, 5: Trail = h.VO.Value", "0|5");

    #endregion

    #region the arguments bound as a call written in source binds them (MS-VBAL §5.3.1.11)

    private static readonly (string Name, string Source)[] Bags =
    [
        ("Bag", ClassModule("Bag", "Option Explicit",
            "Public Function Count(ByVal Label As String, ParamArray Items() As Variant) As String",
            "    Count = Label & (UBound(Items) - LBound(Items) + 1) & \":\"", "    Dim Item As Variant",
            "    For Each Item In Items", "        Count = Count & Item", "    Next", "End Function",
            "Public Function Small(Optional ByVal B As Byte = 300) As Long", "    Small = B", "End Function",
            "Public Function Twice(ByVal N As Long) As Long", "    Twice = N * 2", "End Function")),
        ("Num", ClassModule("Num", "Option Explicit",
            "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = 21", "End Property")),
    ];

    // runs the statements with `g` a new Bag and `n` a new Num, an error resumed, then prints the error.
    private static Task<string[]> ProbeBag(params string[] lines)
        => RunAsync(Bags, string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Public Sub Main()",
            "    Dim g As New Bag, n As Num",
            "    Set n = New Num",
            "    On Error Resume Next",
            "    " + string.Join("\r\n    ", lines),
            "    Debug.Print \"e\" & Err.Number",
            "End Sub",
            string.Empty));

    // MS-VBAL §5.3.1.11: a ParamArray collects the arguments after the parameters before it, none included.
    [TestMethod]
    [DataRow("Debug.Print CallByName(g, \"Count\", VbMethod, \"n\")", "n0:", DisplayName = "none")]
    [DataRow("Debug.Print CallByName(g, \"Count\", VbMethod, \"n\", 5)", "n1:5", DisplayName = "one")]
    [DataRow("Debug.Print CallByName(g, \"Count\", VbMethod, \"n\", 1, 2, 3)", "n3:123", DisplayName = "three")]
    public async Task AParamArray_CollectsTheArgumentsAfterTheOtherParameters(string statement, string expected)
        => CollectionAssert.AreEqual(new[] { expected, "e0" }, await ProbeBag(statement));

    // MS-VBAL §5.3.1.11: an omitted argument's parameter is let-assigned its declared default, which overflows a Byte, as a call written in source has it.
    [TestMethod]
    public async Task AnOmittedArgument_WhoseDefaultOverflowsItsParameter_IsAnOverflow()
        => CollectionAssert.AreEqual(new[] { "e6" }, await ProbeBag("Debug.Print CallByName(g, \"Small\", VbMethod)"));

    // MS-VBAL §5.5.1.2.13: an object passed to a Long parameter is let-coerced to it, through the object's default member.
    [TestMethod]
    public async Task AnObject_PassedToAParameterOfAValueType_IsItsDefaultMembersValue()
    {
        var output = await ProbeBag("Debug.Print CallByName(g, \"Twice\", VbMethod, n)");

        CollectionAssert.AreEqual(new[] { "42", "e0" }, output, string.Join(" | ", output));
    }

    #endregion

    #region a user ParamArray procedure is given the arguments as the call written in source gives them (MS-VBAL §5.3.1.11)

    private static readonly (string Name, string Source)[] Spreads =
    [
        ("Spread", ClassModule("Spread", "Option Explicit",
            "Public Function ViaParamArray(ParamArray a()) As String",
            "    Dim i As Long", "    ViaParamArray = UBound(a) - LBound(a) + 1 & \":\"",
            "    For i = LBound(a) To UBound(a)",
            "        If IsObject(a(i)) Then ViaParamArray = ViaParamArray & a(i).Value Else ViaParamArray = ViaParamArray & a(i)",
            "    Next", "End Function")),
        ("Cell", ClassModule("Cell", "Option Explicit", "Public Value As Long")),
    ];

    // each row prints the call written in source, then the same through CallByName: the two print the same.
    [TestMethod]
    [DataRow("n", DisplayName = "an object")]
    [DataRow("2, 3", DisplayName = "two plain values")]
    [DataRow("", DisplayName = "none")]
    public async Task ACallByNameToAUserParamArray_IsGivenItsArguments_AsTheCallInSourceGivesThem(string arguments)
    {
        var separator = arguments.Length == 0 ? string.Empty : ", ";
        var output = await RunAsync(Spreads, string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Public Sub Main()",
            "    Dim g As New Spread, n As New Cell",
            "    n.Value = 7",
            $"    Debug.Print g.ViaParamArray({arguments})",
            $"    Debug.Print CallByName(g, \"ViaParamArray\", VbMethod{separator}{arguments})",
            "End Sub",
            string.Empty));

        Assert.AreEqual(2, output.Length, string.Join(" | ", output));
        Assert.AreEqual(output[0], output[1], string.Join(" | ", output));
    }

    #endregion

    #region a variable given by reference, recorded in Excel (oracle\s56 G03, s57 C01-C07, D05)

    private static readonly (string Name, string Source)[] Boxes =
    [
        ("Box", ClassModule("Box",
            "Option Explicit",
            "Public Field As Long",
            "Public Sub Twice(ByRef n As Long)", "    n = n * 2", "End Sub",
            "Public Function Half(ByVal n As Long) As Long", "    Half = n \\ 2", "End Function",
            "Public Sub BumpV(n)", "    n = n + 1", "End Sub",
            "Public Sub SetV(n, ByVal w)", "    n = w", "End Sub",
            "Public Function TN(n) As String", "    TN = TypeName(n) & VarType(n)", "End Function")),
    ];

    // runs the statements with `b` a new Box, an error resumed, and prints what each P is given.
    private static Task<string[]> ProbeBox(params string[] lines)
        => RunAsync(Boxes, string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Private acc As String",
            "Private Sub P(ByVal x As Variant)", "    acc = acc & CStr(x) & \"|\"", "End Sub",
            "Public Sub Main()",
            "    Dim b As New Box",
            "    On Error Resume Next",
            "    " + string.Join("\r\n    ", lines),
            "    Debug.Print acc",
            "End Sub",
            string.Empty));

    [TestMethod]
    [DataRow("Dim x As Long: x = 3: CallByName b, \"Twice\", VbMethod, x: P x", "6|", DisplayName = "a variable of the parameter's type")]
    [DataRow("Dim a(1) As Long: a(1) = 5: CallByName b, \"Twice\", VbMethod, a(1): P a(1)", "10|", DisplayName = "an element of an array")]
    [DataRow("Dim x As Long: x = 4: CallByName b, \"Twice\", VbMethod, (x): P x", "4|", DisplayName = "a variable in parentheses is a value")]
    [DataRow("b.Field = 3: CallByName b, \"Twice\", VbMethod, b.Field: P b.Field", "3|", DisplayName = "a public variable of an object is a value")]
    [DataRow("Dim v As Variant: v = 3: CallByName b, \"BumpV\", VbMethod, v: P v: P TypeName(v)", "4|Integer|", DisplayName = "a Variant, to a Variant")]
    [DataRow("Dim x As Long: x = 3: CallByName b, \"BumpV\", VbMethod, x: P x: P TypeName(x)", "4|Long|", DisplayName = "a Long, to a Variant")]
    [DataRow("Dim x As Long: x = 3: P CallByName(b, \"TN\", VbMethod, x)", "Long3|", DisplayName = "a Long, read through a Variant")]
    [DataRow("Dim x As Long: x = 1: CallByName b, \"SetV\", VbMethod, x, 2.7: P x: P TypeName(x)", "3|Long|", DisplayName = "a Double written into a Long")]
    [DataRow("Dim s As String: s = \"a\": CallByName b, \"SetV\", VbMethod, s, 5: P s: P TypeName(s)", "5|String|", DisplayName = "a number written into a String")]
    [DataRow("Dim x As Long: x = 3: CallByName b, \"SetV\", VbMethod, x, \"40000\": P x", "40000|", DisplayName = "a String written into a Long")]
    [DataRow("Dim c As New Collection: c.Add 3: CallByName b, \"Twice\", VbMethod, c(1): P c(1)", "3|", DisplayName = "an item of a Collection is a value")]
    public async Task AVariable_IsGivenByReference_AsMSVBAGivesIt(string statements, string printed)
        => CollectionAssert.AreEqual(new[] { printed }, await ProbeBox(statements.Split(": ")));

    [TestMethod]
    [DataRow("Dim i As Integer: i = 3: CallByName b, \"Twice\", VbMethod, i: P i", "3|e13|", DisplayName = "an Integer, to a Long")]
    [DataRow("Dim s As String: s = \"3\": CallByName b, \"Twice\", VbMethod, s: P s", "3|e13|", DisplayName = "a String, to a Long")]
    [DataRow("Dim v As Variant: v = CLng(3): CallByName b, \"Twice\", VbMethod, v: P v", "3|e13|", DisplayName = "a Variant holding a Long, to a Long")]
    [DataRow("Dim x As Long: x = 3: CallByName b, \"SetV\", VbMethod, x, \"x\": P x", "3|e13|", DisplayName = "what a Long cannot hold, written into one")]
    [DataRow("Dim x As Long: x = 3: CallByName b, \"SetV\", VbMethod, x, Null: P x", "3|e94|", DisplayName = "Null written into a Long")]
    [DataRow("Dim i As Integer: CallByName b, \"SetV\", VbMethod, i, 40000: P i", "0|e6|", DisplayName = "what overflows an Integer, written into one")]
    public async Task AVariableOfAnotherType_IsTheErrorMSVBARaises_AndLeftAsItWas(string statements, string printed)
        => CollectionAssert.AreEqual(new[] { printed }, await ProbeBox([.. statements.Split(": "), "P \"e\" & Err.Number"]));

    [TestMethod]
    [DataRow("P CallByName(b, \"Twice\", VbGet, 1)", "450", DisplayName = "a Sub got")]
    [DataRow("CallByName b, \"Twice\", VbLet, 1", "450", DisplayName = "a Sub let")]
    [DataRow("CallByName b, \"Twice\", VbSet, 1", "450", DisplayName = "a Sub set")]
    [DataRow("CallByName b, \"Half\", VbSet, 1", "450", DisplayName = "a Function set")]
    [DataRow("CallByName b, \"Half\", VbLet, 4", "450", DisplayName = "a Function let")]
    [DataRow("CallByName b, \"Field\", VbMethod, 1", "438", DisplayName = "a variable called")]
    [DataRow("CallByName b, \"Nope\", VbGet", "438", DisplayName = "no such member")]
    public async Task AMember_CalledAsWhatItIsNot_IsTheErrorMSVBARaises(string statement, string expected)
        => CollectionAssert.AreEqual(new[] { $"e{expected}|" }, await ProbeBox(statement, "P \"e\" & Err.Number"));

    #endregion

    #region an array or a fixed-length String, given by reference, recorded in Excel

    private static readonly (string Name, string Source)[] Takers =
    [
        ("Taker", ClassModule("Taker",
            "Option Explicit",
            "Public N As Long",
            "Public Kept As Variant",
            "Public Sub PutFirst(ParamArray a() As Variant)", "    a(0) = 99", "End Sub",
            "Public Sub PutItem(ParamArray a() As Variant)", "    a(0)(0) = 88", "End Sub",
            "Public Sub PutText(ParamArray a() As Variant)", "    a(0) = \"abcd\"", "End Sub",
            "Public Function TextOf(ParamArray a() As Variant) As String", "    TextOf = a(0)", "End Function",
            "Public Function NumberOf(ParamArray a() As Variant) As Long", "    NumberOf = a(0).N", "End Function",
            "Public Sub Fill(a() As Long)", "    a(0) = 88", "End Sub",
            "Public Sub SetText(ByRef x As String)", "    x = \"abcd\"", "End Sub",
            "Public Sub SetVariant(ByRef x As Variant)", "    x = \"abcd\"", "End Sub",
            "Public Sub SetLong(ByRef x As Long)", "    x = 1", "End Sub",
            "Public Sub WriteCopy(ByVal x As Variant)", "    x(0) = 1", "End Sub")),
    ];

    // runs the statements with `b` a new Taker, an error resumed, in both engines, and prints what each P is given.
    private static async Task AssertTaken(string expected, string statements)
    {
        var program = string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Private Type Texts", "    F As String * 3", "    G(1) As String * 3", "End Type",
            "Private acc As String",
            "Private Sub P(ByVal x As Variant)", "    acc = acc & CStr(x) & \"|\"", "End Sub",
            "Private Function ChangeText(ByRef s As String) As Long", "    s = \"two\"", "End Function",
            "Private Function ChangeObject(ByRef c As Taker) As Long", "    Set c = New Taker", "    c.N = 2", "End Function",
            "Public Sub Main()",
            "    Dim b As New Taker",
            "    On Error Resume Next",
            "    " + string.Join("\r\n    ", statements.Split(": ")),
            "    Debug.Print acc",
            "End Sub",
            string.Empty);
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            CollectionAssert.AreEqual(new[] { expected }, await RunAsync(Takers, program, engine), $"{engine}");
        }
    }

    [TestMethod]
    [DataRow("Dim x As Long: x = 5: CallByName b, \"PutFirst\", VbMethod, x: P Err.Number: P x", "0|99|", DisplayName = "a Long")]
    [DataRow("Dim x(1) As Long: x(0) = 5: CallByName b, \"PutFirst\", VbMethod, x(0): P Err.Number: P x(0)", "0|99|", DisplayName = "an element of an array")]
    [DataRow("Dim x(1) As Long: x(0) = 5: CallByName b, \"PutFirst\", VbMethod, x: P Err.Number: P x(0)", "458|5|", DisplayName = "an array with fixed bounds, replaced")]
    [DataRow("Dim x() As Long: ReDim x(1): x(0) = 5: CallByName b, \"PutFirst\", VbMethod, x: P Err.Number: P x(0)", "458|5|", DisplayName = "a resizable array, replaced")]
    [DataRow("Dim x(1) As Long: x(0) = 5: CallByName b, \"PutItem\", VbMethod, x: P Err.Number: P x(0)", "0|88|", DisplayName = "an array with fixed bounds, written")]
    [DataRow("Dim x() As Long: ReDim x(1): x(0) = 5: CallByName b, \"PutItem\", VbMethod, x: P Err.Number: P x(0)", "0|88|", DisplayName = "a resizable array, written")]
    [DataRow("Dim s As String * 3: s = \"xyz\": CallByName b, \"PutText\", VbMethod, s: P Err.Number: P s", "0|abc|", DisplayName = "a fixed-length String")]
    [DataRow("Dim s(2) As String * 3: s(1) = \"xyz\": CallByName b, \"PutText\", VbMethod, s(1): P Err.Number: P s(1)", "0|abc|", DisplayName = "an element that is one")]
    [DataRow("Dim r As Texts: r.F = \"xyz\": CallByName b, \"PutText\", VbMethod, r.F: P Err.Number: P r.F", "0|abc|", DisplayName = "a field that is one")]
    [DataRow("Dim r As Texts: r.G(0) = \"xyz\": CallByName b, \"PutText\", VbMethod, r.G(0): P Err.Number: P r.G(0)", "0|abc|", DisplayName = "an element of a field")]
    public async Task AVariableGivenToAMembersParamArray_IsTheVariable(string statements, string expected)
        => await AssertTaken(expected, statements);

    [TestMethod]
    [DataRow("Dim x(1) As Long: x(0) = 5: CallByName b, \"Fill\", VbMethod, x: P Err.Number: P x(0)", DisplayName = "with fixed bounds")]
    [DataRow("Dim x() As Long: ReDim x(1): x(0) = 5: CallByName b, \"Fill\", VbMethod, x: P Err.Number: P x(0)", DisplayName = "resizable")]
    public async Task AnArrayGivenToAnArrayParameter_IsTheCallersArray(string statements)
        => await AssertTaken("0|88|", statements);

    [TestMethod]
    [DataRow("SetText", "0|abc|", DisplayName = "to a String")]
    [DataRow("SetVariant", "0|abc|", DisplayName = "to a Variant")]
    [DataRow("SetLong", "13|xyz|", DisplayName = "to a Long")]
    public async Task AFixedLengthStringGivenByReference_IsAssignedFittedToItsLength(string member, string expected)
        => await AssertTaken(expected, $"Dim s As String * 3: s = \"xyz\": CallByName b, \"{member}\", VbMethod, s: P Err.Number: P s");

    [TestMethod]
    [DataRow("Dim x(1) As Long: x(0) = 5: CallByName b, \"WriteCopy\", VbMethod, x: P Err.Number: P x(0)", DisplayName = "to a ByVal Variant")]
    [DataRow("Dim x(1) As Long: x(0) = 5: CallByName b, \"Kept\", VbLet, x: x(0) = 9: P Err.Number: P b.Kept(0)", DisplayName = "to a public Variant")]
    public async Task AnArrayGivenByValue_IsACopy(string statements)
        => await AssertTaken("0|5|", statements);

    [TestMethod]
    [DataRow("Dim s As String * 3: s = \"one\": P CallByName(b, \"TextOf\", VbMethod, s, ChangeText(s))", "two|", DisplayName = "a fixed-length String")]
    [DataRow("Dim c As Taker: Set c = New Taker: P CallByName(b, \"NumberOf\", VbMethod, c, ChangeObject(c))", "2|", DisplayName = "an object")]
    public async Task AVariableALaterArgumentAssigns_IsReadAfterIt(string statements, string expected)
        => await AssertTaken(expected, statements);

    #endregion

    #region a variable declared As New, given to a ParamArray or a Variant parameter, is given an object (MS-VBAL §5.2.3.1.4)

    private static readonly (string Name, string Source)[] Nums =
    [
        ("Num", ClassModule("Num",
            "Option Explicit",
            "Public Value As Long",
            "Private Sub Class_Initialize()", "    Value = 21", "End Sub",
            "Public Function Twice() As Long", "    Twice = Value * 2", "End Function")),
        ("Gate", ClassModule("Gate",
            "Option Explicit",
            "Public Function Twice(ByVal x As Object) As Long", "    Twice = x.Twice", "End Function",
            "Public Function ViaVariant(v) As Long", "    ViaVariant = v.Twice", "End Function",
            "Public Function ViaParamArray(ParamArray a()) As Long", "    ViaParamArray = a(0).Twice", "End Function")),
    ];

    // the statements run with `g` a new Gate and `n` a Num declared As New that no statement has referred to.
    private static Task<string[]> ProbeNum(params string[] lines)
        => RunAsync(Nums, string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Public Sub Main()",
            "    Dim g As New Gate",
            "    Dim n As New Num",
            "    " + string.Join("\r\n    ", lines),
            "End Sub",
            string.Empty));

    [TestMethod]
    [DataRow("Debug.Print CallByName(g, \"Twice\", VbMethod, n)", DisplayName = "CallByName's ParamArray")]
    [DataRow("Debug.Print CallByName(g, \"ViaVariant\", VbMethod, n)", DisplayName = "CallByName to a Variant parameter")]
    [DataRow("Debug.Print g.ViaParamArray(n)", DisplayName = "a user ParamArray")]
    [DataRow("Debug.Print g.ViaVariant(n)", DisplayName = "a user Variant parameter")]
    [DataRow("Debug.Print Array(n)(0).Twice", DisplayName = "Array's ParamArray")]
    public async Task AnAsNewVariable_GivenAsAnArgument_IsGivenAnObject(string statement)
        => CollectionAssert.AreEqual(new[] { "42" }, await ProbeNum(statement));

    #endregion

    // a member CallByName calls that runs End ends the program there, as a direct call of it does: nothing after the CallByName runs, an On Error Resume Next
    // of the caller has no error to go on from, and the session is reset as End resets it.
    [TestMethod]
    [DataRow("", "CallByName e, \"Quit\", VbMethod", DisplayName = "a method")]
    [DataRow("On Error Resume Next", "CallByName e, \"Quit\", VbMethod", DisplayName = "a method, under On Error Resume Next")]
    [DataRow("", "Total = CallByName(e, \"Value\", VbGet)", DisplayName = "a property got")]
    [DataRow("On Error Resume Next", "Total = CallByName(e, \"Value\", VbGet)", DisplayName = "a property got, under On Error Resume Next")]
    public async Task AMemberThatEndsTheProgram_EndsItThere(string policy, string call)
    {
        (string Name, string Source)[] classes =
        [
            ("Ender", ClassModule("Ender", "Option Explicit",
                "Public Sub Quit()", "    End", "End Sub",
                "Public Property Get Value() As Long", "    Value = 1", "    End", "End Property")),
        ];
        var program = string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Public Total As Long",
            "Public Sub Main()",
            "    Dim e As Ender",
            "    Set e = New Ender",
            "    " + policy,
            "    Debug.Print \"before \" & Total",
            "    Total = 7",
            "    " + call,
            "    Debug.Print \"after \" & Err.Number",
            "    Total = 8",
            "End Sub",
            string.Empty);
        ExecuteResult? first = null, again = null;
        long total = -1;

        await InspectAsync(classes, program, async (provider, result, runAgain) =>
        {
            first = result;
            Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Total", module!, out var variable));
            total = Convert.ToInt64(provider.Session.Symbols.Resolver.GetValue(variable!).Value.BoxedValue);
            again = await runAgain();
        });

        Assert.AreEqual(ExecutionOutcome.Halted, first!.Outcome, first.ErrorMessage);
        CollectionAssert.AreEqual(new[] { "before 0" }, first.Output.Select(line => line.Trim()).ToArray());
        Assert.AreEqual(0, total, "End reset the module's variable, which the program had set to 7");
        CollectionAssert.AreEqual(
            new[] { "before 0" }, again!.Output.Select(line => line.Trim()).ToArray(), "and the program run again starts from the start");
    }
}
