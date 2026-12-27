using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Let</c> of a value to a target whose declared type is a class with a default property assigns that property (<strong>MS-VBAL §5.4.3.8</strong>):
/// a field of an object, a property that has a <c>Property Get</c> and no <c>Property Let</c>, a field of a record, an element of an array and a variable
/// of another module, as well as a variable of the procedure.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
public sealed class DefaultMemberLetTargetTests
{
    // a class whose default member is a property with a Let.
    private static readonly (string Name, string Source) Defaulted = ("Defaulted", ClassModule("Defaulted", "Option Explicit", "Private m As Long",
        "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "Value = m", "End Property",
        "Public Property Let Value(ByVal v As Long)", "Attribute Value.VB_UserMemId = 0", "m = v", "End Property"));

    // a class that holds one in a field, and gives one through a Property Get that has no Let.
    private static readonly (string Name, string Source) Holder = ("Holder", ClassModule("Holder", "Option Explicit",
        "Public Item As New Defaulted",
        "Private mHeld As New Defaulted",
        "Public Property Get Held() As Defaulted", "Set Held = mHeld", "End Property"));

    private static string Program(params string[] body)
        => "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n" +
           "Private Type TRecord\r\n    D As Defaulted\r\nEnd Type\r\n" +
           "Public Sub Main()\r\n    Dim Q As New Holder, T As TRecord, A(1) As Defaulted\r\n    Set T.D = New Defaulted\r\n    Set A(1) = New Defaulted\r\n" +
           string.Join("\r\n", body.Select(line => "    " + line)) + "\r\nEnd Sub\r\n";

