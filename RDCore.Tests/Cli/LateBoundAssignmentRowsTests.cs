using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An assignment to a property or a public variable of an object, written in source early-bound and late-bound and made by <c>CallByName</c>: its error, and
/// the accessors that ran, in their order (<strong>MS-VBAL §5.4.3.8</strong>, <strong>§6.1.2.8.1.1</strong>). Each row is what MS-VBA does (observed in Excel),
/// except where a test says it is inferred.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
public sealed class LateBoundAssignmentRowsTests
{
    private const string Default = "Attribute Value.VB_UserMemId = 0";

    private static readonly (string Name, string Source)[] Classes =
    [
        ("Plain", ClassModule("Plain", "Option Explicit", "Public X As Long")),
        ("Valued", ClassModule("Valued", "Option Explicit",
            "Public Property Get Value() As Long", Default, "    Trail = Trail & \"Value.get \"", "    Value = 42", "End Property")),
        ("Both", ClassModule("Both", "Option Explicit",
            "Public Property Get Value() As Long", Default, "    Trail = Trail & \"Value.get \"", "    Value = 42", "End Property",
            "Public Property Let Value(ByVal v As Long)", "    Trail = Trail & \"Value.let \" & v", "End Property")),
        ("Hidden", ClassModule("Hidden", "Option Explicit",
            "Public Property Get Value() As Long", Default, "    Trail = Trail & \"Value.get \"", "    Value = 42", "End Property",
            "Private Property Let Value(ByVal v As Long)", "    Trail = Trail & \"Value.let \" & v", "End Property")),
        ("Failing", ClassModule("Failing", "Option Explicit",
            "Public Property Get Value() As Long", Default, "    Trail = Trail & \"Value.get \"", "    Err.Raise 1000", "End Property")),
        ("Face", ClassModule("Face", "Option Explicit",
            "Public Property Get Value() As Long", Default, "End Property",
            "Public Property Let Value(ByVal v As Long)", "End Property")),
        ("Impl", ClassModule("Impl", "Option Explicit", "Implements Face",
            "Public Property Get Value() As Long", Default, "    Trail = Trail & \"own.get \"", "    Value = 42", "End Property",
            "Private Property Get Face_Value() As Long", "    Trail = Trail & \"face.get \"", "    Face_Value = 43", "End Property",
            "Private Property Let Face_Value(ByVal v As Long)", "    Trail = Trail & \"face.let \" & v", "End Property")),
        ("ImplPlain", ClassModule("ImplPlain", "Option Explicit", "Implements Face",
            "Private Property Get Face_Value() As Long", "    Trail = Trail & \"face.get \"", "    Face_Value = 43", "End Property",
            "Private Property Let Face_Value(ByVal v As Long)", "    Trail = Trail & \"face.let \" & v", "End Property")),
        ("Taker", ClassModule("Taker", "Option Explicit",
            "Public Property Get Item() As Object", "Attribute Item.VB_UserMemId = 0", "End Property",
            "Public Property Let Item(ByVal v As Object)", "End Property")),
        ("ImplTaker", ClassModule("ImplTaker", "Option Explicit", "Implements Taker",
            "Public Property Get Value() As Long", Default, "    Trail = Trail & \"own.get \"", "    Value = 42", "End Property",
            "Private Property Get Taker_Item() As Object", "    Trail = Trail & \"taker.get \"", "End Property",
            "Private Property Let Taker_Item(ByVal v As Object)", "    Trail = Trail & \"taker.let \" & TypeName(v)", "End Property")),
        ("FaceBox", ClassModule("FaceBox", "Option Explicit", "Public VI As Face", "Public VT As Taker")),
        ("Box", ClassModule("Box", "Option Explicit",
            "Public VO As Object",
            "Public Held As Object",
            "Public Num As Long",
            "Public Property Get R() As Long", "    Trail = Trail & \"R.get \"", "    R = 7", "End Property",
            "Public Property Get GV() As Variant", "    Trail = Trail & \"GV.get \"", "    GV = 8", "End Property",
            "Public Property Get GO() As Object", "    Trail = Trail & \"GO.get \"", "    Set GO = Held", "End Property",
            "Public Property Get I(ByVal n As Long) As Long", "    Trail = Trail & \"I.get \" & n", "    I = n", "End Property",
            "Public Property Get P() As Long", "    Trail = Trail & \"P.get \"", "End Property",
            "Public Property Let P(ByVal v As Long)", "    Trail = Trail & \"P.let \"", "End Property",
            "Public Property Set S(ByVal v As Object)", "    Trail = Trail & \"S.set \"", "End Property",
            "Public Property Let L(ByVal v As Long)", "    Trail = Trail & \"L.let \"", "End Property",
            "Private Property Get GS() As Object", "    Trail = Trail & \"GS.get \"", "End Property",
            "Public Property Set GS(ByVal v As Object)", "    Trail = Trail & \"GS.set \"", "End Property",
            "Public Property Let LS(ByVal v As Variant)", "    Trail = Trail & \"LS.let \"", "End Property",
            "Private Property Set LS(ByVal v As Variant)", "    Trail = Trail & \"LS.set \"", "End Property")),
    ];

