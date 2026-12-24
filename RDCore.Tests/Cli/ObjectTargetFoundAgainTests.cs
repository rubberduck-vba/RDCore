using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An object element of an array, or an object field of an element, given to a <c>ByRef</c> parameter of another type (<strong>MS-VBAL §5.3.1.11</strong>):
/// the object is read from the element the first evaluation of its subscripts selects, and the one the second selects is Set to what the parameter holds
/// (observed in Excel). The second evaluation comes when the call returned, and sees what the call changed. Both engines do so.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.11 Parameter Binding")]
public sealed class ObjectTargetFoundAgainTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Box", ClassModule("Box", "Option Explicit", "Public N As Long")),
        ("Maker", ClassModule("Maker", "Option Explicit", "Public Event Need(ByRef o As Object)",
            "Public Sub Renew3(ByRef o As Object)", "    Set o = New Box: o.N = 9", "End Sub",
            "Public Sub Ask()", "    RaiseEvent Need(Program.a(Program.Nxt()))", "End Sub")),
        ("Hearer", ClassModule("Hearer", "Option Explicit", "Public WithEvents M As Maker",
            "Private Sub M_Need(ByRef o As Object)", "    Set o = New Box: o.N = 9", "End Sub")),
    ];

    // a(1 To 3) holds boxes 1, 2 and 3, and so do the fields B of rr(1 To 3). Nxt returns 1, then 2, and notes each time it runs. What each statement prints:
    // the runs of Nxt and what the procedures were given, then the three boxes.
    private static async Task ExpectAsync(string expected, string statement, string boxes = "a({0})")
    {
        var after = string.Join(" & \",\" & ", Enumerable.Range(1, 3).Select(i => $"Shown({string.Format(boxes, i)})"));
        var program = StandardModule("Program",
            "Option Explicit",
            "Private Type R", "    B As Box", "    Bs(1 To 3) As Box", "End Type",
            "Public a(1 To 3) As Box",
            "Private rr(1 To 3) As R, d() As Box, K As Long, Z As String",
            "Public Function Nxt() As Long", "    K = K + 1: Z = Z & \"Nxt\" & K & \" \": Nxt = K", "End Function",
            "Private Function Shown(ByVal o As Object) As String", "    If o Is Nothing Then Shown = \"-\" Else Shown = CStr(o.N)", "End Function",
            "Private Sub Renew(ByRef o As Object)", "    Z = Z & \"in\" & o.N & \" \": Set o = New Box: o.N = 9", "End Sub",
            "Private Sub Look(ByRef o As Object)", "    Z = Z & \"in\" & o.N & \" \"", "End Sub",
            "Private Sub RenewAndMove(ByRef o As Object, ByVal toK As Long)", "    Set o = New Box: o.N = 9: K = toK", "End Sub",
            "Private Sub LookAndMove(ByRef o As Object, ByVal toK As Long)", "    K = toK", "End Sub",
            "Private Sub MoveAndFail(ByRef o As Object, ByVal toK As Long)", "    Set o = New Box: o.N = 9: K = toK: Err.Raise 5", "End Sub",
            "Private Sub Same(ByRef o As Box, ByVal toK As Long)", "    Set o = New Box: o.N = 9: K = toK", "End Sub",
            "Public Sub Main()",
            "    Dim i As Long, m As New Maker, late As Object, h As New Hearer",
            "    Set late = m: Set h.M = m",
            "    ReDim d(1 To 3)",
            "    For i = 1 To 3",
            "        Set a(i) = New Box: a(i).N = i: Set rr(i).B = a(i): Set rr(3).Bs(i) = a(i): Set d(i) = a(i)",
            "    Next",
            "    On Error Resume Next",
            "    " + statement,
            "    If Err.Number <> 0 Then Z = Z & \"error \" & Err.Number & \" \"",
            $"    Debug.Print Z & \"after \" & {after}",
            "End Sub");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, string.Join(" | ", await RunAsync(Classes, program, engine)), engine.ToString());
        }
    }

    // recorded in Excel (OS1 to OS3): an element only read is Set too, to the object the parameter still holds.
    [TestMethod]
    [DataRow("Renew a(Nxt())", "a({0})", "Nxt1 in1 Nxt2 after 1,9,3", DisplayName = "an element, Set")]
    [DataRow("Look a(Nxt())", "a({0})", "Nxt1 in1 Nxt2 after 1,1,3", DisplayName = "an element, only read")]
    [DataRow("Renew rr(Nxt()).B", "rr({0}).B", "Nxt1 in1 Nxt2 after 1,9,3", DisplayName = "a field of an element")]
    public Task TheObject_IsGivenBackToTheElementTheSecondEvaluationSelects(string statement, string boxes, string expected)
        => ExpectAsync(expected, statement, boxes);

    // the same however the call is made, and wherever the element is: a member call and one bound late know what the calls among their arguments returned until
    // they are over.
    [TestMethod]
    [DataRow("m.Renew3 a(Nxt())", "a({0})", "Nxt1 Nxt2 after 1,9,3", DisplayName = "a member call")]
    [DataRow("late.Renew3 a(Nxt())", "a({0})", "Nxt1 Nxt2 after 1,9,3", DisplayName = "a member call bound late")]
    [DataRow("m.Ask", "a({0})", "Nxt1 Nxt2 after 1,9,3", DisplayName = "an event")]
    [DataRow("Renew d(Nxt())", "d({0})", "Nxt1 in1 Nxt2 after 1,9,3", DisplayName = "an element of a dynamic array")]
    [DataRow("With rr(3): Renew .Bs(Nxt()): End With", "rr(3).Bs({0})", "Nxt1 in1 Nxt2 after 1,9,3", DisplayName = "an element of a field of a With block")]
    public Task AFunctionInTheSubscript_RunsAgain(string statement, string boxes, string expected) => ExpectAsync(expected, statement, boxes);

    // recorded in Excel (QX02) for an element: the second evaluation sees the subscript the procedure changed. Out of the bounds it raises error 9, as
    // for an element ReDim Preserve left out (QX01), with nothing Set.
    [TestMethod]
    [DataRow("K = 1: RenewAndMove a(K), 2", "a({0})", "after 1,9,3", DisplayName = "an element")]
    [DataRow("K = 1: LookAndMove a(K), 2", "a({0})", "after 1,1,3", DisplayName = "an element, only read")]
    [DataRow("K = 1: RenewAndMove Program.a(K), 2", "a({0})", "after 1,9,3", DisplayName = "an element, through its module")]
    [DataRow("K = 1: RenewAndMove rr(K).B, 2", "rr({0}).B", "after 1,9,3", DisplayName = "a field of an element")]
    [DataRow("K = 1: With rr(3): RenewAndMove .Bs(K), 2: End With", "rr(3).Bs({0})", "after 1,9,3", DisplayName = "an element of a field of a With block")]
    [DataRow("K = 1: With rr(K): RenewAndMove .B, 2: End With", "rr({0}).B", "after 9,2,3", DisplayName = "a field of a With block, whose record stays the one")]
    [DataRow("K = 1: RenewAndMove a(K), 7", "a({0})", "error 9 after 1,2,3", DisplayName = "an element out of the bounds")]
    [DataRow("K = 1: LookAndMove a(K), 7", "a({0})", "error 9 after 1,2,3", DisplayName = "an element out of the bounds, only read")]
    [DataRow("K = 1: RenewAndMove rr(K).B, 7", "rr({0}).B", "error 9 after 1,2,3", DisplayName = "a field of an element out of the bounds")]
    public Task ASubscriptTheProcedureChanged_SelectsTheElementSet(string statement, string boxes, string expected)
        => ExpectAsync(expected, statement, boxes);

    // a parameter of the element's own type is the element, and a call that raises an error gives nothing back.
    [TestMethod]
    [DataRow("K = 1: Same a(K), 2", "after 9,2,3", DisplayName = "a parameter of the element's type")]
    [DataRow("K = 1: MoveAndFail a(K), 2", "error 5 after 1,2,3", DisplayName = "a call that raises an error")]
    [DataRow("Renew (a(Nxt()))", "Nxt1 in1 after 1,2,3", DisplayName = "an element in parentheses")]
    public Task AnElementThatIsNotGivenBack_IsFoundOnce(string statement, string expected) => ExpectAsync(expected, statement);
}
