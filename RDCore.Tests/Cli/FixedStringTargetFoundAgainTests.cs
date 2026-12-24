using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// An element of an array of fixed-length <c>String</c>s, or such a field of an element, given to a <c>String</c> parameter (<strong>MS-VBAL §5.3.1.11</strong>):
/// its text is read from the element the first evaluation of its subscripts selects, and written to the one the second selects, by reference and by value alike
/// (observed in Excel). The second evaluation comes when the call returned, and sees what the call changed. Both engines do so.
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
                "Private v As String * 4, r1 As R",
                "Private Function Nxt() As Long", "    Z = Z & \"Nxt\" & K & \" \": Nxt = K Mod 4: K = K + 1", "End Function",
                "Private Sub Put1(ByRef s As String)", "    Given = s: s = \"ZZZZ\"", "End Sub",
                "Private Sub Look1(ByRef s As String)", "    Given = s", "End Sub",
                "Private Sub Put2(ByVal s As String)", "    Given = s: s = \"ZZZZ\"", "End Sub",
                "Private Sub PutAndMove(ByRef s As String, ByVal toK As Long)", "    Given = s: s = \"ZZZZ\": K = toK", "End Sub",
                "Private Sub LookAndMove(ByRef s As String, ByVal toK As Long)", "    Given = s: K = toK", "End Sub",
                "Private Sub SetAll(ByVal s As String)", "    Given = s: s = \"ZZZZ\"",
                "    a(0) = \"news\": rs(0).F = \"news\": v = \"news\": r1.F = \"news\"", "End Sub",
                "Private Sub SetByRef(ByRef s As String)", "    Given = s: a(0) = \"news\": v = \"news\"", "End Sub",
                "Private Sub SetAndFail(ByVal s As String)", "    Given = s: v = \"news\": Err.Raise 5", "End Sub",
                "Private Sub PutBoth(ByRef s As String, ByRef t As String)", "    Given = s & t: s = \"XXXX\": t = \"YYYY\"", "End Sub",
                "Private Sub PutLast(ByVal s As String, ByRef t As String)", "    Given = s & t: t = \"YYYY\"", "End Sub",
                "Private Sub PutFirst(ByRef s As String, ByVal t As String)", "    Given = s & t: s = \"XXXX\"", "End Sub",
                "Public Sub Main()",
                "    Dim i As Long, o As Box",
                "    Set o = New Box",
                "    For i = 0 To 3",
                "        a(i) = String$(4, Chr$(97 + i)): rs(i).F = a(i): b(i) = a(i): rs(i).G(3) = a(i): rs(3).G(i) = a(i)",
                "    Next",
                "    v = \"aaaa\": r1.F = \"aaaa\"",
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

    // recorded in Excel, but for the element in parentheses, recorded for a Declare (OS4). What a ByVal parameter was assigned is not
    // written: the text that was read is.
    [TestMethod]
    [DataRow("Put1 a(Nxt())", "a({0})", "given [aaaa] Nxt0 Nxt1 after aaaa,ZZZZ,cccc,dddd", DisplayName = "an element, assigned")]
    [DataRow("Look1 a(Nxt())", "a({0})", "given [aaaa] Nxt0 Nxt1 after aaaa,aaaa,cccc,dddd", DisplayName = "an element, only read")]
    [DataRow("Put1 rs(Nxt()).F", "rs({0}).F", "given [aaaa] Nxt0 Nxt1 after aaaa,ZZZZ,cccc,dddd", DisplayName = "a field of an element")]
    [DataRow("Put2 a(Nxt())", "a({0})", "given [aaaa] Nxt0 Nxt1 after aaaa,aaaa,cccc,dddd", DisplayName = "an element, by value")]
    [DataRow("Put2 (a(Nxt()))", "a({0})", "given [aaaa] Nxt0 Nxt1 after aaaa,aaaa,cccc,dddd", DisplayName = "an element in parentheses, by value")]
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

    // recorded in Excel (FSb, FSc) for an element and a field of an element: the second evaluation sees the subscript the procedure moved, and raises error 9
    // when it is out of the bounds, with nothing written.
    [TestMethod]
    [DataRow("PutAndMove a(K), 2", "a({0})", "given [aaaa] after aaaa,bbbb,ZZZZ,dddd", DisplayName = "an element")]
    [DataRow("PutAndMove rs(K).F, 2", "rs({0}).F", "given [aaaa] after aaaa,bbbb,ZZZZ,dddd", DisplayName = "a field of an element")]
    [DataRow("PutAndMove rs(K).G(3), 2", "rs({0}).G(3)", "given [aaaa] after aaaa,bbbb,ZZZZ,dddd", DisplayName = "an element of a field of an element")]
    [DataRow("With rs(3): PutAndMove .G(K), 2: End With", "rs(3).G({0})", "given [aaaa] after aaaa,bbbb,ZZZZ,dddd", DisplayName = "an element of a field of a With block")]
    [DataRow("PutAndMove Program.a(K), 2", "a({0})", "given [aaaa] after aaaa,bbbb,ZZZZ,dddd", DisplayName = "an element, through its module")]
    [DataRow("LookAndMove a(K), 1", "a({0})", "given [aaaa] after aaaa,aaaa,cccc,dddd", DisplayName = "an element, only read")]
    [DataRow("LookAndMove a(K), 9", "a({0})", "given [aaaa] error 9 after aaaa,bbbb,cccc,dddd", DisplayName = "an element out of the bounds, only read")]
    [DataRow("PutAndMove a(K), -1", "a({0})", "given [aaaa] error 9 after aaaa,bbbb,cccc,dddd", DisplayName = "an element below the bounds")]
    [DataRow("PutAndMove a(K), 9", "a({0})", "given [aaaa] error 9 after aaaa,bbbb,cccc,dddd", DisplayName = "an element out of the bounds")]
    [DataRow("PutAndMove rs(K).F, 9", "rs({0}).F", "given [aaaa] error 9 after aaaa,bbbb,cccc,dddd", DisplayName = "a field of an element out of the bounds")]
    [DataRow("PutAndMove rs(K).G(3), 9", "rs({0}).G(3)", "given [aaaa] error 9 after aaaa,bbbb,cccc,dddd", DisplayName = "an element of a field of an element out of the bounds")]
    public Task ASubscriptTheProcedureChanged_SelectsTheElementWritten(string statement, string texts, string expected)
        => ExpectAsync(expected, statement, texts);

    // recorded in Excel (FSa, WB8): the text that was read goes over what the procedure assigned the variable itself, by value and by reference alike. By value,
    // parentheses around the argument change nothing.
    [TestMethod]
    [DataRow("SetAll a(0)", "a({0})", "given [aaaa] after aaaa,bbbb,cccc,dddd", DisplayName = "an element")]
    [DataRow("SetAll rs(0).F", "rs({0}).F", "given [aaaa] after aaaa,bbbb,cccc,dddd", DisplayName = "a field of an element")]
    [DataRow("SetAll v", "v", "given [aaaa] after aaaa,aaaa,aaaa,aaaa", DisplayName = "a variable")]
    [DataRow("SetAll (v)", "v", "given [aaaa] after aaaa,aaaa,aaaa,aaaa", DisplayName = "a variable in parentheses")]
    [DataRow("SetByRef a(0)", "a({0})", "given [aaaa] after aaaa,bbbb,cccc,dddd", DisplayName = "an element, by reference")]
    public Task AVariableTheProcedureAssigned_HoldsTheTextThatWasRead(string statement, string texts, string expected)
        => ExpectAsync(expected, statement, texts);

    // as the variable and the field of an element above (a field of a record variable has no row of its own).
    [TestMethod]
    public Task AFieldTheProcedureAssigned_HoldsTheTextThatWasRead()
        => ExpectAsync("given [aaaa] after aaaa,aaaa,aaaa,aaaa", "SetAll r1.F", "r1.F");

    // nothing is written back for a ByRef argument in parentheses (recorded in Excel, WB9), or by a call that raised an error: the variable
    // keeps what the procedure assigned.
    [TestMethod]
    [DataRow("SetByRef (v)", "v", "given [aaaa] after news,news,news,news", DisplayName = "a variable in parentheses, by reference")]
    [DataRow("SetAndFail v", "v", "given [aaaa] error 5 after news,news,news,news", DisplayName = "a call that raises an error")]
    public Task AVariableTheProcedureAssigned_IsKept(string statement, string texts, string expected)
        => ExpectAsync(expected, statement, texts);

    // recorded in Excel (WB1, WB2, WB3, WB6, WB12): the arguments are written back in the order they are written in, though evaluated in another. The
    // last one stays in a variable given twice, a ByVal one's text too, and the first argument's function is the first to run again.
    [TestMethod]
    [DataRow("PutLast v, v", "v", "given [aaaaaaaa] after YYYY,YYYY,YYYY,YYYY", DisplayName = "by value, then by reference")]
    [DataRow("PutFirst v, v", "v", "given [aaaaaaaa] after aaaa,aaaa,aaaa,aaaa", DisplayName = "by reference, then by value")]
    [DataRow("PutBoth v, v", "v", "given [aaaaaaaa] after YYYY,YYYY,YYYY,YYYY", DisplayName = "both by reference")]
    [DataRow("PutBoth t:=v, s:=v", "v", "given [aaaaaaaa] after XXXX,XXXX,XXXX,XXXX", DisplayName = "named, the first parameter's last")]
    [DataRow("PutBoth a(Nxt()), a(Nxt())", "a({0})", "given [aaaabbbb] Nxt0 Nxt1 Nxt2 Nxt3 after aaaa,bbbb,XXXX,YYYY", DisplayName = "a function in both targets")]
    public Task TheArguments_AreWrittenBack_InTheOrderTheyAreWrittenIn(string statement, string texts, string expected)
        => ExpectAsync(expected, statement, texts);

    // a member call evaluates the calls among its arguments before its target, and knows what they returned until it is over: Nxt runs again all the same.
    [TestMethod]
    public Task AFunctionInTheTarget_RunsAgain_ForAMemberCall()
        => ExpectAsync("given [] Nxt0 Nxt1 after aaaa,ZZZZ,cccc,dddd", "o.Put3 a(Nxt())", "a({0})");
}
