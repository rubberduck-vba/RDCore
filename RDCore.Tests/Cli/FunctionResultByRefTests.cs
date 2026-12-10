using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// The name of a Function or a Property Get, bare as an argument in its own body, is its result variable (<strong>MS-VBAL §5.6.10</strong>), which a ByRef
/// parameter is a second name for (<strong>MS-VBAL §5.3.1.11</strong>): what the callee assigns, or ReDims, is what the function returns.
/// </summary>
[TestClass]
public sealed class FunctionResultByRefTests
{
    private static async Task AssertRunsAsync(string expected, string main, params string[] declarations)
    {
        var members = string.Join("\r\n", declarations);
        var program = $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n{members}\r\nPublic Sub Main()\r\n{main}\r\nEnd Sub\r\n";
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, string.Join(" ", await ModuleWorkspace.RunAsync([], program, engine)), engine.ToString());
        }
    }

    [TestMethod]
    public Task AnArrayResult_ReDimmedByTheCallee_HasItsBounds()
        => AssertRunsAsync("3", "    Debug.Print UBound(Made())",
            "Private Sub Fill(b() As Byte)", "    ReDim b(0 To 3)", "End Sub",
            "Private Function Made() As Byte()", "    Fill Made", "End Function");

    [TestMethod]
    public Task AnArrayResult_ElementWrittenByTheCallee_ReadsBack()
        => AssertRunsAsync("7  3", "    Dim a() As Byte\r\n    a = Made()\r\n    Debug.Print a(2); UBound(a)",
            "Private Sub Fill(b() As Byte)", "    ReDim b(0 To 3)", "    b(2) = 7", "End Sub",
            "Private Function Made() As Byte()", "    Fill Made", "End Function");

    [TestMethod]
    public Task AScalarResult_ChangedByTheCallee_IsReturned()
        => AssertRunsAsync("6", "    Debug.Print N()",
            "Private Sub Bump(ByRef x As Long)", "    x = x + 1", "End Sub",
            "Private Function N() As Long", "    N = 5", "    Bump N", "End Function");

    [TestMethod]
    public Task AVariantResult_ChangedByTheCallee_IsReturned()
        => AssertRunsAsync("8", "    Debug.Print V()",
            "Private Sub SetIt(ByRef x As Variant)", "    x = 8", "End Sub",
            "Private Function V() As Variant", "    SetIt V", "End Function");

    [TestMethod]
    public Task APropertyGetResult_ChangedByTheCallee_IsReturned()
        => AssertRunsAsync("6", "    Debug.Print P",
            "Private Sub Bump(ByRef x As Long)", "    x = x + 1", "End Sub",
            "Private Property Get P() As Long", "    P = 5", "    Bump P", "End Property");
}
