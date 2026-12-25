using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.2.20</strong> the arguments of a <c>RaiseEvent</c> are evaluated once, whatever the number of handlers, and "the next invocation's
/// argument for a ByRef parameter is what the parameter last contained": what one handler leaves in it is what the next one starts with.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.2.20 RaiseEvent Statement")]
public sealed class RaiseEventArgumentTests
{
    private static readonly (string, string)[] Classes =
    [
        ("Src", ClassModule("Src", "Public Event Moved(ByRef x As Long)", "Public Sub Fire()", "RaiseEvent Moved(5)", "End Sub")),
        ("Sink1", ClassModule("Sink1", "Public WithEvents S As Src", "Private Sub S_Moved(ByRef x As Long)", "x = x + 1", "End Sub")),
        ("Sink2", ClassModule("Sink2", "Public WithEvents S As Src", "Public Seen As Long", "Private Sub S_Moved(ByRef x As Long)", "Seen = x", "End Sub")),
    ];

    // an argument that is not a variable - a literal - has a location of its own for the handlers of the one event (recorded in Excel).
    [TestMethod]
    public async Task AByRefArgumentThatIsNotAVariable_IsWhatThePreviousHandlerLeftInIt()
        => CollectionAssert.AreEqual(new[] { "6" }, await RunAsync(Classes,
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim src As New Src, one As New Sink1, two As New Sink2\r\nSet one.S = src\r\nSet two.S = src\r\nsrc.Fire\r\nDebug.Print two.Seen\r\nEnd Sub\r\n"));

    // RD-VBAL §5.4.2.20: the location is freed when the statement ends, and what a handler Set there, or put there in an array, goes with it. What the
    // statement gave it goes once, as it does when no handler writes to it.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, "Noisy", "Nothing", "Set Item = Made(\"new\")", "handled,ended new,after")]
    [DataRow(VBExecutionEngine.Compiled, "Noisy", "Nothing", "Set Item = Made(\"new\")", "handled,ended new,after")]
    [DataRow(VBExecutionEngine.Interpreter, "Object", "Nothing", "Set Item = Made(\"old\"): Set Item = Made(\"new\")", "ended old,handled,ended new,after")]
    [DataRow(VBExecutionEngine.Interpreter, "Variant", "0", "Set Item = Made(\"new\")", "handled,ended new,after")]
    [DataRow(VBExecutionEngine.Compiled, "Variant", "0", "Set Item = Made(\"new\")", "handled,ended new,after")]
    [DataRow(VBExecutionEngine.Interpreter, "Variant", "0", "Item = Array(Made(\"new\"))", "handled,ended new,after")]
    [DataRow(VBExecutionEngine.Interpreter, "Noisy", "New Noisy", "Item.Name = \"given\"", "handled,ended given,after")]
    [DataRow(VBExecutionEngine.Interpreter, "Noisy", "New Noisy", "Item.Name = \"given\": Set Item = Item", "handled,ended given,after")]
    public async Task AnObjectAHandlerLeavesInAnArgumentThatIsNotAVariable_IsLetGoOfWhenTheEventIsOver(
        VBExecutionEngine engine, string type, string argument, string handling, string expected)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        (string, string)[] classes =
        [
            ("Noisy", ClassModule("Noisy", "Public Name As String", "Private Sub Class_Terminate()", "Debug.Print \"ended \" & Name", "End Sub")),
            ("Src", ClassModule("Src", $"Public Event Asked(ByRef Item As {type})", "Public Sub Fire()", $"RaiseEvent Asked({argument})", "Debug.Print \"after\"", "End Sub")),
            ("Sink", ClassModule("Sink", "Public WithEvents S As Src", $"Private Sub S_Asked(ByRef Item As {type})", handling, "Debug.Print \"handled\"", "End Sub",
                "Private Function Made(ByVal Called As String) As Noisy", "Set Made = New Noisy", "Made.Name = Called", "End Function")),
        ];

        var output = await RunAsync(classes, "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim src As Src, sink As Sink\r\nSet src = New Src\r\nSet sink = New Sink\r\n"
            + "Set sink.S = src\r\nsrc.Fire\r\nEnd Sub\r\n", engine);

        Assert.AreEqual(expected, string.Join(",", output));
    }
}