    // h is a Box whose VO and Held hold what `held` makes, o is h late-bound, x a variable declared Object that holds a new Valued. Tells the error of the
    // statement and what ran.
    private static async Task AssertInBothEngines(string held, string statement, string expected)
        => await AssertProgramInBothEngines(expected,
            "    Dim h As New Box, o As Object, x As Object",
            $"    Set h.VO = {held}: Set h.Held = h.VO: Set o = h: Set x = New Valued",
            "    On Error Resume Next",
            $"    {statement}");

    private static async Task AssertProgramInBothEngines(string expected, params string[] lines)
    {
        var program = StandardModule("Program", "Option Explicit", "Public Trail As String", "Private Type Record", "    F As Face", "End Type",
            "Public Sub Main()", string.Join("\r\n", lines), "    Debug.Print Err.Number & \"|\" & Trail", "End Sub");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, string.Join(" | ", await RunAsync(Classes, program, engine)).TrimEnd(), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow("h.VO = 5", DisplayName = "early-bound")]
    [DataRow("o.VO = 5", DisplayName = "late-bound")]
    [DataRow("CallByName h, \"VO\", VbLet, 5", DisplayName = "by name")]
    [DataRow("h.VO = New Valued", DisplayName = "early-bound, an object with a default member")]
    [DataRow("CallByName h, \"VO\", VbLet, New Valued", DisplayName = "by name, an object with a default member")]
    [DataRow("x = 5", DisplayName = "a plain variable")]
    [DataRow("x = New Plain", DisplayName = "a plain variable, an object with no default member")]
    [DataRow("x = Nothing", DisplayName = "a plain variable, Nothing")]
    public Task ALetToAnObjectWithAReadOnlyDefault_RunsItsGetOnce_ThenIsError451(string statement)
        => AssertInBothEngines("New Valued", statement, "451|Value.get");

    // inferred from what the Get's own error is for a property reached late.
    [TestMethod]
    [DataRow("h.VO = 5", DisplayName = "early-bound")]
    [DataRow("o.VO = 5", DisplayName = "late-bound")]
    [DataRow("CallByName h, \"VO\", VbLet, 5", DisplayName = "by name")]
    public Task ALetToAnObjectWhoseReadOnlyDefaultRaises_IsThatError(string statement)
        => AssertInBothEngines("New Failing", statement, "1000|Value.get");

    [TestMethod]
    [DataRow("h.VO = Nothing", "91|", DisplayName = "early-bound, Nothing")]
    [DataRow("h.VO = New Plain", "438|", DisplayName = "early-bound, an object with no default member")]
    [DataRow("o.VO = Nothing", "91|", DisplayName = "late-bound, Nothing")]
    [DataRow("o.VO = New Plain", "438|", DisplayName = "late-bound, an object with no default member")]
    [DataRow("CallByName h, \"VO\", VbLet, Nothing", "91|", DisplayName = "by name, Nothing")]
    [DataRow("CallByName h, \"VO\", VbLet, New Plain", "438|", DisplayName = "by name, an object with no default member")]
    public Task ALetOfNoValue_ToAVariableWhoseObjectHasAReadOnlyDefault_IsTheValuesError_AndRunsNothing(string statement, string expected)
        => AssertInBothEngines("New Valued", statement, expected);

