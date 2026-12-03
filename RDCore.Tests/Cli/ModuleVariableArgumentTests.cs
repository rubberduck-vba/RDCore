using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A variable of a module is a variable like a local one (MS-VBAL §5.3.1.11, §5.6.13): what a call or an index of a local variable is refused for, it is
/// refused for a variable declared at the top of the module. Excel-verified: oracle module-variable-arguments M1-M8.
/// </summary>
[TestClass]
public sealed class ModuleVariableArgumentTests
{
    private static string Module(string declaration, string body)
        => string.Join("\r\n",
            "Attribute VB_Name = \"Program\"",
            "Option Explicit",
            declaration,
            "Public Sub Main()",
            body,
            "End Sub",
            "Private Sub F(y As Integer)",
            "End Sub") + "\r\n";

    private static async Task<string> ErrorsOfAsync(string declaration, string body)
        => string.Join(" / ", await LoadErrorsAsync([], Module(declaration, body)));

    [TestMethod]
    [DataRow("Private x As Long", "F x", DisplayName = "a variable of the module")]
    [DataRow("", "Dim x As Long: F x", DisplayName = "a local variable (control)")]
    public async Task AVariable_GivenByRefToAParameterOfAnotherType_IsAByRefArgumentTypeMismatch(string declaration, string body)
        => StringAssert.Contains(await ErrorsOfAsync(declaration, body), "ByRef argument type mismatch");

    [TestMethod]
    [DataRow("Private s As String", "Debug.Print s(1)", "Expected array", DisplayName = "a String variable of the module, indexed")]
    [DataRow("", "Dim s As String: Debug.Print s(1)", "Expected array", DisplayName = "a String local variable, indexed (control)")]
    [DataRow("Private a(2) As Long", "Debug.Print a(1, 2)", "Wrong number of dimensions", DisplayName = "an array of the module, indexed by too many subscripts")]
    [DataRow("", "Dim a(2) As Long: Debug.Print a(1, 2)", "Wrong number of dimensions", DisplayName = "an array local variable, indexed by too many subscripts (control)")]
    [DataRow("Private Const K As Long = 1", "Debug.Print K(1)", "Expected array", DisplayName = "a constant of the module, indexed")]
    [DataRow("Private Enum E\r\n    A = 1\r\nEnd Enum", "Debug.Print A(1)", "Expected array", DisplayName = "a member of an Enum, indexed")]
    public async Task AVariable_IndexedAgainstItsDeclaration_IsACompileError(string declaration, string body, string message)
        => StringAssert.Contains(await ErrorsOfAsync(declaration, body), message);
}
