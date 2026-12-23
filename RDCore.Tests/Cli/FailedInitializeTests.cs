using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// What an error a <c>Class_Initialize</c> leaves unhandled makes of the object and of the variable it was made for (<strong>MS-VBAL §5.3.1.10</strong>).
/// </summary>
[TestClass]
public sealed class FailedInitializeTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        // fails for as long as Program.Fail says so, and says when it terminates.
        ("Fragile", ClassModule("Fragile", "Option Explicit", "Public Tag As Long",
            "Private Sub Class_Initialize()", "    Debug.Print \"init\"", "    If Program.Fail Then Err.Raise 5", "End Sub",
            "Private Sub Class_Terminate()", "    Debug.Print \"term \" & Tag", "End Sub")),
    ];

    private static Task<string[]> RunMainAsync(VBExecutionEngine engine, string[] main, params string[] declarations)
        => RunAsync(Classes, StandardModule("Program", ["Option Explicit", "Public Fail As Boolean", .. declarations, "Public Sub Main()", .. main, "End Sub"]),
            engine);

    // observed in Excel.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task New_RunsNoTerminateForTheFailedObject_AndTheVariableKeepsWhatItHeld(VBExecutionEngine engine)
    {
        var printed = await RunMainAsync(engine, ["    Inner", "    Debug.Print \"returned\""],
            "Private Sub Inner()",
            "    Dim b As Fragile",
            "    On Error Resume Next",
            "    Fail = True",
            "    Set b = New Fragile",
            "    Debug.Print \"new \" & Err.Number & \" \" & (b Is Nothing)",
            "    Err.Clear",
            "    Fail = False",
            "    Set b = New Fragile",
            "    b.Tag = 7",
            "    Fail = True",
            "    Set b = New Fragile",
            "    Debug.Print \"over an object \" & Err.Number & \" \" & b.Tag",
            "End Sub");

        CollectionAssert.AreEqual(new[] { "init", "new 5 True", "init", "init", "over an object 5 7", "term 7", "returned" }, printed);
    }
}
