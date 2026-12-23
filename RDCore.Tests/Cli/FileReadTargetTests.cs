using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>Input #</c> and <c>Get</c> read into any variable expression a Let assignment takes (<strong>MS-VBAL §5.4.5.10</strong>,
/// <strong>§5.4.5.12</strong>): an element of an array, a field of a record, a variable named through its module, a member of an object. Each program
/// writes the file it reads, in the workspace's folder, and runs in the interpreter and in compiled code alike.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.5.10 Input")]
[TestCategory("MS-VBAL 5.4.5.12 Get")]
public sealed class FileReadTargetTests
{
    [TestMethod]
    public async Task InputReadsIntoAnElement()
        => await AssertPrintsAsync("1 2 3",
            "Public Sub Main()",
            "    Dim a(1 To 3) As Long, i As Long",
            WriteText("1,2,3"),
            "    Open P For Input As #1",
            "    For i = 1 To 3: Input #1, a(i): Next",
            "    Close #1",
            "    Debug.Print a(1) & \" \" & a(2) & \" \" & a(3)",
            "End Sub");

    [TestMethod]
    public async Task InputReadsIntoAFieldOfARecord_InAWithBlockAndOfAnElement()
        => await AssertPrintsAsync("7 8 abc x",
            "Private Type TR",
            "    N As Long",
            "    Title As String",
            "End Type",
            "Public Sub Main()",
            "    Dim r As TR, w As TR, rs(2) As TR, v(2) As Variant",
            WriteText("7,8,\"abc\",\"x\""),
            "    Open P For Input As #1",
            "    Input #1, r.N",
            "    With w",
            "        Input #1, .N",
            "    End With",
            "    Input #1, rs(2).Title, v(1)",
            "    Close #1",
            "    Debug.Print r.N & \" \" & w.N & \" \" & rs(2).Title & \" \" & v(1)",
            "End Sub");

    [TestMethod]
    public async Task InputAndGetReadIntoAVariableNamedThroughItsModule()
        => await AssertPrintsAsync("5 6 7", [], [("Module1", ModuleWorkspace.StandardModule("Module1", "Public X As Long", "Public Items(3) As Long"))],
            "Public Sub Main()",
            "    Dim n As Long",
            WriteText("5,6"),
            "    Open P For Input As #1",
            "    Input #1, Module1.X, Module1.Items(2)",
            "    Close #1",
            "    Dim first As String: first = Module1.X & \" \" & Module1.Items(2)",
            "    Open P For Binary As #1",
            "    n = 7: Put #1, 1, n",
            "    Get #1, 1, Module1.X",
            "    Close #1",
            "    Debug.Print first & \" \" & Module1.X",
            "End Sub");

    // a member of an object: MS-VBA's answer is assumed, not recorded - the value is written, through the Property Let for a property.
    [TestMethod]
    public async Task InputAndGetReadIntoAMemberOfAnObject()
        => await AssertPrintsAsync("3 4 9 9", [("C", ModuleWorkspace.ClassModule("C",
                "Public N As Long",
                "Private v As Long",
                "Public Property Get V1() As Long",
                "    V1 = v",
                "End Property",
                "Public Property Let V1(ByVal x As Long)",
                "    v = x",
                "End Property"))], [],
            "Public Sub Main()",
            "    Dim o As New C, x As Long",
            WriteText("3,4"),
            "    Open P For Input As #1",
            "    Input #1, o.N, o.V1",
            "    Close #1",
            "    Dim first As String: first = o.N & \" \" & o.V1",
            "    Open P For Binary As #1",
            "    x = 9: Put #1, 1, x",
            "    Get #1, 1, o.N",
            "    Get #1, 1, o.V1",
            "    Close #1",
            "    Debug.Print first & \" \" & o.N & \" \" & o.V1",
            "End Sub");

    // each item is resolved when its turn comes: assumed from MS-VBAL §5.4.5.10, not recorded.
    [TestMethod]
    public async Task InputResolvesAnItemAfterTheItemsBeforeItAreAssigned()
        => await AssertPrintsAsync("2 0 7",
            "Public Sub Main()",
            "    Dim a(3) As Long, i As Long",
            WriteText("2,7"),
            "    i = 1",
            "    Open P For Input As #1",
            "    Input #1, i, a(i)",
            "    Close #1",
            "    Debug.Print i & \" \" & a(1) & \" \" & a(2)",
            "End Sub");