    [TestMethod]
    [DataRow("Nothing", "o.R = 5", "451|R.get", DisplayName = "a number")]
    [DataRow("Nothing", "o.GV = 5", "451|GV.get", DisplayName = "a Variant that holds a number")]
    [DataRow("Nothing", "o.GO = 5", "438|GO.get", DisplayName = "Nothing")]
    [DataRow("New Plain", "o.GO = 5", "438|GO.get", DisplayName = "an object with no default member")]
    [DataRow("New Valued", "o.GO = 5", "451|GO.get Value.get", DisplayName = "an object with a read-only default")]
    [DataRow("New Valued", "o.GO = Nothing", "451|GO.get Value.get", DisplayName = "an object with a read-only default, let Nothing")]
    [DataRow("New Both", "o.GO = 5", "0|GO.get Value.let 5", DisplayName = "an object whose default has a Property Let")]
    [DataRow("New Hidden", "o.GO = 5", "0|GO.get Value.let 5", DisplayName = "an object whose default has a Private Property Let")]
    [DataRow("Nothing", "o.R(1) = 5", "451|R.get", DisplayName = "a number, given an argument the Get does not take")]
    [DataRow("Nothing", "o.I(1) = 5", "451|I.get 1", DisplayName = "a number, given its argument")]
    [DataRow("Nothing", "o.GS = 5", "438|GS.get", DisplayName = "Nothing, of a property with a Private Get and a Set")]
    public Task ALateBoundLetThroughAGet_IsTheErrorOfWhatItReturns(string held, string statement, string expected)
        => AssertInBothEngines(held, statement, expected);

    [TestMethod]
    [DataRow("Nothing", "R", "451|R.get", DisplayName = "a number")]
    [DataRow("Nothing", "GV", "451|GV.get", DisplayName = "a Variant that holds a number")]
    [DataRow("Nothing", "GO", "438|GO.get GO.get", DisplayName = "Nothing")]
    [DataRow("New Plain", "GO", "438|GO.get GO.get", DisplayName = "an object with no default member")]
    [DataRow("New Valued", "GO", "451|GO.get Value.get", DisplayName = "an object with a read-only default")]
    [DataRow("New Both", "GO", "0|GO.get Value.let 5", DisplayName = "an object whose default has a Property Let")]
    [DataRow("New Hidden", "GO", "0|GO.get Value.let 5", DisplayName = "an object whose default has a Private Property Let")]
    [DataRow("Nothing", "GS", "438|GS.get GS.get", DisplayName = "Nothing, of a property with a Private Get and a Set")]
    public Task ALetByNameThroughAGet_IsTheErrorOfWhatItReturns(string held, string name, string expected)
        => AssertInBothEngines(held, $"CallByName h, \"{name}\", VbLet, 5", expected);

    [TestMethod]
    [DataRow("CallByName h, \"GO\", VbLet, Nothing", "451|GO.get Value.get", DisplayName = "Nothing, through an object with a read-only default")]
    [DataRow("CallByName h, \"R\", VbLet, 1, 5", "451|R.get", DisplayName = "an argument the Get does not take")]
    [DataRow("CallByName h, \"I\", VbLet, 1, 5", "451|I.get 1", DisplayName = "the Get's argument")]
    [DataRow("CallByName h, \"I\", VbLet, 5", "450|", DisplayName = "the Get's argument left out")]
    [DataRow("CallByName h, \"R\", VbLet", "446|", DisplayName = "VbLet of a read-only property, no value")]
    [DataRow("CallByName h, \"P\", VbLet", "446|", DisplayName = "VbLet of a property with a Get and a Let, no value")]
    [DataRow("CallByName h, \"S\", VbSet", "446|", DisplayName = "VbSet of a property with a Set, no value")]
    [DataRow("CallByName h, \"LS\", VbSet, New Plain", "0|LS.set", DisplayName = "VbSet of a property with a Let and a Private Set")]
    [DataRow("Trail = CallByName(h, \"Num\", VbMethod Or VbGet)", "0|9", DisplayName = "VbMethod Or VbGet of a public variable")]
    [DataRow("CallByName h, \"L\", VbMethod Or VbGet", "450|", DisplayName = "VbMethod Or VbGet of a write-only property")]
    [DataRow("CallByName h, \"P\", VbGet Or VbLet", "438|", DisplayName = "VbGet Or VbLet")]
    [DataRow("CallByName h, \"P\", VbLet Or VbSet", "438|", DisplayName = "VbLet Or VbSet")]
    public Task ACallByName_IsTheErrorOfItsArgumentsAndItsCallType(string statement, string expected)
        => AssertInBothEngines("New Valued", $"h.Num = 9: {statement}", expected);

