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

        // fails the first time only. Frail has a default instance.
        ("Once", ClassModule("Once", OnceBody)),
        ("Frail", "VERSION 1.0 CLASS\r\nBEGIN\r\n  MultiUse = -1  'True\r\nEND\r\nAttribute VB_Name = \"Frail\"\r\nAttribute VB_PredeclaredId = True\r\n"
            + string.Join("\r\n", OnceBody) + "\r\n"),
        ("Holder", ClassModule("Holder", "Option Explicit", "Private F As New Once", "Public Sub Ping()", "    F.Ping", "End Sub")),

        // holds an object that says when it terminates, then fails.
        ("Owner", ClassModule("Owner", "Option Explicit", "Private Held As Fragile",
            "Private Sub Class_Initialize()", "    Set Held = New Fragile", "    Err.Raise 5", "End Sub", "Public Sub Ping()", "End Sub")),
    ];

    private static string[] OnceBody =>
        ["Option Explicit", "Private Sub Class_Initialize()", "    Tries = Tries + 1", "    If Tries = 1 Then Err.Raise 5", "End Sub",
            "Public Sub Ping()", "End Sub"];

    private static Task<string[]> RunMainAsync(VBExecutionEngine engine, string[] main, params string[] declarations)
        => RunAsync(Classes, StandardModule("Program", ["Option Explicit", "Public Fail As Boolean", "Public Tries As Long", .. declarations,
            "Public Sub Main()", .. main, "End Sub"]), engine);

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

    // observed in Excel for a local variable, a module variable and a default instance.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "", "Dim F As New Once", "F")]
    [DataRow(VBExecutionEngine.Compiled, "", "Dim F As New Once", "F")]
    [DataRow(VBExecutionEngine.Interpreter, "Private F As New Once", "", "F")]
    [DataRow(VBExecutionEngine.Compiled, "Private F As New Once", "", "F")]
    [DataRow(VBExecutionEngine.Interpreter, "", "Dim F(1 To 2) As New Once", "F(1)")]
    [DataRow(VBExecutionEngine.Compiled, "", "Dim F(1 To 2) As New Once", "F(1)")]
    [DataRow(VBExecutionEngine.Interpreter, "", "Dim F As New Holder", "F")]
    [DataRow(VBExecutionEngine.Compiled, "", "Dim F As New Holder", "F")]
    [DataRow(VBExecutionEngine.Interpreter, "", "", "Frail")]
    [DataRow(VBExecutionEngine.Compiled, "", "", "Frail")]
    public async Task AsNew_TheNextReferenceMakesAnotherObject(VBExecutionEngine engine, string declaration, string local, string variable)
    {
        var use = new[] { $"    {variable}.Ping", "    Debug.Print Err.Number & \" tries \" & Tries", "    Err.Clear" };
        var printed = await RunMainAsync(engine, ["    On Error Resume Next", $"    {local}", .. use, .. use, .. use], declaration);

        CollectionAssert.AreEqual(new[] { "5 tries 1", "0 tries 2", "0 tries 2" }, printed);
    }

    // observed in Excel.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AsNew_ThatAlwaysFails_FailsAtEachReference_AndRunsNoTerminate(VBExecutionEngine engine)
    {
        var printed = await RunMainAsync(engine, ["    Fail = True", "    Inner", "    Debug.Print \"returned\""],
            "Private Sub Inner()",
            "    Dim a As New Fragile",
            "    On Error Resume Next",
            "    a.Tag = 1",
            "    Debug.Print \"first \" & Err.Number",
            "    Err.Clear",
            "    a.Tag = 2",
            "    Debug.Print \"second \" & Err.Number",
            "End Sub");

        CollectionAssert.AreEqual(new[] { "init", "first 5", "init", "second 5", "returned" }, printed);
    }

    // an error nothing handles ends the program with nothing unwound: what the failed object holds does not terminate either.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AsNew_WhoseErrorEndsTheProgram_LetsGoOfNothing(VBExecutionEngine engine)
    {
        string[]? printed = null;
        await InspectAsync(Classes, StandardModule("Program", "Option Explicit", "Public Fail As Boolean", "Public Tries As Long",
            "Public Sub Main()", "    Dim o As New Owner", "    o.Ping", "End Sub"),
            (_, result, _) =>
            {
                Assert.AreEqual(5, result.ErrorNumber);
                printed = [.. result.Output.Select(line => line.Trim())];
                return Task.CompletedTask;
            }, engine: engine);

        CollectionAssert.AreEqual(new[] { "init" }, printed);
    }
}
