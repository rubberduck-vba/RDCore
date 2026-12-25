using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A project lists its modules in any order, and the workspace's modules are defined, and then loaded, in that order: a module that uses another listed
/// after it is the same program as one listed before it. HexIDE's parity runner lists the module it starts first.
/// </summary>
[TestClass]
public sealed class ModuleOrderTests
{
    private static readonly (string, string)[] Widget =
        [("Widget", ClassModule("Widget", "Public Function Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = 42", "End Function"))];

    private static string MainModule(params string[] body) => StandardModule("Program", ["Public Sub Main()", .. body, "End Sub"]);

    [TestMethod]
    public async Task AClassListedAfterTheModuleThatUsesIt_HasItsDefaultMember()
        => CollectionAssert.AreEqual(new[] { "0", "42" }, await RunProgramFirstAsync(Widget, [],
            MainModule("Dim o As Widget", "Set o = New Widget", "Dim c", "On Error Resume Next", "c = Split(o)", "Debug.Print Err.Number", "Debug.Print o + 0")));

    [TestMethod]
    public async Task AClassListedAfter_IsIndexedThroughItsDefaultMember_AndItsTextLengthIsItsValues()
        => CollectionAssert.AreEqual(new[] { "b", "3", "abc" }, await RunProgramFirstAsync(
            [("Box", ClassModule("Box", "Public Function Item(ByVal key As String) As String", "Attribute Item.VB_UserMemId = 0", "    Item = key", "End Function")),
             ("Label", ClassModule("Label", "Public Property Get Text() As String", "Attribute Text.VB_UserMemId = 0", "    Text = \"abc\"", "End Property"))], [],
            MainModule("Dim b As New Box", "Debug.Print b(\"b\")", "Dim t As New Label", "Debug.Print Len(t)", "Debug.Print t")));

    // two classes that name each other: no order of the two makes both complete before the other is bound.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ClassesThatNameEachOther_ListedAfter_AreEachComplete()
        => CollectionAssert.AreEqual(new[] { "7", "7" }, await RunProgramFirstAsync(
            [("Node", ClassModule("Node", "Public Value As Long", "Public Function Owner() As Tree", "    Set Owner = New Tree", "End Function", "Public Function Self() As Long", "Attribute Self.VB_UserMemId = 0", "    Self = Value", "End Function")),
             ("Tree", ClassModule("Tree", "Public Function Root() As Node", "    Set Root = New Node", "    Root.Value = 7", "End Function"))], [],
            MainModule("Dim t As New Tree", "Dim n As Node", "Set n = t.Root", "Debug.Print n + 0", "Debug.Print t.Root.Owner.Root + 0")));

    [TestMethod]
    public async Task ATypeAndAnEnumOfAModuleListedAfter_AreTheirs()
        => CollectionAssert.AreEqual(new[] { "5", "2" }, await RunProgramFirstAsync([],
            [("Shapes", StandardModule("Shapes", "Public Type Point", "    X As Long", "    Y As Long", "End Type", "Public Type Segment", "    A As Point", "    B As Point", "End Type", "Public Enum Kind", "    kFirst = 1", "    kSecond", "End Enum"))],
            MainModule("Dim s As Segment", "s.B.Y = 5", "Debug.Print s.B.Y", "Dim k As Kind", "k = kSecond", "Debug.Print k")));

    // a variable of the module, a local and a field of an object, each of a Type of a module listed after.
    [TestMethod]
    public async Task ARecordOfAModuleListedAfter_HasItsFields_InALocalAndAnObject()
        => CollectionAssert.AreEqual(new[] { "5", "7" }, await RunProgramFirstAsync(
            [("Holder", ClassModule("Holder", "Private V As Point", "Public Function Bumped() As Long", "    V.X = V.X + 7", "    Bumped = V.X", "End Function"))],
            [("Shapes", StandardModule("Shapes", "Public Type Point", "    X As Long", "    Y As Long", "End Type"))],
            StandardModule("Program", "Private Held As Point", "Public Sub Main()", "    Dim p As Point", "    p.X = 5", "    Debug.Print p.X",
                "    Dim h As New Holder", "    Debug.Print h.Bumped", "End Sub")));

    [TestMethod]
    public async Task ARecordOfAModuleListedAfter_IsReturned_AndHasItsFixedSizeArrayField()
        => CollectionAssert.AreEqual(new[] { "9", "3" }, await RunProgramFirstAsync([],
            [("Shapes", StandardModule("Shapes", "Public Type Point", "    X As Long", "End Type", "Public Type Path", "    Ends As Point", "    Steps(1 To 3) As Long", "End Type",
                "Public Function Origin() As Path", "    Origin.Ends.X = 9", "End Function"))],
            MainModule("Dim p As Path", "p = Origin()", "Debug.Print p.Ends.X", "Debug.Print UBound(p.Steps)")));

