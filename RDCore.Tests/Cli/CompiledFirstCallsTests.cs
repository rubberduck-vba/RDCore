using RDCore.Runtime.Compiled;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// The interpreter runs the first calls of a procedure with no loop, and compiled code the calls after them, whoever makes them: a program does what it does
/// when the interpreter runs all of it, wherever between two calls the procedure is compiled.
/// </summary>
[TestClass]
public sealed class CompiledFirstCallsTests
{
    private static async Task<(string Observed, IReadOnlySet<string> Compiled, long Direct)> RunAsync(string program, VBExecutionEngine engine, int firstCalls,
        IReadOnlyList<(string Name, string Source)>? classes = null)
    {
        (string, IReadOnlySet<string>, long) seen = default;
        using var running = CompiledExecution.Running(engine, firstCalls);
        await ModuleWorkspace.InspectAsync(classes ?? [], program, (provider, run, _) =>
        {
            seen = (Observed(run), provider.Image.Compiler.Results.Where(entry => entry.Result.Body is not null).Select(entry => entry.Procedure.Name).ToHashSet(),
                provider.Image.CompiledCalls.Direct);
            return Task.CompletedTask;
        });
        return seen;
    }

    private static string Calling(int calls, params string[] lines)
        => Program(["Public Sub Main()", .. Enumerable.Range(1, calls).Select(call => $"    Debug.Print F({call})"), "End Sub", .. lines]);

    [TestMethod]
    [DataRow(3, false)]
    [DataRow(4, true)]
    public async Task AProcedureWithNoLoop_IsCompiledAtTheCallAfterItsFirstCalls(int calls, bool compiled)
    {
        CompiledExecutionTests.RequirePayloads();
        var run = await RunAsync(Calling(calls,
            "Private Function F(ByVal n As Long) As Long",
            "    If n > 2 Then F = n Else F = -n",
            "End Function"), VBExecutionEngine.Compiled, firstCalls: 3);

        Assert.AreEqual(compiled, run.Compiled.Contains("F"));
    }

    // whatever the loop is written with, one call of the procedure may run it for long.
    [TestMethod]
    [DataRow("For i = 1 To n: F = F + i: Next")]
    [DataRow("Do While i < n: i = i + 1: F = F + i: Loop")]
    [DataRow("Do: i = i + 1: F = F + i: Loop Until i >= n")]
    [DataRow("While i < n: i = i + 1: F = F + i: Wend")]
    [DataRow("Do: i = i + 1: If i > n Then Exit Do: Loop: F = i")]
    [DataRow("Again: i = i + 1: F = F + i: If i < n Then GoTo Again")]
    [DataRow("Again: i = i + 1: F = F + i: On -(i < n) GoTo Again")]
    public async Task AProcedureWithALoop_IsCompiledAtItsFirstCall(string loop)
    {
        CompiledExecutionTests.RequirePayloads();
        var run = await RunAsync(Calling(1,
            "Private Function F(ByVal n As Long) As Long",
            "    Dim i As Long",
            loop,
            "End Function"), VBExecutionEngine.Compiled, firstCalls: 3);

        CollectionAssert.Contains(run.Compiled.ToArray(), "F", run.Observed);
    }

