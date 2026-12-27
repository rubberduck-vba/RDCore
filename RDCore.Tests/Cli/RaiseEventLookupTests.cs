using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// <strong>MS-VBAL §5.4.2.20</strong> a <c>RaiseEvent</c> invokes the procedure that handles that event, of that class, for that <c>WithEvents</c> variable: the event
/// and the handler found for a raise are never another's, whichever raised before.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.2.20 RaiseEvent Statement")]
public sealed class RaiseEventLookupTests
{
    // the same event name, in two classes whose events have other parameters: the second raise is the second class's, bound to its own two ByRef parameters.
    [TestMethod]
    public async Task TwoClassesDeclaringAnEventOfTheSameName_EachRaiseIsOfItsOwnClass()
    {
        (string, string)[] classes =
        [
            ("SrcA", ClassModule("SrcA", "Public Event Changed(ByVal n As Long)", "Public Sub Fire()", "RaiseEvent Changed(1)", "End Sub")),
            ("SrcB", ClassModule("SrcB", "Public Event Changed(ByRef a As Long, ByRef b As Long)",
                "Public Sub Fire()", "Dim v As Long", "v = 1", "RaiseEvent Changed(v, 5)", "Debug.Print \"raiser sees \" & v", "End Sub")),
            ("SinkA", ClassModule("SinkA", "Public WithEvents S As SrcA", "Private Sub S_Changed(ByVal n As Long)", "Debug.Print \"A \" & n", "End Sub")),
            ("SinkB", ClassModule("SinkB", "Public WithEvents S As SrcB", "Private Sub S_Changed(ByRef a As Long, ByRef b As Long)", "a = a + b", "End Sub")),
        ];

        CollectionAssert.AreEqual(new[] { "A 1", "raiser sees 6" }, await RunAsync(classes,
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim a As New SrcA, b As New SrcB, x As New SinkA, y As New SinkB\r\nSet x.S = a\r\nSet y.S = b\r\na.Fire\r\nb.Fire\r\nEnd Sub\r\n"));
    }

    // two WithEvents variables of one type in one class, each with its own handler: the second subscription runs its own handler, not the first's.
    [TestMethod]
    public async Task TwoWithEventsVariablesOfOneType_EachRunsItsOwnHandler()
    {
        (string, string)[] classes =
        [
            ("Src", ClassModule("Src", "Public Event Moved(ByVal n As Long)", "Public Sub Fire()", "RaiseEvent Moved(3)", "End Sub")),
            ("Sink", ClassModule("Sink", "Public WithEvents V1 As Src", "Public WithEvents V2 As Src",
                "Private Sub V1_Moved(ByVal n As Long)", "Debug.Print \"V1 \" & n", "End Sub",
                "Private Sub V2_Moved(ByVal n As Long)", "Debug.Print \"V2 \" & n", "End Sub")),
        ];

        CollectionAssert.AreEqual(new[] { "V1 3", "V2 3" }, await RunAsync(classes,
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim s As New Src, k As New Sink\r\nSet k.V1 = s\r\nSet k.V2 = s\r\ns.Fire\r\nEnd Sub\r\n"));
    }

    // MS-VBA and VB6 compile a handler with the wrong parameters that has nothing in it, and the event does not call it.
    [TestMethod]
    [DataRow("Private Sub S_Changed()", "End Sub", VBExecutionEngine.Interpreter, DisplayName = "too few parameters, interpreted")]
    [DataRow("Private Sub S_Changed()", "End Sub", VBExecutionEngine.Compiled, DisplayName = "too few parameters, compiled")]
    [DataRow("Private Sub S_Changed(ByVal n As String)", "End Sub", VBExecutionEngine.Interpreter, DisplayName = "another type, interpreted")]
    [DataRow("Private Sub S_Changed(ByVal n As String)", "End Sub", VBExecutionEngine.Compiled, DisplayName = "another type, compiled")]
    [DataRow("Private Function S_Changed(ByVal n As Long)", "End Function", VBExecutionEngine.Interpreter, DisplayName = "a Function, interpreted")]
    [DataRow("Private Function S_Changed(ByVal n As Long)", "End Function", VBExecutionEngine.Compiled, DisplayName = "a Function, compiled")]
    public async Task AnEmptyHandlerWithTheWrongParameters_IsNotCalled_AndTheProgramGoesOn(string header, string end, VBExecutionEngine engine)
    {
        (string, string)[] classes =
        [
            ("Src", ClassModule("Src", "Public Event Changed(ByVal n As Long)", "Public Sub Fire()", "RaiseEvent Changed(3)", "Debug.Print \"raised\"", "End Sub")),
            ("Sink", ClassModule("Sink", "Public WithEvents S As Src", header, end)),
            ("Other", ClassModule("Other", "Public WithEvents S As Src", "Private Sub S_Changed(ByVal n As Long)", "Debug.Print \"other \" & n", "End Sub")),
        ];

        CollectionAssert.AreEqual(new[] { "other 3", "raised", "done" }, await RunAsync(classes,
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim s As New Src, k As New Sink, o As New Other\r\nSet k.S = s\r\nSet o.S = s\r\ns.Fire\r\nDebug.Print \"done\"\r\nEnd Sub\r\n",
            engine));
    }

    // two events of one source, with the same parameters, handled by one sink: each raise runs the handler of its own event.
    [TestMethod]
    public async Task OneSinkHandlingTwoEventsOfOneSource_EachRaiseRunsTheHandlerOfItsEvent()
    {
        (string, string)[] classes =
        [
            ("Src", ClassModule("Src", "Public Event Changed(ByVal n As Long)", "Public Event Moved(ByVal n As Long)",
                "Public Sub Fire()", "RaiseEvent Changed(1)", "RaiseEvent Moved(2)", "End Sub")),
            ("Sink", ClassModule("Sink", "Public WithEvents S As Src",
                "Private Sub S_Changed(ByVal n As Long)", "Debug.Print \"changed \" & n", "End Sub",
                "Private Sub S_Moved(ByVal n As Long)", "Debug.Print \"moved \" & n", "End Sub")),
        ];

        CollectionAssert.AreEqual(new[] { "changed 1", "moved 2" }, await RunAsync(classes,
            "Attribute VB_Name = \"Program\"\r\nPublic Sub Main()\r\nDim s As New Src, k As New Sink\r\nSet k.S = s\r\ns.Fire\r\nEnd Sub\r\n"));
    }
}
