using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// Reading a property's own name where the property has no <c>Property Get</c>: inside its own <c>Property Let</c> the name is the property, which has no
/// value to give (<strong>MS-VBAL §5.3.1.7</strong>).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.7 Property Declarations")]
public sealed class PropertyOwnNameReadTests
{
    private static readonly string Program = ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "End Sub");

    private static Task<string[]> LoadAsync(params string[] classBody)
        => ModuleWorkspace.LoadErrorsAsync([("C1", ModuleWorkspace.ClassModule("C1", classBody))], Program);

    // Excel 16.0.20625: Compile error: Invalid use of property, at X
    [TestMethod]
    public async Task ALetOnlyPropertysOwnName_GivenToAVariant_InItsPropertyLet_IsAnInvalidUseOfProperty()
    {
        var errors = await LoadAsync(
            "Public Property Let X(ByVal v As Long)",
            "Dim w As Variant",
            "If v < 0 Then w = X",
            "End Property");

        StringAssert.StartsWith(Assert.ContainsSingle(errors), "Invalid use of property");
    }

    // Excel 16.0.20625: the same form; a Property Set beside the Let gives the name no value either.
    [TestMethod]
    public async Task APropertyWithALetAndASet_AndNoGet_HasNoValueInItsPropertyLetEither()
    {
        var errors = await LoadAsync(
            "Public Property Let X(ByVal v As Long)",
            "Dim w As Variant",
            "If v < 0 Then w = X",
            "End Property",
            "Public Property Set X(ByVal v As Object)",
            "End Property");

        StringAssert.StartsWith(Assert.ContainsSingle(errors), "Invalid use of property");
    }

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ANameThatHasAValue_IsStillReadIntoAVariant(VBExecutionEngine engine)
    {
        var source = ModuleWorkspace.ClassModule("C1",
            "Private m As Long",
            "Public Property Get X() As Long",
            "Dim w As Variant",
            "X = 1", "w = X", "Debug.Print \"Get \" & w",
            "End Property",
            "Public Property Let X(ByVal v As Long)",
            "Dim w As Variant",
            "m = v", "w = X", "Debug.Print \"Let \" & w",
            "End Property",
            "Public Function F() As Long",
            "Dim w As Variant",
            "F = 2", "w = F", "Debug.Print \"Function \" & w",
            "End Function",
            "Public Property Let Y(ByVal v As Long)",
            "Dim X As Long, w As Variant",
            "X = v", "w = X", "Debug.Print \"local \" & w",
            "End Property");
        var program = ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()", "Dim c As New C1, n As Long", "c.X = 5", "n = c.F", "c.Y = 3", "End Sub");

        var printed = string.Join(" | ", await ModuleWorkspace.RunAsync([("C1", source)], program, engine));

        // the Let's own read goes through the Get, which prints first.
        Assert.AreEqual("Get 1 | Let 1 | Function 2 | local 3", printed, $"printed: {printed}");
    }

    // Excel 16.0.20625: a Let-only property read through an Object compiles.
    [TestMethod]
    public async Task ALetOnlyProperty_ReadThroughAnObject_Compiles()
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync(
            [("C1", ModuleWorkspace.ClassModule("C1", "Public Property Let X(ByVal v As Long)", "End Property"))],
            ModuleWorkspace.StandardModule("Program", "Public Sub Main()", "Dim o As Object, w As Variant", "Set o = New C1", "w = o.X", "End Sub"));

        Assert.IsEmpty(errors, string.Join(" / ", errors));
    }

    // VBA's own French text of the error.
    [TestMethod]
    public void InvalidUseOfProperty_InFrench_IsVbasOwnText()
        => Assert.AreEqual("Utilisation incorrecte de la propriété", RDCore.Runtime.LanguageCore.Exceptions.ResourceManager
            .GetString("VBCompileError_InvalidUseOfProperty", System.Globalization.CultureInfo.GetCultureInfo("fr")));
}
