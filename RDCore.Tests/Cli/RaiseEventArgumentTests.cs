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

    // RD-VBAL §5.6.6: an object in parentheses is given to a Variant parameter of an event as to one of a procedure: the object, or its default
    // member's value. The error of reading that value stops the statement before a handler runs (observed in Excel).
    [TestMethod]
    [DataRow("ByVal", "Set v = h", "(v)", "0|0|HasDef", DisplayName = "ByVal, a variable")]
    [DataRow("ByVal", "Set v = New NoDef", "(v)", "0|0|NoDef", DisplayName = "ByVal, a variable, no default member")]
    [DataRow("ByVal", "Set v = Nothing", "(v)", "0|0|Nothing", DisplayName = "ByVal, a variable, Nothing")]
    [DataRow("ByVal", "", "(MadeV())", "0|0|HasDef", DisplayName = "ByVal, what a function As Variant returns")]
    [DataRow("ByRef", "Set v = h", "(v)", "0|1|Long", DisplayName = "ByRef, a variable")]
    [DataRow("ByRef", "Set v = New NoDef", "(v)", "438|0|", DisplayName = "ByRef, a variable, no default member")]
    [DataRow("ByRef", "Set v = Nothing", "(v)", "91|0|", DisplayName = "ByRef, a variable, Nothing")]
    [DataRow("ByRef", "", "(MadeV())", "0|0|HasDef", DisplayName = "ByRef, what a function As Variant returns")]
    public async Task AnObjectInParentheses_GivenToAVariantParameterOfAnEvent_FollowsTheParameterAndWhatIsEnclosed(
        string passing, string held, string argument, string expected)
    {
        (string, string)[] classes =
        [
            ("HasDef", ClassModule("HasDef", "Public Reads As Long",
                "Public Property Get V() As Long", "Attribute V.VB_UserMemId = 0", "Reads = Reads + 1", "V = 5", "End Property")),
            ("NoDef", ClassModule("NoDef", "Public N As Long")),
            ("Src", ClassModule("Src", $"Public Event E({passing} x As Variant)", "Public Handled As String", "Private h As HasDef",
                "Private Function MadeV() As Variant", "Set MadeV = h", "End Function",
                "Public Function Fire() As String", "Dim v As Variant", "Set h = New HasDef", held, "On Error Resume Next", $"RaiseEvent E({argument})",
                "Fire = Err.Number & \"|\" & h.Reads & \"|\" & Handled", "End Function")),
            ("Sink", ClassModule("Sink", "Public WithEvents S As Src",
                $"Private Sub S_E({passing} x As Variant)", "S.Handled = S.Handled & TypeName(x)", "End Sub")),
        ];
        var program = StandardModule("Program", "Public Sub Main()", "Dim src As New Src, sink As New Sink",
            "Set sink.S = src", "Debug.Print src.Fire()", "End Sub");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, string.Join(" / ", await RunAsync(classes, program, engine)), engine.ToString());
        }
    }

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
