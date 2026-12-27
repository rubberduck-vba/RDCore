using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Let</c> to an object whose class has a default property with a <c>Property Let</c> and no <c>Property Get</c> (<strong>MS-VBAL §5.4.3.8</strong>):
/// the <c>Property Let</c> is called, given arguments or none, however the object is reached. A read of the object has nothing to call.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
public sealed class LetOnlyDefaultPropertyTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("LetOnly", ClassModule("LetOnly", "Option Explicit", "Public Seen As String",
            "Public Property Let V(ByVal x As Variant)", "Attribute V.VB_UserMemId = 0", "Seen = TypeName(x)", "End Property")),
        ("LetOnlyAt", ClassModule("LetOnlyAt", "Option Explicit", "Public Seen As String",
            "Public Property Let V(ByVal i As Long, ByVal x As Variant)", "Attribute V.VB_UserMemId = 0", "Seen = i & \" \" & TypeName(x)", "End Property")),
        ("LetOnlyNumber", ClassModule("LetOnlyNumber", "Option Explicit", "Public Seen As String",
            "Public Property Let Di(ByVal i As Long, ByVal v As Double)", "Attribute Di.VB_UserMemId = 0", "Seen = i & \"=\" & v", "End Property")),
        ("Box", ClassModule("Box", "Option Explicit", "Public H As New LetOnly")),
        ("IShape", ClassModule("IShape", "Option Explicit",
            "Public Property Let V(ByVal x As Variant)", "Attribute V.VB_UserMemId = 0", "End Property")),
        ("Shape", ClassModule("Shape", "Option Explicit", "Implements IShape", "Public Seen As String",
            "Private Property Let IShape_V(ByVal x As Variant)", "Seen = TypeName(x)", "End Property")),
        ("Plain", ClassModule("Plain", "Option Explicit", "Public Tag As Long")),
    ];

    // oh and vh hold h, oat and vat hold at, and ish holds s.
    private static string Program(params string[] body) => StandardModule("Program", ["Option Explicit", "Private Trail As String", "Private K As LetOnlyNumber",
        "Private Function GBig() As Single", "Trail = Trail & \"B\"", "GBig = 3E+38", "End Function",
        "Private Function One() As Long", "Trail = Trail & \"1\"", "One = 1", "End Function",
        "Private Function GetK() As LetOnlyNumber", "Trail = Trail & \"K\"", "Set GetK = K", "End Function",
        "Public Sub Main()",
        "Dim h As New LetOnly, at As New LetOnlyAt, b As New Box, s As New Shape, ish As IShape, none As LetOnlyNumber",
        "Dim oh As Object, vh As Variant, oat As Object, vat As Variant, x As Variant",
        "Set K = New LetOnlyNumber", "Set oh = h", "Set vh = h", "Set oat = at", "Set vat = at", "Set ish = s",
        "On Error Resume Next", .. body, "End Sub"]);

    private static async Task AssertInBothEnginesAsync(string expected, string statement, string shown)
    {
        var program = Program([.. statement.Split(" ;; "), $"Debug.Print Err.Number & \" [\" & {shown} & \"]\""]);
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, string.Join(" | ", await RunAsync(Classes, program, engine)), engine.ToString());
        }
    }

    // each row is what MS-VBA does (observed in Excel): the error, and what the Property Let was given.
    [TestMethod]
    [DataRow("h = 5", "h.Seen", "0 [Integer]", DisplayName = "a variable of the class")]
    [DataRow("oh = 5", "h.Seen", "0 [Integer]", DisplayName = "an Object")]
    [DataRow("b.H = 5", "b.H.Seen", "0 [Integer]", DisplayName = "a public variable of an object")]
    [DataRow("With b ;; .H = \"x\" ;; End With", "b.H.Seen", "0 [String]", DisplayName = "a member of a With block")]
    [DataRow("ish = 5", "s.Seen", "0 [Integer]", DisplayName = "a variable of an interface, whose Property Let the object's class implements")]
    [DataRow("K(1) = 5", "K.Seen", "0 [1=5]", DisplayName = "a variable of the class, given an argument")]
    [DataRow("GetK()(1) = 5", "Trail & \";\" & K.Seen", "0 [K;1=5]", DisplayName = "what a function returns, given an argument")]
    [DataRow("oat(1) = 5", "at.Seen", "0 [1 Integer]", DisplayName = "an Object, given an argument")]
    [DataRow("vat(2) = 5", "at.Seen", "0 [2 Integer]", DisplayName = "a Variant, given an argument")]
    [DataRow("oat = 5", "at.Seen", "449 []", DisplayName = "an Object, not given the argument the Property Let takes")]
    [DataRow("none(GBig() * 10) = 1", "Trail", "6 [B]", DisplayName = "Nothing, given an argument that overflows")]
    public Task ALetToAnObjectWithALetOnlyDefaultProperty_CallsItsPropertyLet(string statement, string shown, string expected)
        => AssertInBothEnginesAsync(expected, statement, shown);

    // observed in Excel as well: a Variant is assigned the value itself.
    [TestMethod]
    public Task ALetToAVariantThatHoldsTheObject_ReplacesTheObject()
        => AssertInBothEnginesAsync("0 [Integer:]", "vh = 5", "TypeName(vh) & \":\" & h.Seen");

    // observed in Excel as well.
    [TestMethod]
    [DataRow("x = oh", "h.Seen", "450 []", DisplayName = "given no argument")]
    [DataRow("x = oat(1)", "at.Seen", "450 []", DisplayName = "given the argument the Property Let takes")]
    public Task ALetOnlyDefaultProperty_ReadThroughAnObjectVariable_IsError450(string statement, string shown, string expected)
        => AssertInBothEnginesAsync(expected, statement, shown);

    // MS-VBAL §5.4.3.8: the object is found to be Nothing once the arguments are evaluated.
    [TestMethod]
    public Task ALetToNothing_GivenAnArgument_IsError91AfterTheArgumentIsEvaluated()
        => AssertInBothEnginesAsync("91 [1]", "none(One()) = 1", "Trail");

    // the object the variable holds can take a value, so the value is given to it whatever it is.
    [TestMethod]
    public Task AnObjectWithNoDefaultMember_LetToAVariableThatHoldsTheObject_IsGivenToThePropertyLet()
        => AssertInBothEnginesAsync("0 [Plain]", "b.H = New Plain", "b.H.Seen");

    // CallByName assigns a public variable as the Let written in source does.
    [TestMethod]
    public Task ACallByNameLet_OfAVariableThatHoldsTheObject_CallsItsPropertyLet()
        => AssertInBothEnginesAsync("0 [Integer]", "Set b.H = h ;; CallByName b, \"H\", VbLet, 5", "b.H.Seen");

    // observed in Excel: "Invalid use of property".
    [TestMethod]
    public async Task ALetOnlyDefaultProperty_ReadGivenAnArgument_IsAnInvalidUseOfProperty()
    {
        var model = await ModelAsync(Classes, Program("x = at(1)"));

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.InvalidUseOfProperty }, model.CompileErrors.Select(error => error.ErrorId).ToArray());
    }
}