    [TestMethod]
    [DataRow("Set o.LS = New Plain", "0|LS.set", DisplayName = "a property with a Let and a Private Set")]
    [DataRow("Set o.R = New Plain", "450|", DisplayName = "a read-only property")]
    public Task ALateBoundSet_RunsThePropertySetAlone(string statement, string expected)
        => AssertInBothEngines("Nothing", statement, expected);

    [TestMethod]
    [DataRow("h.VO = 5", DisplayName = "early-bound")]
    [DataRow("o.VO = 5", DisplayName = "late-bound")]
    [DataRow("CallByName h, \"VO\", VbLet, 5", DisplayName = "by name")]
    public Task ALetToAVariableWhoseObjectHasAPrivateDefaultLet_RunsIt(string statement)
        => AssertInBothEngines("New Hidden", statement, "0|Value.let 5");

    // MS-VBAL §5.3.1.9. The rows of ImplPlain, whose class has no default member of its own, and those of the array and the record are inferred.
    [TestMethod]
    [DataRow("Impl", "b.VI = 5", DisplayName = "early-bound")]
    [DataRow("Impl", "o.VI = 5", DisplayName = "late-bound")]
    [DataRow("Impl", "CallByName b, \"VI\", VbLet, 5", DisplayName = "by name")]
    [DataRow("Impl", "i = 5", DisplayName = "a plain variable")]
    [DataRow("Impl", "a(0) = 5", DisplayName = "an element of an array")]
    [DataRow("Impl", "t.F = 5", DisplayName = "a field of a record")]
    [DataRow("ImplPlain", "b.VI = 5", DisplayName = "no default member of its own, early-bound")]
    [DataRow("ImplPlain", "o.VI = 5", DisplayName = "no default member of its own, late-bound")]
    [DataRow("ImplPlain", "CallByName b, \"VI\", VbLet, 5", DisplayName = "no default member of its own, by name")]
    [DataRow("ImplPlain", "i = 5", DisplayName = "no default member of its own, a plain variable")]
    public Task ALetToWhatIsDeclaredAsAnInterface_RunsTheInterfacesDefaultLet(string implementing, string statement)
        => AssertProgramInBothEngines("0|face.let 5",
            $"    Dim b As New FaceBox, o As Object, i As Face, a(0) As Face, t As Record, c As New {implementing}",
            "    Set b.VI = c: Set o = b: Set i = c: Set a(0) = c: Set t.F = c",
            "    On Error Resume Next",
            $"    {statement}");

    // inferred from the rows above: a value that is an error where the object's own default member takes none is given to the interface's Let, whose name is
    // not the one of the object's own default member.
    [TestMethod]
    [DataRow("b.VT = Nothing", "0|taker.let Nothing", DisplayName = "early-bound, Nothing")]
    [DataRow("b.VT = New Plain", "0|taker.let Plain", DisplayName = "early-bound, an object with no default member")]
    [DataRow("o.VT = Nothing", "0|taker.let Nothing", DisplayName = "late-bound, Nothing")]
    [DataRow("CallByName b, \"VT\", VbLet, New Plain", "0|taker.let Plain", DisplayName = "by name, an object with no default member")]
    public Task ALetOfAnObject_ToWhatIsDeclaredAsAnInterfaceThatTakesOne_GivesItToTheInterfacesDefaultLet(string statement, string expected)
        => AssertProgramInBothEngines(expected,
            "    Dim b As New FaceBox, o As Object",
            "    Set b.VT = New ImplTaker: Set o = b",
            "    On Error Resume Next",
            $"    {statement}");

    // the declared type decides, and not the class of the object: a control of the interface rows.
    [TestMethod]
    [DataRow("h.VO = 5", DisplayName = "early-bound")]
    [DataRow("o.VO = 5", DisplayName = "late-bound")]
    [DataRow("CallByName h, \"VO\", VbLet, 5", DisplayName = "by name")]
    public Task ALetToWhatIsDeclaredObject_RunsTheObjectsOwnDefault(string statement)
        => AssertInBothEngines("New Impl", statement, "451|own.get");
}