    [TestMethod]
    public async Task GetReadsIntoAnElementAndAField()
        => await AssertPrintsAsync("11 22 33",
            "Private Type TR",
            "    N As Long",
            "End Type",
            "Public Sub Main()",
            "    Dim a(2) As Long, d() As Long, r As TR, x As Long",
            "    ReDim d(2)",
            "    Open P For Binary As #1",
            "    x = 11: Put #1, 1, x",
            "    x = 22: Put #1, , x",
            "    x = 33: Put #1, , x",
            "    Get #1, 1, a(1)",
            "    Get #1, , d(2)",
            "    Get #1, , r.N",
            "    Close #1",
            "    Debug.Print a(1) & \" \" & d(2) & \" \" & r.N",
            "End Sub");

    // a Binary-mode String is as long as what the target already holds; a fixed-length one is as long as it is declared.
    [TestMethod]
    public async Task GetReadsAsMuchIntoAStringTargetAsItHolds()
        => await AssertPrintsAsync("[ab] [cde] [fg ]",
            "Private Type TR",
            "    S As String",
            "    F As String * 3",
            "End Type",
            "Public Sub Main()",
            "    Dim s(1) As String, r As TR",
            WriteText("abcdefg "),
            "    s(1) = \"--\": r.S = \"---\"",
            "    Open P For Binary As #1",
            "    Get #1, 1, s(1)",
            "    Get #1, , r.S",
            "    Get #1, , r.F",
            "    Close #1",
            "    Debug.Print \"[\" & s(1) & \"] [\" & r.S & \"] [\" & r.F & \"]\"",
            "End Sub");

    [TestMethod]
    public async Task GetFillsARecordThatIsAnElement_AndAFixedArrayThatIsAField()
        => await AssertPrintsAsync("42 513 42 1 2",
            "Private Type TPair",
            "    A As Byte",
            "    B As Integer",
            "End Type",
            "Private Type THold",
            "    V(1 To 3) As Byte",
            "End Type",
            "Public Sub Main()",
            "    Dim rs(1 To 2) As TPair, h As THold, x As Byte, n As Integer",
            "    Open P For Binary As #1",
            "    x = 42: Put #1, 1, x",
            "    n = 513: Put #1, , n",
            "    Get #1, 1, rs(2)",
            "    Get #1, 1, h.V",
            "    Close #1",
            "    Debug.Print rs(2).A & \" \" & rs(2).B & \" \" & h.V(1) & \" \" & h.V(2) & \" \" & h.V(3)",
            "End Sub");

    // in Binary mode a resizable array is filled to its own bounds; in Random mode it is sized to the bounds the record gives.
    [TestMethod]
    public async Task GetReadsIntoAResizableArrayThatIsAField()
        => await AssertPrintsAsync("7 8 | 1 3 7 8 9",
            "Private Type THold",
            "    V() As Byte",
            "End Type",
            "Public Sub Main()",
            "    Dim b As THold, r As THold, src() As Byte",
            "    ReDim src(1 To 3): src(1) = 7: src(2) = 8: src(3) = 9",
            "    Open P For Random As #1 Len = 64",
            "    Put #1, 1, src",
            "    Get #1, 1, r.V",
            "    Close #1",
            "    Open P & \"b\" For Binary As #1",
            "    Put #1, 1, src",
            "    ReDim b.V(1 To 2)",
            "    Get #1, 1, b.V",
            "    Close #1",
            "    Debug.Print b.V(1) & \" \" & b.V(2) & \" | \" & LBound(r.V) & \" \" & UBound(r.V) & \" \" & r.V(1) & \" \" & r.V(2) & \" \" & r.V(3)",
            "End Sub");

