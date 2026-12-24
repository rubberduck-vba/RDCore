using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A statement that reads its target and then writes it evaluates the target once: a function that gives a subscript, or the object the target is a member
/// of, is called one time, and the element that was read is the one that is written (MS-VBAL §5.4.3.3 to §5.4.3.9). <c>NextRow</c> returns 1, then 2, and
/// so on, so a second call selects another record. Each program runs in the interpreter and in compiled code alike.
/// </summary>
[TestClass]
public sealed class StatementTargetEvaluatedOnceTests
{
    [TestMethod]
    [DataRow("", "ReDim Recs(NextRow()).Vals(1 To 4)", "Up(1) & \" \" & Up(2) & \" \" & Up(3)", "4 -1 -1", 1, DisplayName = "ReDim")]
    [DataRow("ReDim Recs(1).Vals(1 To 2): Recs(1).Vals(1) = 7", "ReDim Preserve Recs(NextRow()).Vals(1 To 4)", "Up(1) & \" \" & Recs(1).Vals(1) & \" \" & Up(2)",
        "4 7 -1", 1, DisplayName = "ReDim Preserve")]
    [DataRow("ReDim Recs(1).Vals(1 To 2): ReDim Recs(2).Vals(1 To 2): ReDim Recs(3).Vals(1 To 2)", "Erase Recs(NextRow()).Vals",
        "Up(1) & \" \" & Up(2) & \" \" & Up(3)", "-1 2 2", 1, DisplayName = "Erase")]
    [DataRow("", "ReDim Recs(NextRow()).Kids(NextRow()).Vals(1 To 2)", "Up(1)", "-1", 2, DisplayName = "ReDim, two index lists")]
    [DataRow("", "Grow", "Up(1) & \" \" & Up(2) & \" \" & Up(3)", "2 2 -1", 2, DisplayName = "ReDim, a bound that runs the statement again")]
    [DataRow("Dim v As Variant: v = Array(0, Array(1), Array(2), Array(3))", "Erase v(NextRow())", "IsEmptyArray(v(1)) & \" \" & v(2)(0) & \" \" & v(3)(0)",
        "True 2 3", 1, DisplayName = "Erase, an element of a Variant's array")]
    [DataRow("Fill", "Mid(Recs(NextRow()).Txt, 1, 1) = \"x\"", "Recs(1).Txt & \" \" & Recs(2).Txt", "xbc abc", 1, DisplayName = "Mid")]
    [DataRow("Fill", "LSet Recs(NextRow()).Txt = \"x\"", "\"[\" & Recs(1).Txt & \"] \" & Recs(2).Txt", "[x  ] abc", 1, DisplayName = "LSet")]
    public async Task TheSubscriptsOfTheTarget_AreEvaluatedOnce(string before, string statement, string printed, string expected, int calls)
        => await AssertRunsAsync([], Program(
            "Private Type TKid",
            "    Vals() As Long",
            "End Type",
            "Private Type TRec",
            "    Txt As String",
            "    Vals() As Long",
            "    Kids(1 To 9) As TKid",
            "End Type",
            "Private Recs(1 To 9) As TRec",
            "Private calls As Long",
            "Private Function NextRow() As Long",
            "    calls = calls + 1",
            "    NextRow = calls",
            "End Function",
            "Private Function Up(ByVal row As Long) As Long",
            "    On Error Resume Next",
            "    Up = -1",
            "    Up = UBound(Recs(row).Vals)",
            "End Function",
            "Private Function IsEmptyArray(ByVal held As Variant) As Boolean",
            "    Dim bound As Long",
            "    On Error Resume Next",
            "    bound = -1",
            "    bound = UBound(held)",
            "    IsEmptyArray = bound = -1",
            "End Function",
            "Private Sub Fill()",
            "    Dim i As Long",
            "    For i = 1 To 9",
            "        Recs(i).Txt = \"abc\"",
            "    Next",
            "End Sub",
            "Private Sub Grow()",
            "    ReDim Recs(NextRow()).Vals(1 To Again())",
            "End Sub",
            "Private Function Again() As Long",
            "    If calls < 2 Then Grow",
            "    Again = 2",
            "End Function",
            "Public Sub Main()",
            $"    {before}",
            $"    {statement}",
            $"    Debug.Print {printed} & \" calls \" & calls",
            "End Sub"), $"| {expected} calls {calls} |");

    [TestMethod]
    [DataRow("GetBox().V(1) = 5", "held.V(1)", "5", DisplayName = "an element of the array a public Variant holds")]
    [DataRow("Set GetBox().V(1) = held.Kept", "(held.V(1) Is held.Kept)", "True", DisplayName = "Set of an element of the array a public Variant holds")]
    [DataRow("GetBox().Item(1) = 5", "held.Kept.Value", "5", DisplayName = "the default member of what a Property Get returns")]
    public async Task TheObjectTheTargetIsAMemberOf_IsEvaluatedOnce(string statement, string printed, string expected)
        => await AssertRunsAsync(
        [
            ("Leaf", ModuleWorkspace.ClassModule("Leaf",
                "Private mValue As Long",
                "Public Property Get Value() As Long", "Attribute Value.VB_UserMemId = 0", "    Value = mValue", "End Property",
                "Public Property Let Value(ByVal given As Long)", "Attribute Value.VB_UserMemId = 0", "    mValue = given", "End Property")),
            ("Box", ModuleWorkspace.ClassModule("Box",
                "Public V As Variant",
                "Public Kept As Leaf",
                "Public Property Get Item(ByVal index As Long) As Leaf", "    Set Item = Kept", "End Property")),
        ], Program(
            "Private held As Box",
            "Private calls As Long",
            "Private Function GetBox() As Box",
            "    calls = calls + 1",
            "    Set GetBox = held",
            "End Function",
            "Public Sub Main()",
            "    Set held = New Box",
            "    Set held.Kept = New Leaf",
            "    held.V = Array(0, 0)",
            $"    {statement}",
            $"    Debug.Print {printed} & \" calls \" & calls",
            "End Sub"), $"| {expected} calls 1 |");

