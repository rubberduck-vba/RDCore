using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call compiled code makes of a small procedure of scalars with no activation of it: what the program prints, the error it raises, where, at what depth
/// and with what stack trace, are what they are when the interpreter runs it; and what the call can't do is done by the call made as any other. The first
/// time a call is made, it is made as any other.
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
    internal static async Task<string> AssertAlikeAsync(string program, long? bare, long givenUp = 0, string caller = "Go",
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
    internal static string Printing(params string[] lines) => Program(["Public Sub Main()", "    Debug.Print Go()", "End Sub", .. lines]);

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
            "End Function"), bare: 2);

        StringAssert.Contains(observed, $"{expected}|{expected}|{expected}|");
    }

    // the callee, or the one it calls, fails at the call numbered At: the error, its line, its stack trace and what the caller's handling makes of it.
    [TestMethod]
    [DataRow("", "a * 30000", 1, 0L, 0L, DisplayName = "an overflow in the callee, the first call")]
    [DataRow("", "a * 30000", 100, 98L, 1L, DisplayName = "an overflow in the callee, the hundredth")]
    [DataRow("", "Inner(a)", 1, 0L, 0L, DisplayName = "an overflow in the callee's callee, the first call")]
    [DataRow("", "Inner(a)", 100, 98L, 1L, DisplayName = "an overflow in the callee's callee, the hundredth")]
    [DataRow("", "1 \\ (a - 100000)", 7, 5L, 1L, DisplayName = "a division by zero")]
    [DataRow("On Error Resume Next", "a * 30000", 1, 99L, 0L, DisplayName = "an overflow, resumed after, the first call")]
    [DataRow("On Error Resume Next", "Inner(a)", 100, 98L, 1L, DisplayName = "an overflow in the callee's callee, resumed after, the hundredth")]
    [DataRow("On Error GoTo Failed", "Inner(a)", 50, 48L, 1L, DisplayName = "an overflow in the callee's callee, handled")]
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
            "    For i = 8 To -1 Step -1",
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
            "End Function"), bare: 8, givenUp: 1);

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
            "End Function"), bare: 4);

    // the variables of the caller given by reference are written by the callee, or by one it calls: once, whether the call is made with no activation or
    // gives up before it wrote anything. A callee that could give up after it wrote is not called this way: it would write twice.
    [TestMethod]
    [DataRow("p = p + a", "Bump n, m, i", 4, 0, DisplayName = "written last")]
    [DataRow("p = p + a|q = a", "Bump n, m, i", 4, 0, DisplayName = "written, then another written with what cannot fail")]
    [DataRow("p = p + a", "Bump n, n, i", 4, 0, DisplayName = "the same variable given twice")]
    [DataRow("Dim t As Long|t = p|q = a|p = t", "Bump n, n, i", 4, 0, DisplayName = "the same variable given twice, and both written")]
    [DataRow("p = p + a|q = a \\ (a - 3)", "Bump n, m, i", 0, 0, DisplayName = "written, then a division")]
    [DataRow("p = a|q = p", "Bump n, m, i", 0, 0, DisplayName = "written, then a parameter given by reference read")]
    [DataRow("p = p + a \\ (a - 3)", "Bump n, m, i", 3, 1, DisplayName = "a division, then written")]
    [DataRow("If a > 3 Then|p = p + 1|Else|q = q + a \\ (a - 3)|End If", "Bump n, m, i", 3, 1, DisplayName = "written in one branch, a division in the other")]
    [DataRow("If a > 3 Then p = p + 1|q = q + a", "Bump n, m, i", 0, 0, DisplayName = "written in a branch, then an addition")]
    [DataRow("If a > 3 Then p = p + 1: Exit Sub|q = q + a", "Bump n, m, i", 4, 0, DisplayName = "written in a branch that leaves")]
    [DataRow("Add1 p", "Bump n, m, i", 4, 0, DisplayName = "given on by reference, and written there")]
    [DataRow("Add1 p|q = a", "Bump n, m, i", 4, 0, DisplayName = "given on by reference and written there, then what cannot fail")]
    [DataRow("Add1 p|Add1 q", "Bump n, m, i", 0, 0, DisplayName = "given on by reference and written there, then another call")]
    [DataRow("p = Added1(p)", "Bump n, m, i", 4, 0, DisplayName = "written by a call, then given what it returned")]
    [DataRow("p = Twice(a)|q = a \\ (a - 3)", "Bump n, m, i", 0, 0, DisplayName = "given what a call returned, then a division")]
    [DataRow("q = Added1(p) \\ (a - 3)", "Bump n, m, i", 0, 0, DisplayName = "written by a call inside an expression")]
    [DataRow("p = p + a", "Bump 7, m, i", 4, 0, DisplayName = "a value given by reference")]
    [DataRow("p = p + a", "Bump (n), m, i", 4, 0, DisplayName = "a variable in parentheses given by reference")]
    [DataRow("p = p + a", "Bump x(i), m, i", 0, 0, DisplayName = "an element of an array given by reference")]
    [DataRow("p = p + a * 536870912", "Bump n, m, i", 1, 3, DisplayName = "an overflow before it is written")]
    public async Task AVariableGivenByReference_IsWrittenOnce(string body, string call, int bare, int givenUp)
    {
        var observed = await AssertAlikeAsync(Printing([
            "Private Function Go() As String",
            "    On Error Resume Next",
            "    Dim i As Long, n As Long, m As Long, x(1 To 5) As Long",
            "    For i = 1 To 5",
            $"        {call}",
            "        Go = Go & n & \",\" & m & \",\" & x(i) & \"e\" & Err.Number & \" \"",
            "        Err.Clear",
            "    Next",
            "End Function",
            "Private Sub Bump(ByRef p As Long, ByRef q As Long, ByVal a As Long)",
            .. body.Split('|').Select(line => "    " + line),
            "End Sub",
            "Private Sub Add1(ByRef r As Long)",
            "    r = r + 1",
            "End Sub",
            "Private Function Added1(ByRef r As Long) As Long",
            "    r = r + 1",
            "    Added1 = 10",
            "End Function",
            "Private Function Twice(ByVal b As Long) As Long",
            "    Twice = b * 2",
            "End Function"]), bare, givenUp);

        StringAssert.StartsWith(observed, "Completed");
    }

    // a function that writes the variable given to it by reference, in an expression that reads the variable before the call and after it.
    [TestMethod]
    public async Task AVariableWrittenByACallInAnExpression_IsReadBeforeAndAfterItAsTheInterpreterReadsIt()
        => await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            "    On Error Resume Next",
            "    Dim i As Long, n As Long, r As Long",
            "    For i = 1 To 5",
            "        r = n + Bumped(n) * 100 + n \\ (3 - i)",
            "        Go = Go & r & \",\" & n & \"e\" & Err.Number & \" \"",
            "        Err.Clear",
            "    Next",
            "End Function",
            "Private Function Bumped(ByRef p As Long) As Long",
            "    Dim t As Long",
            "    t = p + 1",
            "    p = t",
            "    Bumped = t",
            "End Function"), bare: 4);

    // each scalar type given by reference and written.
    [TestMethod]
    [DataRow("Byte")]
    [DataRow("Integer")]
    [DataRow("LongLong")]
    [DataRow("LongPtr")]
    [DataRow("Boolean")]
    [DataRow("Currency")]
    [DataRow("Single")]
    [DataRow("Double")]
    [DataRow("Date")]
    public async Task AVariableOfEachScalarType_GivenByReference_IsWritten(string type)
        => await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            $"    Dim i As Long, n As {type}, o As {type}",
            "    o = 1",
            "    For i = 1 To 3",
            "        Swap n, o",
            "        Go = Go & CStr(n) & \",\" & CStr(o) & \" \"",
            "    Next",
            "End Function",
            $"Private Sub Swap(ByRef p As {type}, ByRef q As {type})",
            $"    Dim t As {type}, u As {type}",
            "    t = p",
            "    u = q",
            "    p = u",
            "    q = t",
            "End Sub"), bare: 2);

    // what a call returns is what the procedure makes of its arguments, which nothing knows before the program runs: they are read from a text and drawn from
    // a generator, and every answer goes into what is printed.
    [TestMethod]
    public async Task TheAnswersOfArgumentsKnownOnlyAsTheProgramRuns_AreTheInterpreters()
        => await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            "    Dim i As Long, n As Long, last As Long, seed As Long, mixed As Long, given() As String",
            "    given = Split(\"11 3 14 0 7 12 1 9\")",
            "    For i = 0 To UBound(given)",
            "        n = CLng(given(i))",
            "        last = Fib(n)",
            "        Go = Go & last & \" \"",
            "    Next",
            "    seed = CLng(given(4))",
            "    For i = 1 To 100",
            "        seed = Drawn(seed)",
            "        last = Steps(seed, 0)",
            "        mixed = Mixed3(mixed, seed, last)",
            "        If i Mod 20 = 0 Then Go = Go & seed & \"/\" & last & \"/\" & mixed & \" \"",
            "    Next",
            "End Function",
            "Private Function Fib(ByVal n As Long) As Long",
            "    If n < 2 Then Fib = n Else Fib = Fib(n - 1) + Fib(n - 2)",
            "End Function",
            "Private Function Drawn(ByVal seed As Long) As Long",
            "    Drawn = (seed * 171 + 11213) Mod 53125",
            "End Function",
            "Private Function Steps(ByVal n As Long, ByVal taken As Long) As Long",
            "    If n < 2 Then",
            "        Steps = taken",
            "    ElseIf n Mod 2 = 0 Then",
            "        Steps = Steps(n \\ 2, taken + 1)",
            "    Else",
            "        Steps = Steps(3 * n + 1, taken + 1)",
            "    End If",
            "End Function",
            "Private Function Mixed3(ByVal so As Long, ByVal seed As Long, ByVal taken As Long) As Long",
            "    Mixed3 = (so * 31 + seed Xor taken) Mod 1000003",
            "End Function"), bare: 7 + (3 * 99));

    // each of the calls a recursion makes is one of the callee's: none has an activation, but the first the callee makes from each place in its body.
    [TestMethod]
    public async Task ARecursion_IsMadeWithNoActivation()
    {
        CompiledExecutionTests.RequirePayloads();
        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync([], Printing(
            "Private Function Go() As String",
            "    Dim i As Long, r As Long",
            "    For i = 1 To 2",
            "        r = Fib(20)",
            "    Next",
            "    Go = r",
            "End Function",
            "Private Function Fib(ByVal n As Long) As Long",
            "    If n < 2 Then Fib = n Else Fib = Fib(n - 1) + Fib(n - 2)",
            "End Function"), (provider, run, _) =>
        {
            StringAssert.Contains(Observed(run), "| 6765 |");
            if (!CompiledExecution.HandsOverAtRandom)
            {
                Assert.AreEqual(1L, BodyOf(provider, "Go").BareCalls);
                Assert.IsLessThanOrEqualTo(3L, BodyOf(provider, "Fib").ActivationsMade, "the first call, and the first from each of the two places");
            }

            return Task.CompletedTask;
        }, engine: VBExecutionEngine.Compiled);
    }

    // a recursion that ends just before the call stack is full, and one that finds no room: error 28 at the same depth, begun at the bottom of the stack and
    // near its top, reached by calls that have activations.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(0, 4995, DisplayName = "begun at the bottom of the call stack")]
    [DataRow(4980, 15, DisplayName = "begun near its top")]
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
            $"    For n = {first} To {first + 2}",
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

    // a recursion that never ends, of a small procedure, of one as large as is called with no activation, and of two that call each other: error 28, which the
    // program handles, and goes on to call the procedure again; or nothing handles, and it ends the program with the stack trace the interpreter gives.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("On Error Resume Next", "Endless = Endless(n + 1) + 1", DisplayName = "a small procedure, handled")]
    [DataRow("On Error Resume Next", "Endless = Endless(((n * 3 + 7) Mod 1013 + (n * 5 + 1) Mod 977) \\ 2 + ((n * 11 + 3) Mod 499) + ((n * 13 + 5) Mod 251)) + (n Mod 7)",
        DisplayName = "a large one, handled")]
    [DataRow("On Error Resume Next", "Endless = Other(n) + 1", DisplayName = "two that call each other, handled")]
    [DataRow("", "Endless = Endless(n + 1) + 1", DisplayName = "a small procedure, not handled")]
    public async Task ARecursionThatNeverEnds_RaisesError28(string handling, string statement)
    {
        var observed = await AssertAlikeAsync(Printing(
            "Private Function Go() As String",
            $"    {handling}",
            "    Dim i As Long, r As Long, n As Long",
            "    For i = 0 To 2",
            "        n = -5",
            "        If i = 1 Then n = 1",
            "        r = -1",
            "        r = Endless(n)",
            "        Go = Go & r & \" \" & Err.Number & \" \" & Err.Description & \" @\" & Erl & \"; \"",
            "        Err.Clear",
            "    Next",
            "End Function",
            "Private Function Endless(ByVal n As Long) As Long",
            "    If n > -5 Then",
            $"        {statement}",
            "    End If",
            "End Function",
            "Private Function Other(ByVal n As Long) As Long",
            "    Other = Endless(n + 1) + 1",
            "End Function"), bare: null);

        StringAssert.Contains(observed, handling.Length == 0 ? "28" : "-1 28 ");
    }

    // under a debugger, which may look at the stack while the program waits in any call, every call has its activation: none is made without.
    [TestMethod]
    public async Task UnderADebugger_NoCallIsMadeWithNoActivation()
    {
        CompiledExecutionTests.RequirePayloads();
        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync([], Printing(
            "Private Function Go() As String",
            "    Dim i As Long, r As Long",
            "    For i = 1 To 3",
            "        r = Add(r, i)",
            "    Next",
            "    Go = r",
            "End Function",
            "Private Function Add(ByVal a As Long, ByVal b As Long) As Long",
            "    Add = a + b",
            "End Function"), (provider, run, _) =>
        {
            StringAssert.Contains(Observed(run), "| 6 |");
            if (!CompiledExecution.HandsOverAtRandom)
            {
                var body = BodyOf(provider, "Go");
                Assert.AreEqual((3L, 0L), (body.DirectCalls, body.BareCalls), "called by compiled code, each call with an activation");
            }

            return Task.CompletedTask;
        }, debug: true, engine: VBExecutionEngine.Compiled);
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
            Assert.IsGreaterThan(0L, BodyOf(provider, "Ways").BareCallsGivenUp);
            return Task.CompletedTask;
        }, cancelWhen: provider => Task.Run(() =>
        {
            SpinWait.SpinUntil(() => provider.Image.Compiler.Results.Any(result => result.Procedure.Name == "Ways" && result.Result.Body is { BareCalls: > 0 }));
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
                    Assert.AreEqual(2L, BodyOf(provider, "Outer").BareCalls, "the first run's calls only");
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