    // Nxt is called once for each statement: assumed, not recorded.
    [TestMethod]
    public async Task ASubscriptOfATargetIsEvaluatedOnce()
        => await AssertPrintsAsync("1 1 1 1 | 5 5 2 5",
            "Private Type TR",
            "    N As Long",
            "End Type",
            "Private Calls As Long",
            "Private Function Nxt() As Long",
            "    Calls = Calls + 1: Nxt = Calls",
            "End Function",
            "Public Sub Main()",
            "    Dim a(4) As Long, g(4) As Long, s(4) As String, rs(4) As TR, x As Long, c As String",
            WriteText("5"),
            "    Open P For Input As #1",
            "    Input #1, a(Nxt())",
            "    Close #1",
            "    c = Calls",
            "    Open P For Binary As #1",
            "    x = 5: Put #1, 1, x",
            "    Calls = 0: Get #1, 1, g(Nxt()): c = c & \" \" & Calls",
            "    Calls = 0: s(1) = \"ab\": Get #1, 1, s(Nxt()): c = c & \" \" & Calls",
            "    Calls = 0: Get #1, 1, rs(Nxt()): c = c & \" \" & Calls",
            "    Close #1",
            "    Debug.Print c & \" | \" & a(1) & \" \" & g(1) & \" \" & Len(s(1)) & \" \" & rs(1).N",
            "End Sub");

    [TestMethod]
    public async Task ASubscriptOutOfRangeIsError9()
        => await AssertPrintsAsync("9 9 9 9",
            "Private Type TR",
            "    N As Long",
            "End Type",
            "Public Sub Main()",
            "    Dim a(2) As Long, s(2) As String, rs(2) As TR, x As Long, e As String",
            WriteText("5"),
            "    On Error Resume Next",
            "    Open P For Input As #1",
            "    Input #1, a(9)",
            "    e = Err.Number: Err.Clear",
            "    Close #1",
            "    Open P For Binary As #1",
            "    x = 5: Put #1, 1, x",
            "    Get #1, 1, a(9)",
            "    e = e & \" \" & Err.Number: Err.Clear",
            "    Get #1, 1, s(9)",
            "    e = e & \" \" & Err.Number: Err.Clear",
            "    Get #1, 1, rs(9)",
            "    e = e & \" \" & Err.Number: Err.Clear",
            "    Close #1",
            "    Debug.Print e",
            "End Sub");

    [TestMethod]
    public async Task InputReadsIntoTheResultOfTheFunctionItIsWrittenIn()
        => await AssertPrintsAsync("12",
            "Public Sub Main()",
            WriteText("12"),
            "    Debug.Print Total(P)",
            "End Sub",
            "Private Function Total(ByVal path As String) As Long",
            "    Open path For Input As #1",
            "    Input #1, Total",
            "    Close #1",
            "End Function");

    // the lines of a procedure that write text to the file the program reads.
    private static string WriteText(string text)
        => $"    Open P For Output As #1: Print #1, \"{text.Replace("\"", "\"\"")}\": Close #1";

    private static Task AssertPrintsAsync(string expected, params string[] program)
        => AssertPrintsAsync(expected, [], [], program);

    // the program run in both engines, with a file name of its own as the constant P: what each prints, or how it ends, is in the message of a failure.
    private static async Task AssertPrintsAsync(string expected, (string Name, string Source)[] classes, (string Name, string Source)[] modules,
        params string[] program)
    {
        var source = Program([$"Private Const P As String = \"read-target-{Guid.NewGuid():N}.dat\"", .. program]);
        var interpreted = await RunAsync(source, VBExecutionEngine.Interpreter, classes, modules);
        CompiledExecutionTests.RequirePayloads();
        var compiled = await RunAsync(source, VBExecutionEngine.Compiled, classes, modules);

        var message = $"interpreter: {interpreted}; compiled: {compiled}";
        StringAssert.Contains(interpreted, $"Completed | {expected} |", message);
        StringAssert.Contains(compiled, $"Completed | {expected} |", message);
    }

    private static async Task<string> RunAsync(string program, VBExecutionEngine engine, (string Name, string Source)[] classes,
        (string Name, string Source)[] modules)
    {
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(classes, program, (_, run, _) =>
        {
            observed = Observed(run);
            return Task.CompletedTask;
        }, engine: engine, modules: modules);
        return observed;
    }
}