    // the parameter's declared record type was bound before the field's Enum was: the field of an element given to a ByRef parameter is still the field.
    [TestMethod]
    [DataRow("list(0).K", VBExecutionEngine.Interpreter)]
    [DataRow("list(0).K", VBExecutionEngine.Compiled)]
    [DataRow("list(Zero()).K", VBExecutionEngine.Interpreter)]
    [DataRow("list(Zero()).K", VBExecutionEngine.Compiled)]
    public async Task AFieldOfAnElement_OfAnEnumOfAModuleListedAfter_GivenByRef_IsWritten(string argument, VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "2" }, await RunProgramFirstAsync([],
            [("Shapes", StandardModule("Shapes", "Public Enum Kind", "    kFirst = 1", "    kSecond", "End Enum", "Public Type Item", "    K As Kind", "End Type",
                "Public Items(0 To 1) As Item"))],
            StandardModule("Program", "Private Function Zero() As Long", "End Function", "Private Sub SetK(ByRef k As Long)", "    k = 2", "End Sub",
                "Private Sub Promote(ByRef list() As Item)", $"    SetK {argument}", "End Sub", "Public Sub Main()", "    Promote Items", "    Debug.Print Items(0).K",
                "End Sub"),
            engine));

    [TestMethod]
    public async Task AModuleListedAfterTheModuleThatUsesIt_HasItsConstantsAndProcedures()
        => CollectionAssert.AreEqual(new[] { "100", "42" }, await RunProgramFirstAsync([],
            [("Consts", StandardModule("Consts", "Public Const MaxItems = 100")), ("Greetings", StandardModule("Greetings", "Public Sub PrintGreeting()", "    Debug.Print 42", "End Sub"))],
            MainModule("Debug.Print Consts.MaxItems", "PrintGreeting")));

    // the fields of a record are of types of modules listed after the one that declares it, which is listed after the program.
    private static readonly (string, string)[] Shapes =
    [
        ("Shapes", StandardModule("Shapes", "Public Type Outer", "    I As Item", "End Type",
            "Public Type Item", "    K As Kind", "    P As Point", "    Ks(0 To 1) As Kind", "    Ps() As Point", "End Type",
            "Public Function Made() As Item", "End Function")),
        ("Points", StandardModule("Points", "Public Type Point", "    X As Long", "    K As Kind", "End Type")),
        ("Kinds", StandardModule("Kinds", "Public Enum Kind", "    Flat = 1", "    Solid = 2", "End Enum")),
    ];

    private static readonly string[] SetK = ["Private Sub SetK(ByRef k As Kind)", "    k = Solid", "End Sub"];

    // MS-VBAL §5.2.3.3, §5.2.3.4: an Enum field starts as 0, takes the 4 bytes of a Long, and is written by the procedure it is given to, wherever the record
    // is held.
    [TestMethod]
    [DataRow("", "Held", DisplayName = "a variable of the module")]
    [DataRow("", "HeldAll(1)", DisplayName = "an element of an array of the module")]
    [DataRow("Dim r As Item", "r", DisplayName = "a local")]
    [DataRow("Static r As Item", "r", DisplayName = "a Static")]
    [DataRow("Dim a(0 To 1) As Item", "a(1)", DisplayName = "an element of a fixed-size array")]
    [DataRow("Dim a() As Item: ReDim a(0 To 1)", "a(1)", DisplayName = "an element of a resizable array")]
    [DataRow("Dim o As Outer", "o.I", DisplayName = "a field of another record")]
    [DataRow("Dim r As Item: r = Made()", "r", DisplayName = "a function's result")]
    public async Task ARecord_WhoseFieldsAreOfTypesOfModulesListedAfter_HasItsFields(string declaration, string record)
    {
        var program = StandardModule("Program", ["Private Held As Item", "Private HeldAll(0 To 1) As Item", .. SetK,
            "Public Sub Main()", $"    {declaration}", "    Dim q As Point",
            $"    Debug.Print {record}.K & {record}.P.K & {record}.Ks(1)",
            $"    SetK {record}.K", $"    {record}.P.K = Solid", $"    {record}.Ks(1) = Solid", $"    ReDim {record}.Ps(0 To 1)", $"    {record}.Ps(1).K = Solid",
            $"    Debug.Print {record}.K & {record}.P.K & {record}.Ks(1) & {record}.Ps(1).K & {record}.Ps(0).K & {record}.Ks(0)",
            $"    q = {record}.P", "    Debug.Print q.K & \" \" & LenB(q)", "End Sub"]);
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var printed = await RunProgramFirstAsync([], Shapes, program, engine);

            CollectionAssert.AreEqual(new[] { "000", "222200", "2 8" }, printed, $"{engine}: {string.Join(" | ", printed)}");
        }
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnArrayOfRecords_WhoseFieldsAreOfTypesOfModulesListedAfter_HasThemOnceResizedOrErased(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "220", "00", "2" }, await RunProgramFirstAsync([], Shapes,
            StandardModule("Program", [.. SetK, "Public Sub Main()",
                "    Dim d() As Item", "    ReDim d(0 To 0)", "    d(0).K = Solid", "    ReDim Preserve d(0 To 1)", "    SetK d(1).K",
                "    Debug.Print d(0).K & d(1).K & d(1).P.K",
                "    Dim f(0 To 1) As Item", "    f(0).K = Solid", "    f(0).P.K = Solid", "    Erase f", "    Debug.Print f(0).K & f(0).P.K",
                "    SetK f(0).K", "    Debug.Print f(0).K", "End Sub"]),
            engine));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ARecordAnObjectHolds_WhoseFieldsAreOfTypesOfModulesListedAfter_HasItsFields(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "0022" }, await RunProgramFirstAsync(
            [("Holder", ClassModule("Holder", ["Private V(0 To 1) As Item", .. SetK, "Public Function Kinds() As String", "    Kinds = V(1).K & V(1).P.K",
                "    SetK V(1).K", "    V(1).P.K = Solid", "    Kinds = Kinds & V(1).K & V(1).P.K", "End Function"]))],
            Shapes, MainModule("Dim h As New Holder", "Debug.Print h.Kinds"), engine));
}
