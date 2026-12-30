using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call compiled code makes of a small procedure of scalars with no activation of it: what the program prints, the error it raises, where, at what depth
/// and with what stack trace, are what they are when the interpreter runs it; and what the call can't do is done by the call made as any other.
/// </summary>
[TestClass]
public sealed class CompiledBareCallTests
{
    private static async Task<(string Observed, long Bare, long GivenUp)> RunAsync(string program, VBExecutionEngine engine, string caller,
        IReadOnlyList<(string Name, string Source)> classes)
    {
        (string Observed, long Bare, long GivenUp) seen = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(classes, program, (provider, run, _) =>
        {
            var body = engine is VBExecutionEngine.Compiled ? BodyOf(provider, caller) : null;
            seen = (Observed(run), body?.BareCalls ?? 0, body?.BareCallsGivenUp ?? 0);
            return Task.CompletedTask;
        }, engine: engine);
        return seen;
    }

    // the program run by both engines: both do the same, and caller made as many calls with no activation, of which as many more gave up. Neither is said
    // under the random hand-overs, which run no call this way.
    private static async Task<string> AssertAlikeAsync(string program, long? bare, long givenUp = 0, string caller = "Go",
        params (string Name, string Source)[] classes)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, caller, classes);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, caller, classes);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        if (!CompiledExecution.HandsOverAtRandom && bare is { } expected)
        {
            Assert.AreEqual((expected, givenUp), (compiled.Bare, compiled.GivenUp), "the calls made with no activation, and those that gave up");
        }

        return compiled.Observed;
    }

    // Main prints what Go returns.
    private static string Printing(params string[] lines) => Program(["Public Sub Main()", "    Debug.Print Go()", "End Sub", .. lines]);

    // each scalar type, as two parameters passed by value, a variable and the result.
    [TestMethod]
    [DataRow("Byte", "a + b", "100", "27", "127")]
    [DataRow("Integer", "a - b", "100", "-27", "127")]
    [DataRow("Long", "a * b", "100000", "-3", "-300000")]
    [DataRow("LongLong", "a * b", "100000^", "300000^", "30000000000")]
    [DataRow("Boolean", "a And Not b", "True", "False", "True")]
    [DataRow("Currency", "a - b", "10.25@", "0.0001@", "10.2499")]
    [DataRow("Single", "a / b", "1", "3", "0.3333333")]
    [DataRow("Double", "a / b", "1", "3", "0.333333333333333")]
    [DataRow("Date", "a + b", "#1/2/2020#", "1", "1/3/2020")]
    public async Task ACallOfScalarsPassedByValue_IsMadeWithNoActivation(string type, string expression, string left, string right, string expected)
    {
        var observed = await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            $"    Dim i As Long, r As {type}, s As String",
            "    For i = 1 To 3",
            $"        r = Of2({left}, {right})",
            "        s = s & CStr(r) & \"|\"",
            "    Next",
            "    Go = s",
            "End Function",
            $"Private Function Of2(ByVal a As {type}, ByVal b As {type}) As {type}",
            $"    Dim t As {type}",
            $"    t = {expression}",
            "    Of2 = t",
            "End Function"), bare: 3);

        StringAssert.Contains(observed, $"{expected}|{expected}|{expected}|");
    }

    // the callee, or the one it calls, fails at the call numbered At: the error, its line, its stack trace and what the caller's handling makes of it.
    [TestMethod]
    [DataRow("", "a * 30000", 1, 0L, 1L, DisplayName = "an overflow in the callee, the first call")]
    [DataRow("", "a * 30000", 100, 99L, 1L, DisplayName = "an overflow in the callee, the hundredth")]
    [DataRow("", "Inner(a)", 1, 0L, 1L, DisplayName = "an overflow in the callee's callee, the first call")]
    [DataRow("", "Inner(a)", 100, 99L, 1L, DisplayName = "an overflow in the callee's callee, the hundredth")]
    [DataRow("", "1 \\ (a - 100000)", 7, 6L, 1L, DisplayName = "a division by zero")]
    [DataRow("On Error Resume Next", "a * 30000", 1, 99L, 1L, DisplayName = "an overflow, resumed after, the first call")]
    [DataRow("On Error Resume Next", "Inner(a)", 100, 99L, 1L, DisplayName = "an overflow in the callee's callee, resumed after, the hundredth")]
    [DataRow("On Error GoTo Failed", "Inner(a)", 50, 49L, 1L, DisplayName = "an overflow in the callee's callee, handled")]
    public async Task ACalleeThatFails_RaisesTheErrorTheInterpreterRaises(string handling, string expression, int at, long bare, long givenUp)
    {
        var observed = await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            $"    {handling}",
            "    Dim i As Long, r As Long, n As Long, t As Long",
            "10  For i = 1 To 100",
            $"20      If i = {at} Then n = 100000 Else n = i",
            "30      r = Outer(n)",
            "        t = t + r Mod 1000",
            "        If Err.Number <> 0 Then Go = Go & i & \"e\" & Err.Number & \"@\" & Erl & \" r=\" & r & \" \": Err.Clear",
            "    Next",
            "    Go = Go & t",
            "    Exit Function",
            "Failed:",
            "    Go = \"failed \" & i & \" e\" & Err.Number & \"@\" & Erl & \" r=\" & r & \" t=\" & t",
            "End Function",
            "Private Function Outer(ByVal a As Long) As Long",
            $"    Outer = {expression}",
            "End Function",
            "Private Function Inner(ByVal a As Long) As Long",
            "    Dim b As Long",
            "    b = a + 1",
            "    Inner = b * 30000",
            "End Function"), bare, givenUp);

        // Erl is the line of the document (RD-VBAL §6.1.2.7.1.14): the one that calls Outer is the ninth.
        StringAssert.Contains(observed, handling.Length == 0 ? "Outer@" : "e6@9");
    }

    // an operation after the call, in the statement that makes it, fails: the call is not made again, and the statement ends as the interpreter ends it.
    [TestMethod]
    public async Task AStatementThatFailsAfterTheCall_EndsAsTheInterpreterEndsIt()
        => await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            "    On Error Resume Next",
            "    Dim i As Long, r As Long, z As Long",
            "    For i = 1 To 3",
            "        z = 2 - i",
            "        r = Add(Add(i, 1), Add(i, 2)) \\ z + Add(r, 1)",
            "        Go = Go & r & \"e\" & Err.Number & \" \"",
            "        Err.Clear",
            "    Next",
            "End Function",
            "Private Function Add(ByVal a As Long, ByVal b As Long) As Long",
            "    Add = a + b",
            "End Function"), bare: null);

    // a callee that raises an error in a branch it does not often take: it gives up there, and nowhere else.
    [TestMethod]
    public async Task ACalleeThatRaisesInOneBranch_GivesUpInItAlone()
        => await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            "    On Error Resume Next",
            "    Dim i As Long, r As Long",
            "    For i = -1 To 8",
            "        r = Checked(i)",
            "        Go = Go & r & \"e\" & Err.Number & \" \"",
            "        Err.Clear",
            "    Next",
            "End Function",
            "Private Function Checked(ByVal a As Long) As Long",
            "    If a < 0 Then Err.Raise 5, , \"below zero\"",
            "    If a = 0 Then",
            "        Checked = 1",
            "        Exit Function",
            "    ElseIf a Mod 2 = 0 Then",
            "        Checked = a \\ 2",
            "    Else",
            "        Checked = 3 * a + 1",
            "    End If",
            "    If Checked > 10 Then Checked = -Checked",
            "End Function"), bare: 9, givenUp: 1);

    // calls that give up each time are begun this way four times, and no more.
    [TestMethod]
    public async Task ACalleeThatGaveUpFourTimes_IsNotTriedAgain()
        => await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            "    On Error Resume Next",
            "    Dim i As Long, r As Long",
            "    For i = 1 To 9",
            "        r = Divided(i, i Mod 1)",
            "        Go = Go & Err.Number & \" \"",
            "        Err.Clear",
            "    Next",
            "    r = Divided(6, 2)",
            "    Go = Go & r",
            "End Function",
            "Private Function Divided(ByVal a As Long, ByVal b As Long) As Long",
            "    Divided = a \\ b",
            "End Function"), bare: 0, givenUp: 4);

    // a Sub that returns nothing, and a function called as a statement.
    [TestMethod]
    public async Task ACallWhoseResultNothingReads_IsMadeWithNoActivation()
        => await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            "    Dim i As Long",
            "    For i = 1 To 3",
            "        Check i",
            "        Twice i",
            "    Next",
            "    Go = i",
            "End Function",
            "Private Sub Check(ByVal a As Long)",
            "    If a > 100 Then Err.Raise 5",
            "End Sub",
            "Private Function Twice(ByVal a As Long) As Long",
            "    Twice = a * 2",
            "End Function"), bare: 6);

    // each of the calls a recursion makes is one of the callee's: none has an activation.
    [TestMethod]
    public async Task ARecursion_IsMadeWithNoActivation()
    {
        CompiledExecutionTests.RequirePayloads();
        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync([], Printing(
            "Private Function Go() As String",
            "    Dim r As Long",
            "    r = Fib(20)",
            "    Go = r",
            "End Function",
            "Private Function Fib(ByVal n As Long) As Long",
            "    If n < 2 Then Fib = n Else Fib = Fib(n - 1) + Fib(n - 2)",
            "End Function"), (provider, run, _) =>
        {
            StringAssert.Contains(Observed(run), "| 6765 |");
            if (!CompiledExecution.HandsOverAtRandom)
            {
                Assert.AreEqual((1L, 0L), (BodyOf(provider, "Go").BareCalls, BodyOf(provider, "Fib").ActivationsMade));
            }

            return Task.CompletedTask;
        }, engine: VBExecutionEngine.Compiled);
    }

    // a recursion that ends just before the call stack is full, and one that finds no room: error 28 at the same depth, begun at the bottom of the stack and
    // near its top, reached by calls that have activations.
    [TestMethod]
    [DataRow(0, 4994, DisplayName = "begun at the bottom of the call stack")]
    [DataRow(4980, 14, DisplayName = "begun near its top")]
    public async Task ARecursionThatFillsTheCallStack_RaisesError28AtTheDepthTheInterpreterDoes(int below, int first)
    {
        var observed = await AssertAlikeAsync(Program(
            "Private Text As String",
            "Public Sub Main()",
            $"    Under {below}",
            "    Debug.Print Text",
            "End Sub",
            "Private Sub Under(ByVal n As Long)",
            "    If n > 0 Then",
            "        Under n - 1",
            "    Else",
            "        Text = Go()",
            "    End If",
            "End Sub",
            "Private Function Go() As String",
            "    On Error Resume Next",
            "    Dim n As Long, r As Long",
            $"    For n = {first} To {first + 5}",
            "        r = 0",
            "        r = Down(n)",
            "        Go = Go & r & \"e\" & Err.Number & \" \"",
            "        Err.Clear",
            "    Next",
            "End Function",
            "Private Function Down(ByVal n As Long) As Long",
            "    If n > 0 Then Down = Down(n - 1) + 1",
            "End Function"), bare: null);

        StringAssert.Contains(observed, $"{first}e0");
        StringAssert.Contains(observed, "0e28");
    }

    // a program stopped inside a recursion made with no activation, which would go on for days: it is asked to stop once the call was made.
    [TestMethod]
    public async Task AProgramCancelledInsideARecursion_Stops()
    {
        CompiledExecutionTests.RequirePayloads();
        if (CompiledExecution.HandsOverAtRandom)
        {
            Assert.Inconclusive("under the random hand-overs no call is made with no activation");
        }

        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync([], Printing(
            "Private Function Go() As String",
            "    Dim r As Long",
            "    r = Ways(64)",
            "    Go = r",
            "End Function",
            "Private Function Ways(ByVal n As Long) As Long",
            "    If n > 0 Then Ways = Ways(n - 1) And Ways(n - 1)",
            "End Function"), (provider, run, _) =>
        {
            Assert.AreNotEqual(ExecutionOutcome.Completed, run.Outcome);
            Assert.AreEqual(1L, BodyOf(provider, "Go").BareCallsGivenUp);
            return Task.CompletedTask;
        }, cancelWhen: provider => Task.Run(() =>
        {
            SpinWait.SpinUntil(() => provider.Image.Compiler.Results.Any(result => result.Procedure.Name == "Go" && result.Result.Body is { BareCalls: > 0 }));
        }), engine: VBExecutionEngine.Compiled);
    }

    // the body of a procedure the callee calls loaded again, the callee's own as it was: the next call runs it as it now is.
    [TestMethod]
    public async Task AProcedureTheCalleeCalls_LoadedAgain_IsCalledAsItNowIs()
    {
        CompiledExecutionTests.RequirePayloads();
        static string Calling(string twice) => Program(
            "Public Sub Main()",
            "    Debug.Print Outer(3)",
            "End Sub",
            "Public Function Twice(ByVal x As Long) As Long",
            $"    Twice = {twice}",
            "End Function");
        var outer = ModuleWorkspace.StandardModule("Callers",
            "Public Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long, u As Long",
            "    For i = 1 To n",
            "        u = u + Middle(i)",
            "    Next",
            "    Outer = u",
            "End Function",
            "Private Function Middle(ByVal n As Long) As Long",
            "    Middle = Twice(n) + 1",
            "End Function");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var running = CompiledExecution.Running(engine);
            await ModuleWorkspace.InspectWithModulesAsync([("Callers", outer)], Calling("x * 2"), async (provider, first, _) =>
            {
                StringAssert.Contains(Observed(first), "| 15 |");
                StringAssert.Contains(Observed(await RunWithAsync(provider, Calling("x * 3"))), "| 21 |", engine.ToString());
                if (engine is VBExecutionEngine.Compiled && !CompiledExecution.HandsOverAtRandom)
                {
                    Assert.AreEqual(3L, BodyOf(provider, "Outer").BareCalls, "the first run's calls only");
                }
            }, engine: engine);
        }
    }

    // an object let go of whose Terminate raises an error nothing handles ends the program there, whatever is called next, and however: nothing is entered.
    [TestMethod]
    [DataRow("Set b = Nothing", "r = Add(1, 1)", DisplayName = "a call with no activation, after the statement")]
    [DataRow("Set b = New Bomb", "r = Add(1, 1)", DisplayName = "the same, the object replaced")]
    [DataRow("r = Dropped() + Add(1, 1)", "r = 1", DisplayName = "in the statement, after a call that let go of it")]
    [DataRow("r = Add(Dropped(), 1)", "r = 1", DisplayName = "given what the call that let go of it returned")]
    [DataRow("Set b = Nothing", "Note", DisplayName = "a call with an activation, after the statement")]
    [DataRow("r = Dropped()", "Note", DisplayName = "after a call that let go of it")]
    public async Task ATerminateThatFails_StopsTheProgramBeforeTheNextCall(string dropping, string next)
        => await AssertAlikeAsync(Program(
            "Private b As Bomb",
            "Public Sub Main()",
            "    Set b = New Bomb",
            "    Go",
            "    Debug.Print \"after\"",
            "End Sub",
            "Private Sub Go()",
            "    On Error Resume Next",
            "    Dim i As Long, r As Long",
            "    For i = 1 To 3",
            "        r = Add(i, 1)",
            $"        If i = 2 Then {dropping}",
            $"        {next}",
            "        Debug.Print i; r; Err.Number",
            "    Next",
            "End Sub",
            "Private Sub Note()",
            "    Debug.Print \"entered\"",
            "End Sub",
            "Private Function Dropped() As Long",
            "    Set b = Nothing",
            "    Dropped = 5",
            "End Function",
            "Private Function Add(ByVal a As Long, ByVal c As Long) As Long",
            "    Add = a + c",
            "End Function"), bare: null, classes: ("Bomb", ModuleWorkspace.ClassModule("Bomb",
                "Private Sub Class_Terminate()",
                "    Err.Raise 5",
                "End Sub")));
}