    // MS-VBAL §5.4.3.5: the text a Mid statement replaces in is the one its target holds once start and the value are evaluated. The first two rows are
    // recorded in Excel 16.0.20625 ("zQzz" and "yQyy"); MidB, a field and a ByRef parameter follow from them. The order of the target's subscript and the
    // operands (the last row) is RD-VBA's own, not recorded.
    [TestMethod]
    [DataRow("s = \"abcd\": Mid(s, P(2), 1) = \"Q\"", "s", "zQzz", DisplayName = "start changes the variable")]
    [DataRow("s = \"abcd\": Mid(s, 2, 1) = V()", "s", "yQyy", DisplayName = "the value changes the variable")]
    [DataRow("s = \"abcd\": MidB(s, P(3), 2) = \"Q\"", "s", "zQzz", DisplayName = "MidB, start changes the variable")]
    [DataRow("s = \"abcd\": MidB(s, 3, 2) = V()", "s", "yQyy", DisplayName = "MidB, the value changes the variable")]
    [DataRow("Rec.Txt = \"abcd\": Mid(Rec.Txt, P(2), 1) = \"Q\"", "Rec.Txt", "zQzz", DisplayName = "start changes a record's field")]
    [DataRow("Rec.Txt = \"abcd\": Mid(Rec.Txt, 2, 1) = V()", "Rec.Txt", "yQyy", DisplayName = "the value changes a record's field")]
    [DataRow("s = \"abcd\": ChangeByStart s", "s", "zQzz", DisplayName = "start changes a ByRef parameter")]
    [DataRow("s = \"abcd\": ChangeByValue s", "s", "yQyy", DisplayName = "the value changes a ByRef parameter")]
    [DataRow("s = \"abcd\": Mid(s, 2, 2) = \"XY\"", "s", "aXYd", DisplayName = "constants")]
    [DataRow("s = \"abcd\": Mid(s, 3) = \"XY\"", "s", "abXY", DisplayName = "no length")]
    [DataRow("Items(1) = \"abc\": Items(2) = \"abc\": Mid(Items(F(1, \"t\")), F(2, \"s\"), F(1, \"l\")) = G(\"v\")",
        "Items(1) & \" \" & Items(2) & \" \" & trail", "aQc abc tslv", DisplayName = "the target's subscript is evaluated once, first")]
    public async Task AMidStatement_ReplacesInTheTextItsTargetHoldsAfterTheOperands(string statement, string printed, string expected)
        => await AssertRunsAsync([], Program(
            "Private Type TRec",
            "    Txt As String",
            "End Type",
            "Private s As String",
            "Private Rec As TRec",
            "Private Items(1 To 2) As String",
            "Private trail As String",
            "Private Function P(ByVal n As Long) As Long",
            "    s = \"zzzz\": Rec.Txt = \"zzzz\"",
            "    P = n",
            "End Function",
            "Private Function V() As String",
            "    s = \"yyyy\": Rec.Txt = \"yyyy\"",
            "    V = \"Q\"",
            "End Function",
            "Private Function F(ByVal n As Long, ByVal mark As String) As Long",
            "    trail = trail & mark",
            "    F = n",
            "End Function",
            "Private Function G(ByVal mark As String) As String",
            "    trail = trail & mark",
            "    G = \"Q\"",
            "End Function",
            "Private Sub ChangeByStart(ByRef t As String)",
            "    Mid(t, P(2), 1) = \"Q\"",
            "End Sub",
            "Private Sub ChangeByValue(ByRef t As String)",
            "    Mid(t, 2, 1) = V()",
            "End Sub",
            "Public Sub Main()",
            $"    {statement}",
            $"    Debug.Print {printed}",
            "End Sub"), $"| {expected} |");

    private static async Task AssertRunsAsync((string Name, string Source)[] classes, string program, string expected)
    {
        var interpreted = await RunAsync(classes, program, VBExecutionEngine.Interpreter);
        CompiledExecutionTests.RequirePayloads();
        var compiled = await RunAsync(classes, program, VBExecutionEngine.Compiled);
        StringAssert.Contains(interpreted, expected, $"interpreter: {interpreted}; compiled: {compiled}");
        StringAssert.Contains(compiled, expected, $"interpreter: {interpreted}; compiled: {compiled}");
    }

    private static async Task<string> RunAsync((string Name, string Source)[] classes, string program, VBExecutionEngine engine)
    {
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(classes, program, (_, run, _) =>
        {
            observed = Observed(run);
            return Task.CompletedTask;
        }, engine: engine);
        return observed;
    }
}