    // a compiled loop that names three procedures: one it calls often, which it enters directly once it is compiled, one it calls once and one it never calls.
    [TestMethod]
    public async Task AProcedureACompiledLoopNames_IsCompiledOnceItIsCalledOften()
    {
        CompiledExecutionTests.RequirePayloads();
        var run = await RunAsync(Program(
            "Public Sub Main()",
            "    Dim i As Long, n As Long",
            "    For i = 1 To 20",
            "        n = n + Often(\"a\")",
            "        If i = 7 Then n = n + Once(i)",
            "        If i > 20 Then n = n + Never(i)",
            "    Next",
            "    Debug.Print n",
            "End Sub",
            "Private Function Often(ByVal s As String) As Long",
            "    Often = Len(s)",
            "End Function",
            "Private Function Once(ByVal n As Long) As Long",
            "    Once = n",
            "End Function",
            "Private Function Never(ByVal n As Long) As Long",
            "    Dim i As Long",
            "    For i = 1 To n: Never = Never + i: Next",
            "End Function"), VBExecutionEngine.Compiled, firstCalls: 3);

        StringAssert.Contains(run.Observed, "| 27 |");
        CollectionAssert.AreEquivalent(new[] { "Main", "Often" }, run.Compiled.ToArray());
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(17L, run.Direct, "every call but the first three");
        }
    }

    // two recursions, of one procedure and of two in turn, compiled while the first of their activations are on the stack: each finds it full where it did.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ARecursionCompiledWhileItRuns_RaisesError28AtTheDepthTheInterpreterDoes()
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Program(
            "Private Depth As Long",
            "Public Sub Main()",
            "    On Error Resume Next",
            "    Down 1",
            "    Debug.Print Err.Number; Depth",
            "    Err.Clear",
            "    Ping 1",
            "    Debug.Print Err.Number; Depth",
            "End Sub",
            "Private Sub Down(ByVal n As Long)",
            "    Depth = n",
            "    Down n + 1",
            "End Sub",
            "Private Sub Ping(ByVal n As Long)",
            "    Depth = n",
            "    Pong n + 1",
            "End Sub",
            "Private Sub Pong(ByVal n As Long)",
            "    Depth = n",
            "    Ping n + 1",
            "End Sub");
        var expected = await RunAsync(program, VBExecutionEngine.Interpreter, 0);
        StringAssert.StartsWith(expected.Observed, "Completed | 28 ");

        var run = await RunAsync(program, VBExecutionEngine.Compiled, 3);
        Assert.AreEqual(expected.Observed, run.Observed);
        CollectionAssert.IsSubsetOf(new[] { "Down", "Ping", "Pong" }, run.Compiled.ToArray());
    }

    private static readonly (string Name, string Source)[] Classes =
    [
        ("Counter", ModuleWorkspace.ClassModule("Counter",
            "Public Total As Long",
            "Public Function Add(ByVal n As Long) As Long",
            "    Total = Total + n",
            "    Add = Total",
            "End Function",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"over\"; Total",
            "End Sub")),
    ];

    // each program calls its procedures six times or more, so that they are compiled between two of the calls: from a loop, which is compiled at once, and
    // from a procedure that is interpreted as they are.
    [TestMethod]
    [DataRow("n = n + 1: G i, n: s = s & n & \" \"", "Sub G(ByVal i As Long, ByRef n As Long): n = n * 2 + i: End Sub", DisplayName = "a variable given by reference")]
    [DataRow("G i, t: s = s & t", "Sub G(ByVal i As Long, ByRef t As String): t = t & i: End Sub", DisplayName = "a String given by reference")]
    [DataRow("G i, v: s = s & v & TypeName(v) & \" \"", "Sub G(ByVal i As Long, ByRef v As Variant): If i Mod 2 Then v = i Else v = \"x\" & i\r\nEnd Sub", DisplayName = "a Variant given by reference")]
    [DataRow("a(i) = i: G a(i): s = s & a(i) & \" \"", "Sub G(ByRef n As Long): n = n * 3: End Sub", DisplayName = "an element given by reference")]
    [DataRow("s = s & G(i) & \" \"", "Function G(ByVal i As Long) As Long: Static k As Long: k = k + i: G = k: End Function", DisplayName = "a Static local")]
    [DataRow("Err.Clear: n = G(i): s = s & n & \"/\" & Err.Number & \" \"", "Function G(ByVal i As Long) As Long: G = 12 \\ (i - 4): End Function", DisplayName = "an error the caller handles")]
    [DataRow("Err.Clear: n = G(i): s = s & n & \"/\" & Err.Number & \" \"", "Function G(ByVal i As Long) As Long: On Error GoTo Bad: G = 12 \\ (i - 4): Exit Function\r\nBad: G = -Err.Number: Resume Next\r\nEnd Function", DisplayName = "an error it handles")]
    [DataRow("s = s & CallByName(c, \"Add\", VbMethod, i) & \" \"", "", DisplayName = "CallByName")]
    [DataRow("s = s & o.Add(i) & c.Add(i) & \" \"", "", DisplayName = "a member, late bound and early bound")]
    [DataRow("s = s & G(i) & \" \"", "Function G(ByVal i As Long) As Long: Dim k As New Counter: G = k.Add(i): End Function", DisplayName = "an object its locals hold")]
    [DataRow("s = s & G(i) & \" \"", "Function G(ByVal i As Long) As Long: If i > 0 Then G = H(i - 1) + 1\r\nEnd Function\r\nFunction H(ByVal i As Long) As Long: If i > 0 Then H = G(i - 1) * 2\r\nEnd Function", DisplayName = "two procedures that call each other")]
    [DataRow("s = s & G(i, 6) & \" \"", "Function G(ByVal i As Long, ByVal most As Long) As Long: If i < 5 Then G = i Else G = H(i, most)\r\nEnd Function\r\nFunction H(ByVal i As Long, ByVal most As Long) As Long: If i > most Then H = most Else H = -i\r\nEnd Function", DisplayName = "a procedure compiled before the one it calls")]
    [DataRow("s = s & G(i) & \" \"", "Function G(ByVal i As Long, Optional ByVal by As Double = 1.5) As Double: G = i * by: End Function", DisplayName = "an argument left out")]
    [DataRow("s = s & G(i, \"a\", 2) & \" \"", "Function G(ParamArray p() As Variant) As String: G = UBound(p) & p(0): End Function", DisplayName = "a ParamArray")]
    public async Task AProcedureCompiledBetweenTwoCalls_DoesWhatItDid(string statement, string procedures)
    {
        CompiledExecutionTests.RequirePayloads();
        const string Variables = "n As Long, t As String, s As String, v As Variant, a(1 To 9) As Long, c As New Counter, o As Object";
        var loop = Program(
            "Public Sub Main()",
            $"    Dim i As Long, {Variables}",
            "    Set o = c",
            "    On Error Resume Next",
            "    For i = 1 To 9",
            statement,
            "    Next",
            "    Debug.Print s",
            "End Sub",
            procedures);
        var none = Program([
            $"Private {Variables}",
            "Public Sub Main()",
            "    Set o = c",
            .. Enumerable.Range(1, 9).Select(call => $"    Once {call}"),
            "    Debug.Print s",
            "End Sub",
            "Private Sub Once(ByVal i As Long)",
            "    On Error Resume Next",
            statement,
            "End Sub",
            procedures]);
        foreach (var program in new[] { loop, none })
        {
            var expected = await RunAsync(program, VBExecutionEngine.Interpreter, 0, Classes);
            StringAssert.StartsWith(expected.Observed, "Completed", "the program runs to its end");
            foreach (var firstCalls in new[] { 1, 3 })
            {
                Assert.AreEqual(expected.Observed, (await RunAsync(program, VBExecutionEngine.Compiled, firstCalls, Classes)).Observed, $"{firstCalls} first calls");
            }
        }
    }
}
