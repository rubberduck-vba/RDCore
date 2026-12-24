using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An element of fixed-length <c>String</c>s, or such a field of an element, given to a <c>String</c> parameter (<strong>MS-VBAL §5.3.1.11</strong>): its text
/// is read from the element its subscripts select when the call is made, and written to the one they select when the call returned, by reference and by value
/// alike (observed in Excel). Both engines do so.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.3.1.11 Procedure invocation argument processing")]
public sealed class FixedStringTargetFoundAgainTests
{
    // a, b, the fields F and G(3) of rs and the elements of rs(3).G hold aaaa, bbbb, cccc and dddd. Nxt returns 0, then 1, and notes each time it runs.
    // What each statement prints: what the procedure was given, the runs of Nxt, and the four texts after it.
    private static async Task ExpectAsync(string expected, string statement, string texts, params string[] declarations)
    {
        var after = string.Join(" & \",\" & ", Enumerable.Range(0, 4).Select(i => string.Format(texts, i)));
        var program = StandardModule("Program",
            [
                "Option Explicit",
                .. declarations,
                "Private Type R", "    F As String * 4", "    G(0 To 3) As String * 4", "End Type",
                "Private K As Long, Z As String, Given As String",
                "Private a(0 To 3) As String * 4, rs(0 To 3) As R, b(0 To 3) As String",
                "Private Function Nxt() As Long", "    Z = Z & \"Nxt\" & K & \" \": Nxt = K Mod 4: K = K + 1", "End Function",
                "Private Sub Put1(ByRef s As String)", "    Given = s: s = \"ZZZZ\"", "End Sub",
                "Private Sub Look1(ByRef s As String)", "    Given = s", "End Sub",
                "Private Sub Put2(ByVal s As String)", "    Given = s: s = \"ZZZZ\"", "End Sub",
                "Private Sub PutAndMove(ByRef s As String, ByVal toK As Long)", "    Given = s: s = \"ZZZZ\": K = toK", "End Sub",
                "Public Sub Main()",
                "    Dim i As Long, o As Box",
                "    Set o = New Box",
                "    For i = 0 To 3",
                "        a(i) = String$(4, Chr$(97 + i)): rs(i).F = a(i): b(i) = a(i): rs(i).G(3) = a(i): rs(3).G(i) = a(i)",
                "    Next",
                "    On Error Resume Next",
                "    " + statement,
                "    If Err.Number <> 0 Then Z = Z & \"error \" & Err.Number & \" \"",
                $"    Debug.Print \"given [\" & Given & \"] \" & Z & \"after \" & {after}",
                "End Sub",
            ]);
        (string, string)[] classes = [("Box", ClassModule("Box", "Public Sub Put3(ByRef s As String)", "    s = \"ZZZZ\"", "End Sub"))];
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            Assert.AreEqual(expected, string.Join(" | ", await RunAsync(classes, program, engine)), engine.ToString());
        }
    }

    // recorded in Excel. What a ByVal parameter was assigned is not written: the text that was read is.
    [TestMethod]
    [DataRow("Put1 a(Nxt())", "a({0})", "given [aaaa] Nxt0 Nxt1 after aaaa,ZZZZ,cccc,dddd", DisplayName = "an element, assigned")]
    [DataRow("Look1 a(Nxt())", "a({0})", "given [aaaa] Nxt0 Nxt1 after aaaa,aaaa,cccc,dddd", DisplayName = "an element, only read")]
    [DataRow("Put1 rs(Nxt()).F", "rs({0}).F", "given [aaaa] Nxt0 Nxt1 after aaaa,ZZZZ,cccc,dddd", DisplayName = "a field of an element")]
    [DataRow("Put2 a(Nxt())", "a({0})", "given [aaaa] Nxt0 Nxt1 after aaaa,aaaa,cccc,dddd", DisplayName = "an element, by value")]
    [DataRow("Given = Len(a(Nxt()))", "a({0})", "given [4] Nxt0 after aaaa,bbbb,cccc,dddd", DisplayName = "Len of an element")]
    [DataRow("Put1 b(Nxt())", "b({0})", "given [aaaa] Nxt0 after ZZZZ,bbbb,cccc,dddd", DisplayName = "an element of a String array")]
    public Task TheText_IsWrittenToTheElementTheSecondEvaluationSelects(string statement, string texts, string expected)
        => ExpectAsync(expected, statement, texts);

    // recorded in Excel: CharUpperA writes the text it is given, lstrlenA does not.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow("Given = lstrlenA(a(Nxt()))", "a({0})", "given [4] Nxt0 Nxt1 after aaaa,aaaa,cccc,dddd", DisplayName = "an element, only read")]
    [DataRow("CharUpperA a(Nxt())", "a({0})", "given [] Nxt0 Nxt1 after aaaa,AAAA,cccc,dddd", DisplayName = "an element, written")]
    [DataRow("CharUpperA rs(Nxt()).F", "rs({0}).F", "given [] Nxt0 Nxt1 after aaaa,AAAA,cccc,dddd", DisplayName = "a field of an element, written")]
    public Task TheTextADeclareLeft_IsWrittenToTheElementTheSecondEvaluationSelects(string statement, string texts, string expected)
        => ExpectAsync(expected, statement, texts,
            "Private Declare PtrSafe Function lstrlenA Lib \"kernel32\" (ByVal s As String) As Long",
            "Private Declare PtrSafe Function CharUpperA Lib \"user32\" (ByVal s As String) As LongPtr");

    // the second evaluation comes after the call and sees what the call changed: a subscript the procedure moved, and the error it raises when it is out of
    // the bounds, with nothing written (recorded in Excel for an element of an Object parameter; expected to be the same for a String).
    [TestMethod]
    [DataRow("PutAndMove a(K), 2", "a({0})", "given [aaaa] after aaaa,bbbb,ZZZZ,dddd", DisplayName = "an element")]
    [DataRow("PutAndMove rs(K).F, 2", "rs({0}).F", "given [aaaa] after aaaa,bbbb,ZZZZ,dddd", DisplayName = "a field of an element")]
    [DataRow("PutAndMove rs(K).G(3), 2", "rs({0}).G(3)", "given [aaaa] after aaaa,bbbb,ZZZZ,dddd", DisplayName = "an element of a field of an element")]
    [DataRow("With rs(3): PutAndMove .G(K), 2: End With", "rs(3).G({0})", "given [aaaa] after aaaa,bbbb,ZZZZ,dddd", DisplayName = "an element of a field of a With block")]
    [DataRow("PutAndMove Program.a(K), 2", "a({0})", "given [aaaa] after aaaa,bbbb,ZZZZ,dddd", DisplayName = "an element, through its module")]
    [DataRow("PutAndMove a(K), 9", "a({0})", "given [aaaa] error 9 after aaaa,bbbb,cccc,dddd", DisplayName = "an element out of the bounds")]
    [DataRow("PutAndMove rs(K).F, 9", "rs({0}).F", "given [aaaa] error 9 after aaaa,bbbb,cccc,dddd", DisplayName = "a field of an element out of the bounds")]
    [DataRow("PutAndMove rs(K).G(3), 9", "rs({0}).G(3)", "given [aaaa] error 9 after aaaa,bbbb,cccc,dddd", DisplayName = "an element of a field of an element out of the bounds")]
    public Task ASubscriptTheProcedureChanged_SelectsTheElementWritten(string statement, string texts, string expected)
        => ExpectAsync(expected, statement, texts);

    // a member call evaluates the calls among its arguments before its target, and knows what they returned until it is over: Nxt runs again all the same.
    [TestMethod]
    public Task AFunctionInTheTarget_RunsAgain_ForAMemberCall()
        => ExpectAsync("given [] Nxt0 Nxt1 after aaaa,ZZZZ,cccc,dddd", "o.Put3 a(Nxt())", "a({0})");
}
