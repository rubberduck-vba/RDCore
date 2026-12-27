using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// A property's own name inside its <c>Property Set</c> in a standard module, by its bare name or through its module, and a <c>Property Set</c> that only ever
/// calls itself (<strong>MS-VBAL §5.4.3.9</strong>; see <see cref="PropertyOwnNameTests"/>).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.9 Set Statement")]
public sealed class PropertyOwnNameModuleTests
{
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Set O = New Collection")]
    [DataRow(VBExecutionEngine.Compiled, "Set O = New Collection")]
    [DataRow(VBExecutionEngine.Interpreter, "Set Program.O = New Collection")]
    [DataRow(VBExecutionEngine.Compiled, "Set Program.O = New Collection")]
    public async Task APropertysOwnName_InAStandardModule_CallsItsPropertySetAgain(VBExecutionEngine engine, string statement)
    {
        var program = ModuleWorkspace.StandardModule("Program",
            "Public Property Set O(ByVal v As Object)",
            "If v Is Nothing Then", statement, "Else", "Debug.Print TypeName(v)", "End If",
            "End Property",
            "Public Sub Main()", "Set O = Nothing", "End Sub");

        var printed = string.Join(" | ", await ModuleWorkspace.RunAsync([], program, engine));

        Assert.AreEqual("Collection", printed, $"printed: {printed}");
    }

    // error 28, Out of stack space
    [TestMethod]
    [TestCategory("Slow")]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task APropertySetThatOnlyCallsItself_RunsOutOfStackSpace(VBExecutionEngine engine)
    {
        var endless = ("C1", ModuleWorkspace.ClassModule("C1", "Public Property Set O(ByVal v As Object)", "Set O = v", "End Property"));
        var program = ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()", "Dim c As New C1", "On Error GoTo Failed", "Set c.O = New Collection", "Exit Sub",
            "Failed:", "Debug.Print CStr(Err.Number)", "End Sub");

        var printed = string.Join(" | ", await ModuleWorkspace.RunAsync([endless], program, engine));

        Assert.AreEqual("28", printed, $"printed: {printed}");
    }
}
