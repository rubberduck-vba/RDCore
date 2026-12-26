using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>WithEvents</c> variable given to a <c>ByRef</c> parameter (<strong>MS-VBAL §5.3.1.11</strong>) is passed as a copy: whatever the parameter is Set to,
/// the variable keeps its object and handles that object's events (observed in Excel for a parameter of the variable's class, and for <c>Object</c>).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.11 Parameter Binding")]
public sealed class WithEventsByRefTests
{
    private static readonly (string Name, string Source) Source = ("Source", ClassModule("Source", "Option Explicit", "Public Event Changed()",
        "Public Sub Fire()", "    RaiseEvent Changed", "End Sub"));

    // says, of the object the variable was Set to and of the one the parameter was, how many events the listener handles.
    private static (string Name, string Source) Listener(params string[] go) => ("Listener", ClassModule("Listener",
        "Option Explicit", "Private WithEvents Src As Source", "Private Hits As Long",
        "Private Sub Src_Changed()", "    Hits = Hits + 1", "End Sub",
        "Private Sub Fires(ByVal at As String, ByVal a As Source, ByVal b As Source)",
        "    Dim old As Long",
        "    Hits = 0: a.Fire: old = Hits",
        "    Hits = 0: b.Fire",
        "    Debug.Print at & \" old \" & old & \" new \" & Hits & \" holds new \" & (Src Is b)",
        "End Sub",
        "Private Sub Same(ByRef target As Source, ByVal a As Source, ByVal b As Source, ByVal fails As Boolean)",
        "    Set target = b",
        "    Fires \"inside\", a, b",
        "    If fails Then Err.Raise 5",
        "End Sub",
        "Private Sub AsObject(ByRef target As Object, ByVal b As Source)", "    Set target = b", "End Sub",
        "Private Sub AsVariant(ByRef target As Variant, ByVal b As Source)", "    Set target = b", "End Sub",
        "Public Sub Go()",
        "    Dim a As New Source, b As New Source",
        "    Set Src = a",
        string.Join("\r\n", go),
        "End Sub"));

    private const string Kept = " old 1 new 0 holds new False";

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ParameterOfItsClass_LeavesTheVariableAndItsHandlers(VBExecutionEngine engine)
        => await AssertGoesAsync(engine, ["inside" + Kept, "returned" + Kept], "    Same Src, a, b, False", "    Fires \"returned\", a, b");

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ParameterOfItsClass_AfterAnError_LeavesTheVariableAndItsHandlers(VBExecutionEngine engine)
        => await AssertGoesAsync(engine, ["inside" + Kept, "after 5" + Kept],
            "    On Error Resume Next", "    Same Src, a, b, True", "    Fires \"after \" & Err.Number, a, b");

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task ParameterOfAnotherType_LeavesTheVariableAndItsHandlers(VBExecutionEngine engine)
        => await AssertGoesAsync(engine, ["Object" + Kept, "Variant" + Kept],
            "    AsObject Src, b", "    Fires \"Object\", a, b", "    AsVariant Src, b", "    Fires \"Variant\", a, b");

    private static async Task AssertGoesAsync(VBExecutionEngine engine, string[] expected, params string[] go)
        => CollectionAssert.AreEqual(expected, await RunAsync([Source, Listener(go)], StandardModule("Program", "Option Explicit",
            "Public Sub Main()", "    Dim l As New Listener", "    l.Go", "End Sub"), engine));
}