    private static async Task AssertInBothEnginesAsync(string program, params string[] expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var pinned = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
            var output = await RunAsync([Defaulted, Holder], [("Common", StandardModule("Common", "Option Explicit", "Public S As New Defaulted"))], program);
            CollectionAssert.AreEqual(expected, output, $"{engine}: {string.Join(" | ", output)}");
        }
    }

    [TestMethod]
    [DataRow("Q.Item", DisplayName = "a field of an object")]
    [DataRow("Q.Held", DisplayName = "a property with a Get and no Let")]
    [DataRow("T.D", DisplayName = "a field of a record")]
    [DataRow("A(1)", DisplayName = "an element of an array")]
    [DataRow("Common.S", DisplayName = "a variable of another module, named through it")]
    [DataRow("S", DisplayName = "a variable of another module")]
    public async Task ALetOfAValueToAnObjectTarget_AssignsItsDefaultProperty(string target)
        => await AssertInBothEnginesAsync(Program($"{target} = 5", $"Debug.Print {target}.Value"), "5");

    // classes whose default property has a Get and a Let, named for what the Let takes, and one whose default value is a number.
    private static readonly (string Name, string Source)[] Takers =
    [
        Taker("TakesObject", "", "Object"),
        Taker("TakesObjectAt", "ByVal i As Long", "Object"),
        Taker("TakesLong", "", "Long"),
        Taker("TakesDouble", "", "Double"),
        Taker("TakesVariant", "", "Variant"),
        ("Num", ClassModule("Num", "Option Explicit",
            "Public Property Get V() As Long", "Attribute V.VB_UserMemId = 0", "V = 42", "End Property")),
    ];

    private static (string Name, string Source) Taker(string name, string index, string type)
        => (name, ClassModule(name, "Option Explicit",
            $"Public Property Get V({index}) As {type}", "Attribute V.VB_UserMemId = 0", "End Property",
            $"Public Property Let V({(index.Length > 0 ? index + ", " : "")}ByVal x As {type})", "Attribute V.VB_UserMemId = 0", "End Property"));

    private static string Assigning(string declarations, string assignment)
        => StandardModule("Program", "Option Explicit", "Public Sub Main()", $"Dim {declarations}", assignment, "End Sub");

    // each row is what MS-VBA does (recorded in Excel 16.0.20625).
    [TestMethod]
    [DataRow("h As New TakesObject", "h = 5", "5", DisplayName = "a number, to one that takes an Object")]
    [DataRow("h As New TakesObjectAt", "h(1) = 5", "5", DisplayName = "a number, to one that takes an index and an Object")]
    [DataRow("h As New TakesObject, v As Long", "h = v", "v", DisplayName = "a Long variable, to one that takes an Object")]
    [DataRow("h As New TakesObject, v As Double", "h = v", "v", DisplayName = "a Double, to one that takes an Object")]
    [DataRow("h As New TakesObject, v As Byte", "h = v", "v", DisplayName = "a Byte, to one that takes an Object")]
    [DataRow("h As New TakesObject, v As Currency", "h = v", "v", DisplayName = "a Currency, to one that takes an Object")]
    [DataRow("h As New TakesObject, v As String", "h = v", "v", DisplayName = "a String, to one that takes an Object")]
    [DataRow("h As New TakesObject, v As Boolean", "h = v", "v", DisplayName = "a Boolean, to one that takes an Object")]
    [DataRow("h As New TakesLong, a() As Long", "h = a", "a", DisplayName = "a dynamic array, to one that takes a Long")]
    [DataRow("h As New TakesLong, v() As Double", "h = v", "v", DisplayName = "a dynamic Double array, to one that takes a Long")]
    [DataRow("h As New TakesLong, v() As Variant", "h = v", "v", DisplayName = "a dynamic Variant array, to one that takes a Long")]
    [DataRow("h As New TakesLong, v(1) As Long", "h = v", "v", DisplayName = "a fixed-size array, to one that takes a Long")]
    [DataRow("h As New TakesDouble, v() As Integer", "h = v", "v", DisplayName = "a dynamic Integer array, to one that takes a Double")]
    public async Task ALetToAnObjectVariable_OfAValueItsDefaultPropertyLetCannotTake_IsATypeMismatchAtTheValue(string declarations, string assignment, string value)
    {
        var error = (await ModelAsync(Takers, Assigning(declarations, assignment))).CompileErrors.Single();

        Assert.AreEqual((int)VBCompileErrorId.TypeMismatch, error.ErrorId);
        Assert.AreEqual(assignment.LastIndexOf(value, StringComparison.Ordinal), error.Location.Range.Start.Character);
    }

    // what MS-VBA compiles (recorded in Excel 16.0.20625), whatever it raises when it runs.
    [TestMethod]
    [DataRow("o As Object", "o = 5", DisplayName = "a number, late bound")]
    [DataRow("p As Object", "p(1) = 5", DisplayName = "a number, late bound, with an index")]
    [DataRow("v As Variant", "v = 5", DisplayName = "a number, to a Variant")]
    [DataRow("h As New TakesVariant", "h = 5", DisplayName = "As Variant, a number")]
    [DataRow("h As New TakesVariant", "h = \"abc\"", DisplayName = "As Variant, text")]
    [DataRow("h As New TakesVariant", "h = Empty", DisplayName = "As Variant, Empty")]
    [DataRow("h As New TakesVariant", "h = CVErr(2042)", DisplayName = "As Variant, an error value")]
    [DataRow("h As New TakesVariant, a As Variant", "h = a", DisplayName = "As Variant, a Variant that may hold an array")]
    [DataRow("h As New TakesVariant", "h = Null", DisplayName = "As Variant, Null")]
    [DataRow("h As New TakesVariant, n As New Num", "h = n", DisplayName = "As Variant, an object")]
    [DataRow("h As New TakesLong", "h = 5", DisplayName = "As Long, a number")]
    [DataRow("h As New TakesLong", "h = \"abc\"", DisplayName = "As Long, text")]
    [DataRow("h As New TakesLong", "h = Empty", DisplayName = "As Long, Empty")]
    [DataRow("h As New TakesLong", "h = CVErr(2042)", DisplayName = "As Long, an error value")]
    [DataRow("h As New TakesLong, a As Variant", "h = a", DisplayName = "As Long, a Variant that may hold an array")]
    [DataRow("h As New TakesLong", "h = Null", DisplayName = "As Long, Null")]
    [DataRow("h As New TakesLong, n As New Num", "h = n", DisplayName = "As Long, an object")]
    [DataRow("h As New TakesLong, b() As Byte", "h = b", DisplayName = "As Long, a dynamic Byte array")]
    public async Task ALetThroughADefaultProperty_OfAValueMsVbaTakes_Compiles(string declarations, string assignment)
        => Assert.IsEmpty((await ModelAsync(Takers, Assigning(declarations, assignment))).CompileErrors);

    // as the property named is given it, and the same Let late bound (recorded in Excel 16.0.20625).
    [TestMethod]
    public async Task ALetOfAnObject_ThroughADefaultPropertyThatTakesAnObject_Compiles()
        => Assert.IsEmpty((await ModelAsync(Takers, Assigning("h As New TakesObject, n As New Num", "h = n"))).CompileErrors);

    [TestMethod]
    public async Task ALetToAVariantThatHoldsAnObject_ReplacesTheObject()
        => await AssertInBothEnginesAsync(Program("Dim V As Variant", "Set V = Q.Item", "V = 5", "Debug.Print TypeName(V) & Q.Item.Value"), "Integer0");

    // a class that counts the calls of its members, each with a parameter of the type, or with an index that is a Long.
    private static (string Name, string Source) Counted(string type)
        => ("Counted", ClassModule("Counted", "Option Explicit", "Public Hits As Long",
            $"Public Property Get V() As {type}", "Attribute V.VB_UserMemId = 0", "End Property",
            $"Public Property Let V(ByVal n As {type})", "Attribute V.VB_UserMemId = 0", "Hits = Hits + 1", "End Property",
            "Public Property Get P(ByVal i As Long) As Long", "Hits = Hits + 1", "End Property",
            "Public Property Let P(ByVal i As Long, ByVal n As Long)", "Hits = Hits + 1", "End Property",
            $"Public Sub ByV(ByVal n As {type})", "Hits = Hits + 1", "End Sub",
            $"Public Sub ByR(ByRef n As {type})", "Hits = Hits + 1", "End Sub"));

    // h is a Counted and o the same object late-bound; v is a Variant that holds Null. What the statement raises, and how often a member was entered
    // (recorded in Excel 16.0.20625: late-bound, the object's IDispatch converts the Null to no type).
    [TestMethod]
    [DataRow("Long", "o = Null", "13 0", DisplayName = "late-bound, the default property, As Long")]
    [DataRow("Double", "o = Null", "13 0", DisplayName = "late-bound, the default property, As Double")]
    [DataRow("String", "o = Null", "13 0", DisplayName = "late-bound, the default property, As String")]
    [DataRow("Boolean", "o = Null", "13 0", DisplayName = "late-bound, the default property, As Boolean")]
    [DataRow("Date", "o = Null", "13 0", DisplayName = "late-bound, the default property, As Date")]
    [DataRow("Long", "o.V = Null", "13 0", DisplayName = "late-bound, a property by name")]
    [DataRow("Long", "With o: .V = Null: End With", "13 0", DisplayName = "late-bound, in a With block")]
    [DataRow("Long", "o.P(Null) = 1", "13 0", DisplayName = "late-bound, the index of a Property Let")]
    [DataRow("Long", "o.P(1) = Null", "13 0", DisplayName = "late-bound, the value of an indexed Property Let")]
    [DataRow("Long", "x = o.P(Null)", "13 0", DisplayName = "late-bound, the index of a Property Get")]
    [DataRow("Long", "o.ByV Null", "13 0", DisplayName = "late-bound, a ByVal argument")]
    [DataRow("Long", "o.ByV v", "13 0", DisplayName = "late-bound, a ByVal argument that is a Variant")]
    [DataRow("Long", "o.ByR Null", "13 0", DisplayName = "late-bound, a ByRef argument")]
    [DataRow("Long", "o.ByR v", "13 0", DisplayName = "late-bound, a ByRef argument that is a Variant")]
    [DataRow("String", "o.ByV Null", "13 0", DisplayName = "late-bound, a String argument")]
    [DataRow("Long", "h = Null", "94 0", DisplayName = "early-bound, the default property")]
    [DataRow("Long", "h.V = Null", "94 0", DisplayName = "early-bound, a property by name")]
    [DataRow("Long", "x = h.P(Null)", "94 0", DisplayName = "early-bound, an index")]
    [DataRow("Long", "h.ByV Null", "94 0", DisplayName = "early-bound, an argument")]
    [DataRow("Variant", "o = Null", "0 1", DisplayName = "late-bound, to a Variant")]
    [DataRow("Long", "o = \"abc\"", "13 0", DisplayName = "late-bound, text to a Long")]
    [DataRow("Long", "o = CVErr(2042)", "13 0", DisplayName = "late-bound, an error value to a Long")]
    public async Task ANullGivenLateBound_ToAParameterThatTakesNone_IsATypeMismatch(string type, string statement, string expected)
    {
        var program = StandardModule("Program", "Option Explicit", "Public Sub Main()",
            "Dim h As New Counted, o As Object, v As Variant, x As Variant", "Set o = h: v = Null", "On Error Resume Next", statement,
            "Debug.Print Err.Number & \" \" & h.Hits", "End Sub");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var output = await RunAsync([Counted(type)], program, engine);
            Assert.AreEqual(expected, string.Join(" | ", output), engine.ToString());
        }
    }
}
