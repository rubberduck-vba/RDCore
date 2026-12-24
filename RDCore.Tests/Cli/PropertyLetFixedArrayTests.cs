using System.Globalization;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An array declared with fixed dimensions is not given to the array parameter of a <c>Property Let</c>, whatever its element type: MS-VBA refuses it when
/// compiling (recorded in Excel 16.0.20625), where it assigns the same array to a resizable array variable, and where late bound it runs.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
[TestCategory("MS-VBAL 5.3.1.7 Property Declarations")]
public sealed class PropertyLetFixedArrayTests
{
    private static readonly (string, string)[] Classes =
    [
        ("OrderLine", ClassModule("OrderLine", "Public Id As Long")),
        ("Holder", ClassModule("Holder",
            "Public Seen As Long",
            "Public Property Let P(a() As Long)",
            "End Property",
            "Public Property Get Items() As OrderLine()",
            "End Property",
            "Public Property Let Items(v() As OrderLine)",
            "    Debug.Print UBound(v)",
            "End Property",
            "Public Property Let Anything(ByVal v As Variant)",
            "    Debug.Print UBound(v)",
            "End Property",
            "Public Sub Fill(a() As Long)",
            "    a(0) = 9",
            "End Sub",
            "Public Property Let Numbered(ByVal i As Long, a() As Long)",
            "End Property",
            "Public Property Let Kept(a() As Long)",
            "    Seen = a(0)",
            "End Property")),
        ("IHolder", ClassModule("IHolder",
            "Public Property Let P(a() As Long)",
            "End Property")),
        ("Sink", ClassModule("Sink",
            "Public Property Let Value(a() As Long)",
            "Attribute Value.VB_UserMemId = 0",
            "End Property")),
        ("Keeper", ClassModule("Keeper",
            "Public Property Get Items() As Long()",
            "    Dim f(1) As Long",
            "    f(0) = 7",
            "    Items = f",
            "End Property",
            "Public Property Let Items(v() As Long)",
            "End Property")),
    ];

    private static string Program(params string[] body)
        => StandardModule("Program",
            ["Option Explicit", "Public Sub Main()", .. body, "End Sub", "Public Property Let Total(a() As Long)", "End Property"]);

