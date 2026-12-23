using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The events an object raises from its <c>Class_Terminate</c> (<strong>MS-VBAL §5.3.1.10</strong>, <strong>§5.4.2.20</strong>): a listener that is being
/// destroyed, and lets go of the object, handles none of them.
/// </summary>
[TestClass]
public sealed class DestroyedListenerEventTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Source", ClassModule("Source", "Option Explicit", "Public Event Closing()",
            "Private Sub Class_Terminate()", "    Debug.Print \"source terminating\"", "    RaiseEvent Closing", "End Sub")),
        ("Listener", ClassModule("Listener", "Option Explicit", "Private WithEvents Src As Source",
            "Private Sub Class_Initialize()", "    Set Src = New Source", "End Sub",
            "Private Sub Class_Terminate()", "    Debug.Print \"listener terminated\"", "End Sub",
            "Private Sub Src_Closing()", "    Debug.Print \"closing heard\"", "End Sub")),
    ];

    // observed in Excel.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnEventRaisedAsItsListenerIsDestroyed_IsNotHandledByIt(VBExecutionEngine engine)
    {
        var printed = await RunAsync(Classes, StandardModule("Program", "Option Explicit",
            "Public Sub Main()",
            "    Dim l As Listener",
            "    Set l = New Listener",
            "    Set l = Nothing",
            "    Debug.Print \"done\"",
            "End Sub"), engine);

        CollectionAssert.AreEqual(new[] { "listener terminated", "source terminating", "done" }, printed);
    }
}
