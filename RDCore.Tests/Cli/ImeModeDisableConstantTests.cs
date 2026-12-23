using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §6.1.1.10 VbIMEStatus</strong>: <c>vbIMEModeDisable</c> and <c>vbIMEDisable</c> are both 3, as the VBA type library declares them.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.1 Predefined Enums")]
public sealed class ImeModeDisableConstantTests
{
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task VbIMEModeDisable_Prints3(VBExecutionEngine engine)
    {
        var printed = await ModuleWorkspace.RunAsync([], ModuleWorkspace.StandardModule("Program",
            "Option Explicit",
            "Public Sub Main()",
            "    Debug.Print vbIMEModeDisable",
            "End Sub"), engine);

        CollectionAssert.AreEqual(new[] { "3" }, printed, string.Join(" | ", printed));
    }
}
