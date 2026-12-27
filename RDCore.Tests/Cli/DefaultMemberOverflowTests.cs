using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// MS-VBAL 5.6.9.2: an operation on an object is done with the value its default member returns. Where an Object or a Variant holds the object, or the default
/// member returns a Variant, the operation has a Variant operand: a result that overflows is given in a wider type.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.9.3 Arithmetic Operators")]
public sealed class DefaultMemberOverflowTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Num", ModuleWorkspace.ClassModule("Num",
            "Private mV As Variant",
            "Public Property Get V() As Variant", "Attribute V.VB_UserMemId = 0", "    V = mV", "End Property",
            "Public Property Let V(ByVal x As Variant)", "Attribute V.VB_UserMemId = 0", "    mV = x", "End Property")),
    ];

    // what `expression` is where the default member of the object is the Integer 32767, its value and its type.
    private static Task<string[]> EvaluateAsync(string expression, VBExecutionEngine engine)
        => ModuleWorkspace.RunAsync(Classes, ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()",
            "    Dim v As Variant, o As Object, h As Num, w As Variant",
            "    Set h = New Num: Set v = h: Set o = h",
            "    h.V = 32767",
            $"    w = {expression}",
            "    Debug.Print TypeName(w)",
            "    Debug.Print w",
            "End Sub"), engine);

    // MS-VBA loses the addition (Excel 16.0.20625: "Variant Integer + 1 Integer 32767 ok"): RD-VBA does not.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnAddition_ToAnObjectAVariantHolds_ThatOverflows_WidensToALong(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "Long", "32768" }, await EvaluateAsync("v + 1", engine));

    // Excel 16.0.20625: "Object Integer + 1 Long 32768 ok; class Integer + 1 Long 32768 ok".
    [TestMethod]
    [DataRow("o + 1", VBExecutionEngine.Interpreter)]
    [DataRow("o + 1", VBExecutionEngine.Compiled)]
    [DataRow("h + 1", VBExecutionEngine.Interpreter)]
    [DataRow("h + 1", VBExecutionEngine.Compiled)]
    public async Task AnAddition_ToAnObjectWhoseDefaultMemberIsAVariant_ThatOverflows_WidensToALong(string expression, VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "Long", "32768" }, await EvaluateAsync(expression, engine));

    // an operation of a Variant is a Variant's value: the number is unequal to the text, and is no type mismatch.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ASum_WithAnObjectWhoseDefaultMemberIsAVariant_IsComparedWithTextAsAVariant(VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { "Boolean", "False" }, await EvaluateAsync("((h + 1) = \"abc\")", engine));

    // the default member returns an Integer, and counts its reads.
    private static readonly (string Name, string Source)[] IntegerClasses =
    [
        ("Num", ModuleWorkspace.ClassModule("Num",
            "Public Held As Integer",
            "Public Reads As Long",
            "Public Property Get V() As Integer", "Attribute V.VB_UserMemId = 0", "    Reads = Reads + 1", "    V = Held", "End Property")),
        ("Holder", ModuleWorkspace.ClassModule("Holder", "Public Late As Object", "Public Early As Num")),
    ];

    // runs `statement`, which leaves its answer in w, with an object whose default member returns `held`: the answer, or the error, and the reads.
    private static Task<string[]> RunIntegerAsync(string held, string statement, VBExecutionEngine engine)
        => ModuleWorkspace.RunAsync(IntegerClasses, ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()",
            "    Dim v As Variant, o As Object, h As Num, w As Variant, r As Holder",
            "    Set h = New Num: Set v = h: Set o = h: Set r = New Holder: Set r.Late = h: Set r.Early = h",
            $"    h.Held = {held}",
            "    On Error Resume Next",
            $"    {statement}",
            "    If Err.Number <> 0 Then w = \"error \" & Err.Number",
            "    Debug.Print TypeName(w)",
            "    Debug.Print w",
            "    Debug.Print h.Reads",
            "End Sub"), engine);

    // Excel 16.0.20625: an Integer an object reached late returns is a Variant's, and one a variable of the class returns is an Integer.
    [TestMethod]
    [DataRow("w = o + 1", "Long", "32768", VBExecutionEngine.Interpreter)]
    [DataRow("w = o + 1", "Long", "32768", VBExecutionEngine.Compiled)]
    [DataRow("w = v + 1", "Long", "32768", VBExecutionEngine.Interpreter)]
    [DataRow("w = v + 1", "Long", "32768", VBExecutionEngine.Compiled)]
    [DataRow("w = 1 + r.Late", "Long", "32768", VBExecutionEngine.Interpreter)]
    [DataRow("w = 1 + r.Late", "Long", "32768", VBExecutionEngine.Compiled)]
    [DataRow("w = h + 1", "String", "error 6", VBExecutionEngine.Interpreter)]
    [DataRow("w = h + 1", "String", "error 6", VBExecutionEngine.Compiled)]
    [DataRow("w = 1 + r.Early", "String", "error 6", VBExecutionEngine.Interpreter)]
    [DataRow("w = 1 + r.Early", "String", "error 6", VBExecutionEngine.Compiled)]
    public async Task AnAddition_ToAnObjectWhoseDefaultMemberIsAnInteger_WidensOnlyWhenTheObjectIsReachedLate(
        string statement, string type, string expected, VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { type, expected, "1" }, await RunIntegerAsync("32767", statement, engine));

    [TestMethod]
    [DataRow("w = -o", "Long", "32768", VBExecutionEngine.Interpreter)]
    [DataRow("w = -o", "Long", "32768", VBExecutionEngine.Compiled)]
    [DataRow("w = -h", "String", "error 6", VBExecutionEngine.Interpreter)]
    [DataRow("w = -h", "String", "error 6", VBExecutionEngine.Compiled)]
    public async Task ANegation_OfAnObjectWhoseDefaultMemberIsAnInteger_WidensOnlyWhenTheObjectIsReachedLate(
        string statement, string type, string expected, VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { type, expected, "1" }, await RunIntegerAsync("-32768", statement, engine));

    [TestMethod]
    [DataRow("w = (o = \"abc\")", "Boolean", "False", "1", VBExecutionEngine.Interpreter)]
    [DataRow("w = (o = \"abc\")", "Boolean", "False", "1", VBExecutionEngine.Compiled)]
    [DataRow("w = (h = \"abc\")", "String", "error 13", "1", VBExecutionEngine.Interpreter)]
    [DataRow("w = (h = \"abc\")", "String", "error 13", "1", VBExecutionEngine.Compiled)]
    [DataRow("w = (o Is h)", "Boolean", "True", "0", VBExecutionEngine.Interpreter)]
    [DataRow("w = (o Is h)", "Boolean", "True", "0", VBExecutionEngine.Compiled)]
    [DataRow("w = (r.Late Is Nothing)", "Boolean", "False", "0", VBExecutionEngine.Interpreter)]
    [DataRow("w = (r.Late Is Nothing)", "Boolean", "False", "0", VBExecutionEngine.Compiled)]
    public async Task AComparison_OfAnObjectWhoseDefaultMemberIsAnInteger_ReadsItOnce_AndIsNeverReadByIs(
        string statement, string type, string expected, string reads, VBExecutionEngine engine)
        => CollectionAssert.AreEqual(new[] { type, expected, reads }, await RunIntegerAsync("5", statement, engine));

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ASelectCase_OfAnObjectReachedLate_ComparesAVariant(VBExecutionEngine engine)
    {
        var printed = await RunIntegerAsync("5", "Select Case o: Case \"abc\": w = \"text\": Case 5: w = \"five\": End Select", engine);

        Assert.AreEqual("five", printed[1]);
    }
}
