using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.6.6</strong>: a <c>Variant</c> in parentheses that holds <c>Empty</c>, <c>Null</c> or an <c>Error</c> evaluates to the value it holds,
/// in a whole program. That a missing argument stays missing in parentheses is RDCore's own rule: no row was observed in Excel.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.6 Parenthesized Expressions")]
public sealed class ParenthesizedVariantTests
{
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AVariantInParentheses_IsWhatItHolds(VBExecutionEngine engine)
    {
        var printed = await ModuleWorkspace.RunAsync([], ModuleWorkspace.StandardModule("Program",
            "Private Function Kind(x As Variant) As String",
            "    Kind = TypeName(x) & \" \" & IsMissing(x)",
            "End Function",
            "Private Function Pass(Optional x As Variant) As String",
            "    Pass = Kind((x))",
            "End Function",
            "Public Sub Main()",
            "    Dim v As Variant, w As Variant",
            "    Debug.Print Kind((v))",
            "    Debug.Print (v) + 1",
            "    Debug.Print (v) = \"\"",
            "    w = (v)",
            "    Debug.Print TypeName(w)",
            "    v = CVErr(5)",
            "    Debug.Print Kind((v))",
            "    v = Null",
            "    Debug.Print Kind((v))",
            "    Debug.Print Pass()",
            "End Sub"), engine);

        CollectionAssert.AreEqual(
            new[] { "Empty False", "1", "True", "Empty", "Error False", "Null False", "Error True" }, printed, string.Join(" | ", printed));
    }
}
