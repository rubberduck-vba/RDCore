using RDCore.Runtime.LanguageCore;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.3.1.5</strong>: a <c>ParamArray</c> is an array, written <c>x()</c>. One written with neither <c>()</c> nor a type is the compile
/// error MS-VBA gives it, <em>ParamArray must be declared as an array of Variant</em> (observed in Excel).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.5 Parameter Lists")]
public sealed class ParamArrayDeclarationErrorTests
{
    // Excel row vbc00001-wording M06: Public Sub S(ParamArray x).
    [TestMethod]
    [DataRow("Public Sub S(ParamArray x)\r\nEnd Sub", DisplayName = "of a Sub")]
    [DataRow("Public Function F(ParamArray x)\r\nEnd Function", DisplayName = "of a Function")]
    [DataRow("Public Property Get P(ParamArray x)\r\nEnd Property", DisplayName = "of a Property Get")]
    [DataRow("Public Sub S(a As Long, ParamArray x)\r\nEnd Sub", DisplayName = "after another parameter")]
    public async Task AParamArrayWithoutParenthesesNorType_DoesNotCompile(string declaration)
    {
        var errors = await ModuleWorkspace.LoadErrorsAsync([], "Attribute VB_Name = \"Program\"\r\n" + declaration + "\r\n");

        var error = Assert.ContainsSingle(errors);
        StringAssert.Contains(error, Exceptions.VBCompileError_ParamArrayMustBeAnArrayOfVariant);
    }

    [TestMethod]
    [DataRow("x()", DisplayName = "x()")]
    [DataRow("x() As Variant", DisplayName = "x() As Variant")]
    [DataRow("x() As variant", DisplayName = "x() As variant")]
    public async Task AParamArrayOfVariant_CompilesAndTakesAnyNumberOfArguments(string parameter)
    {
        var printed = await ModuleWorkspace.RunAsync([], "Attribute VB_Name = \"Program\"\r\n"
            + $"Private Function Count(ParamArray {parameter}) As Long\r\n    Count = UBound(x) - LBound(x) + 1\r\nEnd Function\r\n"
            + "Public Sub Main()\r\n    Debug.Print Count()\r\n    Debug.Print Count(1, \"a\", 3)\r\nEnd Sub\r\n");

        CollectionAssert.AreEqual(new[] { "0", "3" }, printed);
    }

    // MS-VBAL §3.4: a branch that is not compiled is not part of the module.
    [TestMethod]
    public async Task AParamArrayWithoutParentheses_InABranchThatIsNotCompiled_IsNoError()
        => CollectionAssert.AreEqual(Array.Empty<string>(), await ModuleWorkspace.LoadErrorsAsync(
            [], "Attribute VB_Name = \"Program\"\r\n#If False Then\r\nPublic Sub S(ParamArray x)\r\nEnd Sub\r\n#End If\r\n"));
}
