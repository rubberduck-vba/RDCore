using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Let</c> to the name of a function inside its own body is a Let to its result variable (<strong>MS-VBAL §5.3.1</strong>, <strong>§5.4.3.8</strong>):
/// when its type is a class or <c>Object</c>, the value is let-assigned to the default member of the object it holds, and the function returns the object;
/// a <c>Variant</c> result is replaced by the value. Observed in Excel (64-bit) and VB6.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.8 Let Statement")]
public sealed class FunctionResultDefaultLetTests
{
    private static readonly (string Name, string Source) Dc = ("Dc", ClassModule("Dc", "Private m As Variant",
        "Public Property Get Value() As Variant", "Attribute Value.VB_UserMemId = 0", "Value = m", "End Property",
        "Public Property Let Value(ByVal x As Variant)", "Debug.Print \"Let \" & x", "m = x", "End Property"));

    private static async Task AssertInBothEnginesAsync(string[] module, string[] expected)
    {
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var pinned = RDCore.Runtime.Compiled.CompiledExecution.Running(engine);
            var output = await RunAsync([Dc], [("Module1", StandardModule("Module1", module))],
                "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\n    Module1.Go\r\nEnd Sub\r\n");
            CollectionAssert.AreEqual(expected, output, $"{engine}: {string.Join(" | ", output)}");
        }
    }

    [TestMethod]
    public async Task ALetToAnObjectFunctionsName_AssignsTheDefaultMemberAndReturnsTheObject()
        => await AssertInBothEnginesAsync(
        [
            "Dim o As Object",
            "Private Function GetO() As Object", "Set GetO = New Dc", "GetO = 27", "End Function",
            "Public Sub Go()", "Set o = GetO()", "Debug.Print TypeName(o)", "End Sub",
        ], ["Let 27", "Dc"]);

    [TestMethod]
    public async Task ALetToAVariantFunctionsName_HoldingAnObject_ReplacesTheObject()
        // observed in Excel: no default-member Let; the function returns 27, so a Set of it is error 13, and a Let of it gives Integer 27.
        => await AssertInBothEnginesAsync(
        [
            "Private Function GetV() As Variant", "Set GetV = New Dc", "GetV = 27", "End Function",
            "Public Sub Go()", "Dim r As Variant", "r = GetV()", "Debug.Print TypeName(r) & \" \" & r",
            "On Error Resume Next", "Set r = GetV()", "Debug.Print Err.Number", "End Sub",
        ], ["Integer 27", "13"]);

    [TestMethod]
    public async Task ALetToAPropertyGetsOwnName_HoldingAnObject_AssignsTheDefaultMember()
        => await AssertInBothEnginesAsync(
        [
            "Private Property Get P() As Object", "Set P = New Dc", "P = 27", "End Property",
            "Public Sub Go()", "Dim o As Object", "Set o = P", "Debug.Print TypeName(o)", "End Sub",
        ], ["Let 27", "Dc"]);

    [TestMethod]
    public async Task ALetToAnObjectFunctionsName_HoldingNoObject_IsError91()
        => await AssertInBothEnginesAsync(
        [
            "Private Function GetO() As Object", "GetO = 27", "End Function",
            "Public Sub Go()", "On Error Resume Next", "Dim o As Object", "Set o = GetO()", "Debug.Print Err.Number", "End Sub",
        ], ["91"]);
}
