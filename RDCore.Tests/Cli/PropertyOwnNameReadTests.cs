using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// Reading a property's own name where the property has no <c>Property Get</c>: inside its own <c>Property Let</c> or <c>Property Set</c> the name is the
/// property, which has no value to give (<strong>MS-VBAL §5.3.1.7</strong>).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.7 Property Declarations")]
public sealed class PropertyOwnNameReadTests
{
    private static readonly string Empty = ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub");

    private static async Task AssertInvalidUseOfPropertyAsync(string[] classBody)
    {
        var model = await ModuleWorkspace.ModelAsync([("C1", ModuleWorkspace.ClassModule("C1", classBody))], Empty, "C1");

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.InvalidUseOfProperty }, model.CompileErrors.Select(error => error.ErrorId).ToArray(),
            string.Join(" / ", model.CompileErrors.Select(error => error.ErrorId)));
    }

    private static string[] Let(params string[] statements)
        => ["Public Event E(ByVal v As Variant)", "Public Property Let X(ByVal v As Long)", "Dim n As Long, w As Variant, a(1) As Variant",
            .. statements, "End Property"];

    // Excel 16.0.20625: Compile error: Invalid use of property, at X - each of these; at .X through Me.
    [TestMethod]
    [DataRow("If v < 0 Then w = X", DisplayName = "into a Variant")]
    [DataRow("If v < 0 Then n = X", DisplayName = "into a Long")]
    [DataRow("If v < 0 Then w = X + 1", DisplayName = "as an operand")]
    [DataRow("If v < 0 Then w = CStr(X)", DisplayName = "as an argument")]
    [DataRow("If v < 0 Then w = Me.X", DisplayName = "through Me")]
    [DataRow("If v < 0 Then RaiseEvent E(X)", DisplayName = "raised with an event")]
    [DataRow("If v < 0 Then Let a(0) = X", DisplayName = "into an element of an array")]
    public Task ALetOnlyPropertysOwnName_WhereItsValueIsRead_IsOneInvalidUseOfProperty(string statement)
        => AssertInvalidUseOfPropertyAsync(Let(statement));

    // Excel 16.0.20625: Compile error: Invalid use of property, at X - each of these.
    [TestMethod]
    [DataRow("If v < 0 Then Debug.Print X", DisplayName = "printed")]
    [DataRow("If v < 0 Then w = (X)", DisplayName = "in parentheses")]
    [DataRow("If v < 0 Then a(X) = 1", DisplayName = "as a subscript on the left")]
    [DataRow("If v < 0 Then ReDim b(X)", DisplayName = "as a bound of a ReDim")]
    [DataRow("If X Then n = 1", DisplayName = "as a condition")]
    [DataRow("Select Case X : Case 1 : End Select", DisplayName = "selected on")]
    [DataRow("For n = 1 To X : Next", DisplayName = "as the end of a For")]
    [DataRow("If v < 0 Then w = X(0)", DisplayName = "with an argument list")]
    public Task ALetOnlyPropertysOwnName_WhereAStatementTakesIt_IsOneInvalidUseOfProperty(string statement)
        => AssertInvalidUseOfPropertyAsync(Let(statement));

    // Excel 16.0.20625: Compile error: Invalid use of property, at O.
    [TestMethod]
    [DataRow("If v Is Nothing Then w = O.Count", DisplayName = "a member of it")]
    [DataRow("With O : End With", DisplayName = "as the object of a With")]
    public Task ASetOnlyPropertysOwnName_WhereItsValueIsRead_IsOneInvalidUseOfProperty(string statement)
        => AssertInvalidUseOfPropertyAsync(["Public Property Set O(ByVal v As Object)", "Dim w As Variant", statement, "End Property"]);

    // one error, though the value would be refused again around the name. Excel 16.0.20625 refuses the first two at X; it has not been asked the third.
    [TestMethod]
    [DataRow("If v < 0 Then n = (X)", DisplayName = "in parentheses, into a Long")]
    [DataRow("If v < 0 Then n = X(0)", DisplayName = "with an argument list, into a Long")]
    [DataRow("If v < 0 Then w = (X) + 1", DisplayName = "in parentheses, as an operand")]
    public Task APropertysOwnName_WrappedWhereItsValueIsRefused_IsStillOneError(string statement)
        => AssertInvalidUseOfPropertyAsync(Let(statement));

    // cscript reads the name as Empty, with no error.
    [TestMethod]
    public async Task InVBScript_APropertysOwnName_IsNoInvalidUseOfProperty()
    {
        var source = ModuleWorkspace.ClassModule("C1", "Public Property Let X(v)", "Dim w", "If v < 0 Then w = X", "End Property");

        var model = await ModuleWorkspace.ModelAsync([("C1", source)], Empty, "C1", SupportedLanguages.VBScript);

        Assert.IsEmpty(model.CompileErrors, string.Join(" / ", model.CompileErrors.Select(error => error.ErrorId)));
    }

    // Excel 16.0.20625: Compile error: Invalid use of property, at O.
    [TestMethod]
    public Task ASetOnlyPropertysOwnName_ReadInItsPropertySet_IsOneInvalidUseOfProperty()
        => AssertInvalidUseOfPropertyAsync(
            ["Public Property Set O(ByVal v As Object)", "Dim w As Object", "If v Is Nothing Then Set w = O", "End Property"]);

    // Excel 16.0.20625: Compile error: Invalid use of property, at X.
    [TestMethod]
    public Task APropertyWithALetAndASet_AndNoGet_HasNoValueInItsPropertyLetEither()
        => AssertInvalidUseOfPropertyAsync(
            ["Public Property Let X(ByVal v As Variant)", "Dim w As Variant", "If IsNull(v) Then w = X", "End Property",
                "Public Property Set X(ByVal v As Object)", "End Property"]);

    // Excel 16.0.20625: Compile error: Invalid use of property, at X.
    [TestMethod]
    [DataRow("If v < 0 Then w = X", DisplayName = "by its name")]
    [DataRow("If v < 0 Then w = Program.X", DisplayName = "through the module's name, where Excel has not been asked")]
    public async Task AStandardModulesLetOnlyProperty_ReadInItsPropertyLet_IsOneInvalidUseOfProperty(string statement)
    {
        var program = ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()", "End Sub", "Public Property Let X(ByVal v As Long)", "Dim w As Variant", statement, "End Property");

        var model = await ModuleWorkspace.ModelAsync([], program);

        CollectionAssert.AreEqual(new[] { (int)VBCompileErrorId.InvalidUseOfProperty }, model.CompileErrors.Select(error => error.ErrorId).ToArray());
    }

    private static readonly (string, string) Valid = ("C1", ModuleWorkspace.ClassModule("C1",
        "Private m As Long",
        "Public Trail As String",
        "Public Property Let R(ByVal v As Long)",
        "If v > 0 Then", "Trail = Trail & \"R\" & v & \" \"", "R = v - 1", "End If",
        "End Property",
        "Public Property Let G(ByVal v As Long)",
        "Dim w As Variant",
        "m = v", "w = G", "Trail = Trail & \"G\" & w & \" \"", "w = Me.G", "Trail = Trail & \"Me\" & w & \" \"",
        "End Property",
        "Public Property Get G() As Long",
        "G = m",
        "End Property",
        "Public Property Let L(ByVal v As Long)",
        "Dim R As Long, w As Variant",
        "R = v", "w = R", "Trail = Trail & \"local\" & w & \" \"",
        "End Property",
        "Public Property Let P(ByVal R As Long)",
        "Dim w As Variant",
        "w = R", "Trail = Trail & \"parameter\" & w & \" \"",
        "End Property",
        "Public Function F() As Long",
        "Dim w As Variant",
        "F = 2", "w = F", "Trail = Trail & \"F\" & w",
        "End Function"));

    private static readonly string UsesValid = ModuleWorkspace.StandardModule("Program",
        "Public Sub Main()", "Dim c As New C1, n As Long", "c.R = 2", "c.G = 3", "c.L = 4", "c.P = 5", "n = c.F", "Debug.Print c.Trail", "End Sub");

    [TestMethod]
    public async Task ANameThatIsAssigned_OrHasAValue_IsNoErrorToTheAnalysis()
    {
        var model = await ModuleWorkspace.ModelAsync([Valid], UsesValid, "C1");

        Assert.IsEmpty(model.CompileErrors, string.Join(" / ", model.CompileErrors.Select(error => error.ErrorId)));
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ANameThatIsAssigned_OrHasAValue_Runs(VBExecutionEngine engine)
    {
        var printed = string.Join(" | ", await ModuleWorkspace.RunAsync([Valid], UsesValid, engine));

        Assert.AreEqual("R2 R1 G3 Me3 local4 parameter5 F2", printed, $"printed: {printed}");
    }

    // Excel 16.0.20625: a Let-only property read through an Object compiles.
    [TestMethod]
    public async Task ALetOnlyProperty_ReadThroughAnObject_Compiles()
    {
        var program = ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "Dim o As Object, w As Variant", "Set o = New C1", "w = o.X", "End Sub");
        var source = ModuleWorkspace.ClassModule("C1", "Public Property Let X(ByVal v As Long)", "Dim o As Object, w As Variant", "w = o.X", "End Property");

        var errors = await ModuleWorkspace.LoadErrorsAsync([("C1", source)], program);

        Assert.IsEmpty(errors, string.Join(" / ", errors));
    }

    // Excel 16.0.20625: Kind.KindA compiles in Property Let Kind where the class itself declares the Enum Kind. A Private Enum, and a standard module's own,
    // where Excel has not been asked.
    [TestMethod]
    [DataRow("Public", "Kind", DisplayName = "the class's own Public Enum")]
    [DataRow("Private", "Long", DisplayName = "the class's own Private Enum, where Excel has not been asked")]
    public async Task AnEnumOfTheClass_WithThePropertysName_StillQualifiesItsConstants(string access, string parameterType)
    {
        var source = ModuleWorkspace.ClassModule("C1", $"{access} Enum Kind", "KindA = 1", "End Enum",
            $"Public Property Let Kind(ByVal v As {parameterType})", "Dim w As Variant", "If v < 0 Then w = Kind.KindA", "End Property");

        var model = await ModuleWorkspace.ModelAsync([("C1", source)], Empty, "C1");

        Assert.IsEmpty(model.CompileErrors, string.Join(" / ", model.CompileErrors.Select(error => error.ErrorId)));
    }

    [TestMethod]
    public async Task AStandardModulesOwnEnum_WithThePropertysName_StillQualifiesItsConstants()
    {
        var program = ModuleWorkspace.StandardModule("Program", "Public Enum Kind", "KindA = 1", "End Enum", "Public Sub Main()", "End Sub",
            "Public Property Let Kind(ByVal v As Long)", "Dim w As Variant", "If v < 0 Then w = Kind.KindA", "End Property");

        var errors = await ModuleWorkspace.LoadErrorsAsync([], program);

        Assert.IsEmpty(errors, string.Join(" / ", errors));
    }

    // Excel 16.0.20625: M1.Kind.KindA compiles in M1's own Property Let Kind, beside its Enum Kind; here the module is Program.
    [TestMethod]
    public async Task AStandardModulesOwnEnum_BehindTheModulesName_StillQualifiesItsConstants()
    {
        var program = ModuleWorkspace.StandardModule("Program", "Public Enum Kind", "KindA = 1", "End Enum", "Public Sub Main()", "End Sub",
            "Public Property Let Kind(ByVal v As Long)", "Dim w As Variant", "If v < 0 Then w = Program.Kind.KindA", "End Property");

        var errors = await ModuleWorkspace.LoadErrorsAsync([], program);

        Assert.IsEmpty(errors, string.Join(" / ", errors));
    }

    // the same name with no constant after it is the property, where Excel has not been asked.
    [TestMethod]
    public async Task APropertysOwnName_BehindItsModulesName_BesideAnEnumOfTheName_IsStillOneInvalidUseOfProperty()
    {
        var program = ModuleWorkspace.StandardModule("Program", "Public Enum Kind", "KindA = 1", "End Enum", "Public Sub Main()", "End Sub",
            "Public Property Let Kind(ByVal v As Long)", "Dim w As Variant", "If v < 0 Then w = Program.Kind", "End Property");

        var errors = await ModuleWorkspace.LoadErrorsAsync([], program);

        StringAssert.Contains(Assert.ContainsSingle(errors), RDCore.Runtime.LanguageCore.Exceptions.VBCompileError_InvalidUseOfProperty);
    }

    // Excel 16.0.20625: Compile error: Invalid use of property, at Kind.
    [TestMethod]
    public Task AnEnumOfAnotherModule_WithThePropertysName_IsAnInvalidUseOfProperty()
        => AssertOneInvalidUseOfPropertyOfTheWorkspaceAsync(
            ModuleWorkspace.ClassModule("C1", "Public Property Let Kind(ByVal v As Long)", "Dim w As Variant", "If v < 0 Then w = Kind.KindA", "End Property"),
            ("M1", ModuleWorkspace.StandardModule("M1", "Public Enum Kind", "KindA = 1", "End Enum")));

    // Excel 16.0.20625: Compile error: Invalid use of property, at Tools.
    [TestMethod]
    public Task AModule_WithThePropertysName_IsAnInvalidUseOfProperty()
        => AssertOneInvalidUseOfPropertyOfTheWorkspaceAsync(
            ModuleWorkspace.ClassModule("C1", "Public Property Set Tools(ByVal v As Object)", "If v Is Nothing Then Tools.Note", "End Property"),
            ("Tools", ModuleWorkspace.StandardModule("Tools", "Public Sub Note()", "End Sub")));

    private static async Task AssertOneInvalidUseOfPropertyOfTheWorkspaceAsync(string classSource, (string, string) module)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([("C1", classSource)], [module], Empty);

        StringAssert.Contains(Assert.ContainsSingle(errors), RDCore.Runtime.LanguageCore.Exceptions.VBCompileError_InvalidUseOfProperty);
    }

    // VBA's own French text of the error.
    [TestMethod]
    public void InvalidUseOfProperty_InFrench_IsVbasOwnText()
        => Assert.AreEqual("Utilisation incorrecte de la propriété", RDCore.Runtime.LanguageCore.Exceptions.ResourceManager
            .GetString("VBCompileError_InvalidUseOfProperty", System.Globalization.CultureInfo.GetCultureInfo("fr")));
}