    private static async Task AssertPrintsAsync(string program, params string[] expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            CollectionAssert.AreEqual(expected, await RunAsync(Classes, program, engine), engine.ToString());
        }
    }

    [TestMethod]
    [DataRow("Dim f(1) As Long, h As New Holder", "h.P = f", "f", DisplayName = "a property that has no Property Get")]
    [DataRow("Dim a(0 To 1) As OrderLine, p As New Holder", "p.Items = a", "a", DisplayName = "an array of objects, to a property that has a Property Get")]
    [DataRow("Dim f(1) As Integer, h As New Holder", "h.P = f", "f", DisplayName = "an array of another element type")]
    [DataRow("Dim f(1) As Long", "Total = f", "f", DisplayName = "a property of a standard module, by its name")]
    [DataRow("Dim f(1) As Long", "Program.Total = f", "f", DisplayName = "a property of a standard module, through the module")]
    [DataRow("Dim f(1) As Long, h As New Holder", "h.Numbered(1) = f", "f", DisplayName = "a property that has an index")]
    [DataRow("Dim f(1) As Long, i As IHolder", "i.P = f", "f", DisplayName = "a property reached through an interface")]
    [DataRow("Dim f(1) As Long, h As New Sink", "h = f", "f", DisplayName = "the default property of an object")]
    [DataRow("Dim f(1) As Long, h As New Holder ;; With h", ".P = f ;; End With", "f", DisplayName = "a property of the object of a With block")]
    public async Task AFixedSizeArray_AssignedToAnArrayPropertyLet_CannotBeAssigned_AtTheValue(string declarations, string assignment, string value)
    {
        var program = Program([.. declarations.Split(" ;; "), .. assignment.Split(" ;; ")]);

        var model = await ModelAsync(Classes, program);

        var error = model.CompileErrors.Single();
        Assert.AreEqual((int)VBCompileErrorId.CantAssignToArray, error.ErrorId);
        Assert.AreEqual(value, error.Verbose);
        var statement = assignment.Split(" ;; ")[0];
        var lines = program.Split("\r\n");
        var line = Array.IndexOf(lines, statement);
        var column = statement.LastIndexOf(value, StringComparison.Ordinal);
        Assert.AreEqual((line, column), (error.Location.Range.Start.Line, error.Location.Range.Start.Character));
    }

    [TestMethod]
    [DataRow("Dim v As Variant, h As New Holder ;; h.P = v", DisplayName = "a Variant that may hold an array")]
    [DataRow("Dim f(1) As Long, o As Object ;; o.P = f", DisplayName = "a fixed-size array, late bound")]
    [DataRow("Dim d() As Long, h As New Sink ;; h = d", DisplayName = "a dynamic array, to the default property of an object")]
    public async Task AnAssignmentToAPropertyLet_WhoseArgumentIsNotKnownToBeRefused_Compiles(string body)
        => Assert.IsEmpty((await ModelAsync(Classes, Program(body.Split(" ;; ")))).CompileErrors);

    [TestMethod]
    public async Task AnArrayParameter_GivenOnToAnArrayPropertyLet_Compiles()
    {
        var program = StandardModule("Program",
            "Option Explicit",
            "Private Sub Give(ByRef a() As Long)",
            "    Dim h As New Holder",
            "    h.P = a",
            "End Sub",
            "Public Sub Main()",
            "    Dim f(1) As Long",
            "    Give f",
            "End Sub");

        Assert.IsEmpty((await ModelAsync(Classes, program)).CompileErrors);
    }

    [TestMethod]
    public async Task ASetOfAnArrayPropertyLet_IsNotReportedAsAnAssignmentToAnArray()
    {
        var errors = (await ModelAsync(Classes, Program("Dim f(1) As Long, h As New Holder", "Set h.P = f"))).CompileErrors;

        Assert.IsNotEmpty(errors);
        Assert.IsFalse(errors.Any(error => error.ErrorId == (int)VBCompileErrorId.CantAssignToArray));
    }

    [TestMethod]
    public async Task AFixedSizeArray_IsAssignedToAnArrayPropertyLet_LateBound()
        => await AssertPrintsAsync(Program(
            "Dim f(1) As Long, h As New Holder, o As Object",
            "f(0) = 7",
            "Set o = h",
            "o.Kept = f",
            "Debug.Print h.Seen"), "7");

    [TestMethod]
    public async Task AFixedSizeArray_IsTheResultOfAPropertyGet_AssignedByItsName()
        => await AssertPrintsAsync(Program(
            "Dim k As New Keeper, d() As Long",
            "d = k.Items",
            "Debug.Print d(0)"), "7");

    [TestMethod]
    public async Task ADynamicArray_IsAssignedToAnArrayPropertyLet()
        => await AssertPrintsAsync(Program(
            "Dim d() As OrderLine, p As New Holder",
            "ReDim d(1)",
            "p.Items = d"), "1");

    [TestMethod]
    public async Task AFixedSizeArray_IsAssignedToAVariantPropertyLet()
        => await AssertPrintsAsync(Program(
            "Dim a(0 To 1) As OrderLine, p As New Holder",
            "p.Anything = a"), "1");

    [TestMethod]
    public async Task AFixedSizeArray_IsAssignedToADynamicArrayVariable()
        => await AssertPrintsAsync(Program(
            "Dim f(1) As Long, d() As Long",
            "f(0) = 7",
            "d = f",
            "Debug.Print d(0)"), "7");

    [TestMethod]
    public async Task AFixedSizeArray_IsPassedByReferenceToASub()
        => await AssertPrintsAsync(Program(
            "Dim f(1) As Long, h As New Holder",
            "h.Fill f",
            "Debug.Print f(0)"), "9");

    [TestMethod]
    public void CantAssignToArray_InFrench_IsVbasText()
        => Assert.AreEqual("Impossible d'affecter à un tableau", RDCore.Runtime.LanguageCore.Exceptions.ResourceManager.GetString(
            "VBCompileError_CantAssignToArray", CultureInfo.GetCultureInfo("fr")));
}
