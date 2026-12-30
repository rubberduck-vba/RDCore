using Microsoft.Extensions.Logging.Abstractions;
using RDCore.Runtime.Support.Host;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Compiled;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Tests.Platform;
using RDCore.SDK.Platform.Components;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call compiled code makes of a procedure that is compiled too goes through the callee's typed entry, with the arguments as compiled code holds them:
/// what the program does, and what each thing that reads its activations sees of it - a debugger's stack and variables, an edit applied
/// while it waits, the stack trace of an error - is what it is when the interpreter makes the call.
/// </summary>
[TestClass]
public sealed class CompiledDirectCallTests
{
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    internal static string Program(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    private static Task<ExecuteResult> Resume(EnvironmentSessionProvider provider)
        => new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
            .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(Patience);

    private static Task<DebugAck> Terminate(EnvironmentSessionProvider provider)
        => new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams(), CancellationToken.None).WaitAsync(Patience);

    // what a run is to the person who runs it: what it printed, the error it raised, where, and the stack trace of it.
    internal static string Observed(ExecuteResult result)
        => $"{result.Outcome} | {string.Join(" ; ", result.Output.Select(line => line.Trim()))} | {result.ErrorNumber} {result.ErrorCode} {result.ErrorMessage} "
            + $"@{result.ErrorLine}:{result.ErrorCharacter} | {string.Join(" < ", result.StackTrace.Select(frame => $"{frame.Procedure}@{frame.Line}:{frame.Character}"))}";

    internal static CompiledBody BodyOf(EnvironmentSessionProvider provider, string procedure)
        => provider.Image.Compiler.Results.Single(result => result.Procedure.Name == procedure).Result.Body
            ?? throw new AssertFailedException($"{procedure} is not compiled");

    // the program run to its end with engine, and the calls the bodies named made, each directly and through the invoker.
    private static async Task<(string Observed, long Direct, long Indirect)> RunAsync(string program, VBExecutionEngine engine, params string[] callers)
    {
        var observed = string.Empty;
        long direct = 0, indirect = 0;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([], program, (provider, run, _) =>
        {
            observed = Observed(run);
            if (engine is VBExecutionEngine.Compiled)
            {
                foreach (var caller in callers)
                {
                    var body = BodyOf(provider, caller);
                    (direct, indirect) = (direct + body.DirectCalls, indirect + body.IndirectCalls);
                }
            }

            return Task.CompletedTask;
        }, engine: engine);
        return (observed, direct, indirect);
    }

    // how many calls a caller made directly, and through the invoker, out of all it makes: each of them while it ran compiled. Under the random walk-back its
    // activation is handed to the interpreter at a safepoint of its own, which makes the calls after it, and neither count says how many. Of all, indirect
    // are made through the invoker: of a callee whose frame holds what compiled code does not (a String function of a standard module).
    internal static void AssertCalls(long all, (long Direct, long Indirect) made, long indirect = 0)
    {
        if (CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsLessThanOrEqualTo(all, made.Direct + made.Indirect);
            return;
        }

        Assert.AreEqual((all - indirect, indirect), made);
    }

    // the program run both ways: the compiled run is the interpreted one, and what the callers named called directly, and through the invoker.
    private static async Task<(string Observed, long Direct, long Indirect)> AssertAlikeAsync(string program, params string[] callers)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, callers);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        return compiled;
    }

    [TestMethod]
    public async Task ACompiledCallee_IsCalledThroughItsTypedEntry()
    {
        var (observed, direct, indirect) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Sum(100)",
            "End Sub",
            "Private Function Sum(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long, u As Long",
            "    For i = 1 To n",
            "        u = Twice(i, 0.5)",
            "        t = t + u",
            "    Next",
            "    Sum = t",
            "End Function",
            "Private Function Twice(ByVal x As Long, ByVal f As Double) As Long",
            "    Twice = x * 2 + f",
            "End Function"), "Sum");

        // x * 2 + 0.5 is let-coerced to a Long, rounded to even: x * 2.
        StringAssert.Contains(observed, "| 10100 |");
        AssertCalls(100, (direct, indirect));
    }

    // a Sub, a Function and a Sub whose Optional parameter is left out, each called by its bare name as a statement (MS-VBAL §5.4.2.1).
    [TestMethod]
    public async Task AProcedureCalledByItsNameAsAStatement_IsCalledThroughItsTypedEntry()
    {
        var (observed, direct, indirect) = await AssertAlikeAsync(Program(
            "Private Count As Long",
            "Public Sub Main()",
            "    Debug.Print Sum(100)",
            "End Sub",
            "Private Function Sum(ByVal n As Long) As Long",
            "    Dim i As Long",
            "    For i = 1 To n",
            "        Bump",
            "        Tick",
            "        Note",
            "    Next",
            "    Sum = Count",
            "End Function",
            "Private Sub Bump()",
            "    Count = Count + 1",
            "End Sub",
            "Private Function Tick() As Long",
            "    Count = Count + 10",
            "    Tick = Count",
            "End Function",
            "Private Sub Note(Optional ByVal amount As Long = 100)",
            "    Count = Count + amount",
            "End Sub"), "Sum");

        StringAssert.Contains(observed, "| 11100 |");
        AssertCalls(300, (direct, indirect));
    }

    // a loop of calls is made in one activation, begun again for each: what the first call left in it is not the next's. Each row's function leaves something
    // when n is 1, and says what it finds (MS-VBAL §5.3.1: each activation has its own locals, result and error handling).
    [TestMethod]
    [DataRow("Dim v As Long: If n = 1 Then Bump v\r\nKept = v", "5  0  0", DisplayName = "a variable passed by reference")]
    [DataRow("Dim t As String: If n = 1 Then t = \"abc\"\r\nKept = Len(t)", "3  0  0", DisplayName = "a String")]
    [DataRow("If n = 1 Then On Error Resume Next\r\nKept = 1 \\ (n - n)\r\nKept = n: Err.Clear", "1  e11  e11", DisplayName = "On Error Resume Next")]
    public async Task ACallMadeInTheLastCallsActivation_FindsNothingItLeft(string body, string expected)
    {
        var (observed, direct, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim i As Long, r As Long, s As String",
            "    On Error Resume Next",
            "    For i = 1 To 3",
            "        r = Kept(i)",
            "        If Err.Number <> 0 Then s = s & \"e\" & Err.Number & \"  \" Else s = s & r & \"  \"",
            "        Err.Clear",
            "    Next",
            "    Go = s",
            "End Function",
            "Private Sub Bump(ByRef x As Long)",
            "    x = x + 5",
            "End Sub",
            "Private Function Kept(ByVal n As Long) As Long",
            body,
            "End Function"), "Go");

        StringAssert.Contains(observed, $"| {expected} |");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(3L, direct, "Go calls Kept through its typed entry, which begins an activation again");
        }
    }

    // the same of the variables given for a record and an array parameter, which the parameters are second names for (MS-VBAL §5.3.1.11): the second call, in
    // the activation of the first, reads and writes its own.
    [TestMethod]
    public async Task ACallMadeInTheLastCallsActivation_ReadsAndWritesTheRecordAndTheArrayItIsGiven()
    {
        var (observed, direct, _) = await AssertAlikeAsync(Program(
            "Private Type Pair",
            "    A As Long",
            "End Type",
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim p As Pair, q As Pair, x() As Long, y() As Long, r As Long, s As Long",
            "    ReDim x(1 To 1)",
            "    ReDim y(1 To 1)",
            "    p.A = 1",
            "    q.A = 2",
            "    x(1) = 10",
            "    y(1) = 20",
            "    r = Mix(p, x)",
            "    s = Mix(q, y)",
            "    Go = r & \" \" & s & \" \" & p.A & \" \" & q.A & \" \" & x(1) & \" \" & y(1)",
            "End Function",
            "Private Function Mix(ByRef t As Pair, ByRef z() As Long) As Long",
            "    Mix = t.A + z(1)",
            "    t.A = t.A + 100",
            "    z(1) = z(1) + 1000",
            "End Function"), "Go");

        StringAssert.Contains(observed, "| 11 22 101 102 1010 1020 |");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(2L, direct, "Go calls Mix through its typed entry, which begins an activation again");
        }
    }

    // a scalar a function returns, assigned whole by the statement that calls it, is let-coerced to what it is assigned to (MS-VBAL §5.4.3.8): a Variant and a
    // String of the procedure, which compiled code writes, and a field of a record, which the interpreter's assignment does.
    [TestMethod]
    [DataRow("v = Half(5): Go = TypeName(v) & v", "Double2.5", DisplayName = "a Variant assigned what a call returns")]
    [DataRow("s = Half(5): Go = TypeName(s) & s", "String2.5", DisplayName = "a String assigned what a call returns")]
    [DataRow("Dim p As Pair: p.A = Half(5): Go = \"A\" & p.A", "A2.5", DisplayName = "a field of a record assigned what a call returns")]
    public async Task AScalarACallReturns_IsWhatItsStatementAssigns(string statement, string expected)
    {
        var (observed, direct, _) = await AssertAlikeAsync(Program(
            "Private Type Pair",
            "    A As Double",
            "End Type",
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim v As Variant, s As String",
            statement,
            "End Function",
            "Private Function Half(ByVal n As Long) As Double",
            "    Half = n / 2",
            "End Function"), "Go");

        StringAssert.Contains(observed, $"| {expected} |");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(1L, direct, "Go calls Half through its typed entry");
        }
    }

    // the variable a small procedure of scalars holds when its calls are to have an activation: one with nothing but scalars is called with none
    // (CompiledBareCallTests).
    internal const string Held = "    Dim held As String: held = \"x\"";

    // a procedure that calls itself calls its own typed entry.
    [TestMethod]
    public async Task AProcedureThatCallsItself_CallsItsOwnTypedEntry()
    {
        var (observed, direct, indirect) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Down(10)",
            "End Sub",
            "Private Function Down(ByVal n As Long) As Long",
            Held,
            "    Dim r As Long",
            "    If n = 0 Then",
            "        Down = 0",
            "    Else",
            "        r = Down(n - 1)",
            "        Down = r + n",
            "    End If",
            "End Function"), "Down");

        StringAssert.Contains(observed, "| 55 |");
        AssertCalls(10, (direct, indirect));
    }

    // two procedures that call each other: the one compiled first calls the other through its typed entry, and the other - compiled for it, while the first
    // was being compiled - calls back through the invoker.
    [TestMethod]
    public async Task ProceduresThatCallEachOther_OneCallsTheOtherDirectly_TheOtherThroughTheInvoker()
    {
        var (observed, direct, indirect) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print IsEven(9); IsEven(10)",
            "End Sub",
            "Private Function IsEven(ByVal n As Long) As Long",
            "    If n = 0 Then",
            "        IsEven = 1",
            "    Else",
            "        IsEven = IsOdd(n - 1)",
            "    End If",
            "End Function",
            "Private Function IsOdd(ByVal n As Long) As Long",
            "    If n = 0 Then",
            "        IsOdd = 0",
            "    Else",
            "        IsOdd = IsEven(n - 1)",
            "    End If",
            "End Function"), "IsEven", "IsOdd");

        StringAssert.Contains(observed, "| 0  1 |");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsGreaterThan(0L, direct, "IsEven calls IsOdd through its typed entry");
            Assert.IsGreaterThan(0L, indirect, "IsOdd calls IsEven through the invoker");
        }
    }

    // an error raised in a callee called directly is the callee's, in the stack trace and where it was raised, and a handler of a caller up the stack
    // handles it.
    [TestMethod]
    [DataRow(false, DisplayName = "not handled")]
    [DataRow(true, DisplayName = "handled by a caller up the stack")]
    public async Task AnErrorInACalleeCalledDirectly_IsTracedAsWhenTheInterpreterCallsIt(bool handled)
    {
        var (_, direct, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            handled ? "    On Error GoTo Failed" : "    Dim unused As Long",
            "    Debug.Print Outer(3)",
            "    Exit Sub",
            "Failed:",
            "    Debug.Print \"failed \"; Err.Number",
            "End Sub",
            "Private Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long, u As Long",
            "    For i = 1 To n",
            "        u = Divide(i)",
            "        t = t + u",
            "    Next",
            "    Outer = t",
            "End Function",
            "Private Function Divide(ByVal x As Long) As Long",
            "    Dim z As Long",
            "    z = x - 2",
            "    Divide = 10 \\ z",
            "End Function"), "Outer");

        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsGreaterThan(0L, direct, "Outer calls Divide through its typed entry");
        }
    }

    // Outer calls Middle, compiled, through its typed entry; Middle calls Inner, which waits at its Stop, through the invoker - Inner, with a Stop, is not
    // compiled. Main waits at its own Stop first, so that the program runs under a debugger.
    private static readonly string Waiting = Program(
        "Public Sub Main()",
        "    Stop",
        "    Debug.Print Outer(3)",
        "End Sub",
        "Private Function Outer(ByVal n As Long) As Long",
        "    Dim i As Long, t As Long, u As Long",
        "    For i = 1 To n",
        "        u = Middle(i)",
        "        t = t + u",
        "    Next",
        "    Outer = t",
        "End Function",
        "Private Function Middle(ByVal x As Long) As Long",
        "    Dim w As Long",
        "    w = x * 10",
        "    w = Inner(w)",
        "    Middle = w + 1",
        "End Function",
        "Private Function Inner(ByVal y As Long) As Long",
        "    If y = 10 Then Stop",
        "    Inner = y",
        "End Function");

    // the program waits in Inner: the stack and Middle's variables as a debugger sees them, then, once an edit is applied (when there is one), what the
    // program does to its end.
    private static async Task<string> WaitedInInnerAsync(string? edited, VBExecutionEngine engine)
    {
        var observed = string.Empty;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([], Waiting, async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, first.Outcome, first.ErrorMessage);
            try
            {
                var stopped = await Resume(provider);
                Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
                var stack = provider.Execution.Stack().Frames;
                var middle = stack.Single(frame => frame.Procedure == "Middle");
                var variables = provider.Execution.Variables(middle.Id, DebugVariableScope.Locals, 0).Variables;
                observed = $"{string.Join(" < ", stack.Select(frame => $"{frame.Procedure}@{frame.Line}"))} | "
                    + $"{string.Join(", ", variables.Select(variable => $"{variable.Name}={variable.Value}"))}";
                if (engine is VBExecutionEngine.Compiled && !CompiledExecution.HandsOverAtRandom)
                {
                    Assert.AreEqual(1L, BodyOf(provider, "Outer").DirectCalls, "Outer calls Middle through its typed entry");
                }

                if (edited is not null)
                {
                    Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited)));
                }

                observed += " | " + Observed(await Resume(provider));
            }
            finally
            {
                if (provider.Execution.State is not ProgramState.Idle)
                {
                    _ = await Terminate(provider);
                }
            }
        }, debug: true, engine: engine);
        return observed;
    }

    // the debugger sees an activation of a callee called directly as an interpreted call makes it: on the stack, at its call, with its variables.
    [TestMethod]
    public async Task ACalleeCalledDirectly_IsOnTheStack_WithItsVariables_AsTheInterpreterHasIt()
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await WaitedInInnerAsync(null, VBExecutionEngine.Interpreter);
        var compiled = await WaitedInInnerAsync(null, VBExecutionEngine.Compiled);

        Assert.AreEqual(interpreted, compiled);
        StringAssert.Contains(compiled, "x=1, w=10");
        StringAssert.Contains(compiled, "| 63 |");
    }

    // an edit of a callee called directly, made while the program waits in what it calls, applies to it as to an interpreted activation of it: below its
    // call, when that call returns.
    [TestMethod]
    public async Task ACalleeCalledDirectly_EditedWhileItWaits_GoesOnInItsEditedBody()
    {
        CompiledExecutionTests.RequirePayloads();
        var edited = Waiting.Replace("    Middle = w + 1", "    Middle = w + 2", StringComparison.Ordinal);
        var interpreted = await WaitedInInnerAsync(edited, VBExecutionEngine.Interpreter);
        var compiled = await WaitedInInnerAsync(edited, VBExecutionEngine.Compiled);

        Assert.AreEqual(interpreted, compiled);
        StringAssert.Contains(compiled, "| 66 |");
    }

    // a callee called directly whose operation compiled code declines - a Double let-coerced to a Long, which rounds - is handed to the interpreter, which
    // assigns its result, and the call returns it.
    [TestMethod]
    public async Task ACalleeCalledDirectly_HandedToTheInterpreter_ReturnsWhatItAssigned()
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Program(
            "Public Sub Main()",
            "    Debug.Print Sum(4)",
            "End Sub",
            "Private Function Sum(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long, u As Long",
            "    For i = 1 To n",
            "        u = Half(i)",
            "        t = t + u",
            "    Next",
            "    Sum = t",
            "End Function",
            "Private Function Half(ByVal x As Long) As Long",
            "    Dim d As Double",
            "    d = x / 2",
            "    Half = d",
            "End Function");
        var (observed, direct, indirect) = await AssertAlikeAsync(program, "Sum");

        // 0.5, 1, 1.5, 2 rounded to even: 0 + 1 + 2 + 2.
        StringAssert.Contains(observed, "| 5 |");
        AssertCalls(4, (direct, indirect));
    }

    // an End in an interpreted callee of a callee called directly ends the program there, as it does when the interpreter makes every call.
    [TestMethod]
    public async Task AnEnd_InACalleeOfACalleeCalledDirectly_EndsTheProgram()
    {
        var (observed, _, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Outer(3)",
            "    Debug.Print \"not here\"",
            "End Sub",
            "Private Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long, u As Long",
            "    For i = 1 To n",
            "        u = Middle(i)",
            "        t = t + u",
            "    Next",
            "    Outer = t",
            "End Function",
            "Private Function Middle(ByVal x As Long) As Long",
            "    Dim w As Long",
            "    w = Ender(x)",
            "    Middle = w",
            "End Function",
            "Private Function Ender(ByVal y As Long) As Long",
            "    Debug.Print \"ender \"; y",
            "    If y = 2 Then End",
            "    Ender = y",
            "End Function"), "Outer");

        StringAssert.Contains(observed, "ender  1 ; ender  2");
        Assert.IsFalse(observed.Contains("not here", StringComparison.Ordinal), observed);
    }

    // an argument that overflows its parameter's type at a call made directly is the call's error 6, raised before anything is called.
    [TestMethod]
    public async Task AnArgumentThatOverflows_AtACallMadeDirectly_IsAnOverflowOfTheCall()
    {
        var (observed, _, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Outer(3)",
            "End Sub",
            "Private Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long, u As Long",
            "    For i = 1 To n",
            "        u = Small(i * 20000)",
            "        t = t + u",
            "    Next",
            "    Outer = t",
            "End Function",
            "Private Function Small(ByVal x As Integer) As Long",
            "    Small = x",
            "End Function"), "Outer");

        StringAssert.Contains(observed, "| 6 VBR00006");
    }

    // a Function called as a statement, through its typed entry: what it returns is not read.
    [TestMethod]
    public async Task AFunctionCalledAsAStatement_IsCalledThroughItsTypedEntry()
    {
        var (observed, direct, indirect) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Outer 3",
            "End Sub",
            "Private Sub Outer(ByVal n As Long)",
            "    Dim i As Long",
            "    For i = 1 To n",
            "        Twice i",
            "    Next",
            "End Sub",
            "Private Function Twice(ByVal x As Long) As Long",
            "    Twice = x * 2",
            "End Function"), "Outer");

        StringAssert.StartsWith(observed, "Completed");
        AssertCalls(3, (direct, indirect));
    }

    // the callee's body loaded again - an edit of its body alone, which defines no symbol again, run with its module as edited - is what the next call runs,
    // and not the IL compiled from the body it had: the caller is of another module, which is not loaded again, and keeps its compiled body.
    [TestMethod]
    public async Task ACalleeWhoseBodyAloneIsLoadedAgain_IsCalledAsItNowIs()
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
            "    Dim i As Long, t As Long, u As Long",
            "    For i = 1 To n",
            "        u = Twice(i)",
            "        t = t + u",
            "    Next",
            "    Outer = t",
            "End Function");

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var running = CompiledExecution.Running(engine);
            await ModuleWorkspace.InspectWithModulesAsync([("Callers", outer)], Calling("x * 2"), async (provider, first, runAgain) =>
            {
                StringAssert.Contains(Observed(first), "| 12 |");
                var again = await RunWithAsync(provider, Calling("x * 3"));
                StringAssert.Contains(Observed(again), "| 18 |", engine.ToString());
                if (engine is VBExecutionEngine.Compiled && !CompiledExecution.HandsOverAtRandom)
                {
                    Assert.AreEqual(3L, BodyOf(provider, "Outer").DirectCalls, "the first run's calls only");
                }
            });
        }
    }

    internal static Task<ExecuteResult> RunWithAsync(EnvironmentSessionProvider provider, string source)
    {
        var uri = new UriBuilder(Wire.FileUri(ModuleWorkspace.Root)) { Fragment = "Program" }.Uri;
        var parse = new RDCore.Parsing.ModuleParser().Parse(Wire.FileUri(Path.Combine(ModuleWorkspace.Root, "Program.bas")), source);
        return new HostExecuteHandler(provider, NSubstitute.Substitute.For<RDCore.Runtime.Semantics.IErrorDetailsRecorder>(),
                NullLogger<HostExecuteHandler>.Instance)
            .Handle(new HostExecuteParams
            {
                Json = PlatformJson.Serialize(new HostExecutePayload(uri, parse)),
                ModuleName = "Program",
                EntryPoint = "Main",
            }, CancellationToken.None).WaitAsync(Patience);
    }

    // the symbols defined again while the program waits: the caller compiled against them as they were makes no call through a typed entry after it.
    [TestMethod]
    public async Task AfterTheSymbolsAreDefinedAgain_NoCallIsMadeThroughATypedEntry()
    {
        CompiledExecutionTests.RequirePayloads();
        if (CompiledExecution.HandsOverAtRandom)
        {
            Assert.Inconclusive("under the random walk-back, the caller may be handed to the interpreter before it calls");
        }

        var edited = Waiting.Replace("    Inner = y", "    Inner = y + 0", StringComparison.Ordinal);
        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync([], Waiting, async (provider, first, runAgain) =>
        {
            try
            {
                _ = await Resume(provider);
                Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited)));
                var done = await Resume(provider);
                StringAssert.Contains(Observed(done), "| 63 |");
                var outer = provider.Image.Compiler.Results.Where(result => result.Procedure.Name == "Outer").Select(result => result.Result.Body).OfType<CompiledBody>();
                Assert.AreEqual(1L, outer.Sum(body => body.DirectCalls), "only the call made before the symbols were defined again");
            }
            finally
            {
                if (provider.Execution.State is not ProgramState.Idle)
                {
                    _ = await Terminate(provider);
                }
            }
        }, debug: true, engine: VBExecutionEngine.Compiled);
    }

    // the session told to run no compiled code while a compiled caller waits on its callee: its calls after are made through the invoker, which interprets
    // them, as Run would.
    [TestMethod]
    [DoNotParallelize]
    public async Task TheEngineChangedWhileACompiledCallerWaits_ItsCallsAfterAreInterpreted()
    {
        CompiledExecutionTests.RequirePayloads();
        if (CompiledExecution.HandsOverAtRandom)
        {
            Assert.Inconclusive("under the random walk-back, the caller may be handed to the interpreter before it calls");
        }

        var engine = CompiledExecution.Engine;
        try
        {
            CompiledExecution.Engine = VBExecutionEngine.Compiled;
            // the engine is the one every session is told, which the test changes, and the run is given none of its own: an engine of its own would outlast the
            // change.
            await ModuleWorkspace.InspectAsync([], Waiting, async (provider, first, runAgain) =>
            {
                try
                {
                    _ = await Resume(provider);
                    CompiledExecution.Engine = VBExecutionEngine.Interpreter;
                    StringAssert.Contains(Observed(await Resume(provider)), "| 63 |");
                    var outer = BodyOf(provider, "Outer");
                    Assert.AreEqual((1L, 2L), (outer.DirectCalls, outer.IndirectCalls));
                }
                finally
                {
                    if (provider.Execution.State is not ProgramState.Idle)
                    {
                        _ = await Terminate(provider);
                    }
                }
            }, debug: true);
        }
        finally
        {
            CompiledExecution.Engine = engine;
        }
    }

    // a call stack as deep as it goes is error 28 (Out of stack space), with the call made directly and the interpreter making it: never the host's own stack
    // overflowing first, which a thread's default stack did at about 80 interpreted activations, crashing the host.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ARecursionThatNeverEnds_IsOutOfStackSpace()
    {
        var (observed, _, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    On Error GoTo Failed",
            "    Debug.Print Deep(1)",
            "    Exit Sub",
            "Failed:",
            "    Debug.Print \"error \"; Err.Number",
            "End Sub",
            "Private Function Deep(ByVal n As Long) As Long",
            "    Dim r As Long",
            "    r = Deep(n + 1)",
            "    Deep = r",
            "End Function"), "Deep");

        StringAssert.Contains(observed, "error  28");
    }

    // error 28 is raised as deep in a recursion compiled code makes directly as in one the interpreter makes: the activations without a frame are counted as the
    // frames are. Not handled, the error's stack trace has every one of them.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ARecursionThatNeverEnds_IsOutOfStackSpace_AsDeepAsWhenTheInterpreterMakesIt()
    {
        var (observed, direct, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Deep(1)",
            "End Sub",
            "Private Function Deep(ByVal n As Long) As Long",
            "    Dim r As Long",
            "    r = Deep(n + 1)",
            "    Deep = r",
            "End Function"), "Deep");

        StringAssert.Contains(observed, "| 28 ");
        var depth = observed.Split(" < ").Length;
        Assert.IsGreaterThan(1000, depth, "the trace has every activation");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsGreaterThan(1000L, direct, "Deep calls itself through its typed entry");
        }
    }

    // the stack trace of an error is the one captured where it was raised: every activation it unwinds - not what is left of the stack where a handler
    // catches it.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task TheStackTraceOfAnError_IsTheOneWhereItWasRaised()
    {
        CompiledExecutionTests.RequirePayloads();
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            using var running = CompiledExecution.Running(engine);
            await ModuleWorkspace.InspectAsync([], Program(
                "Public Sub Main()",
                "    Debug.Print Outer(3)",
                "End Sub",
                "Private Function Outer(ByVal n As Long) As Long",
                "    Dim u As Long",
                "    u = Divide(n)",
                "    Outer = u",
                "End Function",
                "Private Function Divide(ByVal x As Long) As Long",
                "    Divide = 10 \\ (x - 3)",
                "End Function"), (_, result, _) =>
                {
                    Assert.AreEqual(ExecutionOutcome.RuntimeError, result.Outcome, engine.ToString());
                    CollectionAssert.AreEqual(new[] { "Divide", "Outer", "Main" }, result.StackTrace.Select(frame => frame.Procedure).ToArray(), engine.ToString());
                    return Task.CompletedTask;
                }, engine: engine);
        }
    }

    // how many activations of the procedures named, called directly, were given a frame after the call, and how many were made: the
    // program run compiled.
    private static async Task<(long Frames, long Activations)> MadeAsync(string program, params string[] callees)
    {
        (long Frames, long Activations) made = default;
        using var running = CompiledExecution.Running(VBExecutionEngine.Compiled);
        await ModuleWorkspace.InspectAsync([], program, (provider, _, _) =>
        {
            made = (callees.Sum(callee => BodyOf(provider, callee).FramesMade), callees.Sum(callee => BodyOf(provider, callee).ActivationsMade));
            return Task.CompletedTask;
        }, engine: VBExecutionEngine.Compiled);
        return made;
    }

    private static async Task<long> FramesMadeAsync(string program, params string[] callees) => (await MadeAsync(program, callees)).Frames;

    // an activation of a call made directly is on the stack without a frame while nothing looks at the stack: Twice is called a hundred
    // times, and given no frame, each call in the activation the call before was in.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task ACalleeCalledDirectly_IsGivenNoFrame_WhileNothingLooksAtTheStack()
    {
        var program = Program(
            "Public Sub Main()",
            "    Debug.Print Sum(100)",
            "End Sub",
            "Private Function Sum(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long, u As Long",
            "    For i = 1 To n",
            "        u = Twice(i)",
            "        t = t + u",
            "    Next",
            "    Sum = t",
            "End Function",
            "Private Function Twice(ByVal x As Long) As Long",
            Held,
            "    Twice = x * 2",
            "End Function");
        var (observed, direct, indirect) = await AssertAlikeAsync(program, "Sum");

        StringAssert.Contains(observed, "| 10100 |");
        AssertCalls(100, (direct, indirect));

        // under the random walk-back, an activation handed to the interpreter is given its frame to be run in.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual((0L, 1L), await MadeAsync(program, "Twice"), "no frame; one activation, each call made in it again");
        }
    }

    // two procedures called in turn at one place of the stack: each call is made in the activation the last call of its own procedure was in.
    [TestMethod]
    public async Task TwoProceduresCalledInTurn_AreEachCalledInTheActivationTheirLastCallWasIn()
    {
        var program = Program(
            "Public Sub Main()",
            "    Debug.Print Sum(100)",
            "End Sub",
            "Private Function Sum(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long, u As Long",
            "    For i = 1 To n",
            "        u = Twice(i)",
            "        t = t + u",
            "        u = Thrice(i)",
            "        t = t + u",
            "    Next",
            "    Sum = t",
            "End Function",
            "Private Function Twice(ByVal x As Long) As Long",
            Held,
            "    Twice = x * 2",
            "End Function",
            "Private Function Thrice(ByVal x As Long) As Long",
            Held,
            "    Thrice = x * 3",
            "End Function");
        var (observed, direct, indirect) = await AssertAlikeAsync(program, "Sum");

        StringAssert.Contains(observed, "| 25250 |");
        AssertCalls(200, (direct, indirect));
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual((0L, 2L), await MadeAsync(program, "Twice", "Thrice"), "no frame; one activation each, each call made in its own again");
        }
    }

    // a procedure that calls itself from two places in its body: every call is the one it is, and the calls are made in as many activations as the recursion
    // goes deep - each place of the stack's, made again - not in one for each call.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AProcedureThatCallsItselfTwice_ReturnsWhatEachCallReturns_InAsManyActivationsAsItGoesDeep()
    {
        var program = Program(
            "Public Sub Main()",
            "    Debug.Print Fib(15)",
            "End Sub",
            "Private Function Fib(ByVal n As Long) As Long",
            Held,
            "    Dim a As Long, b As Long",
            "    If n < 2 Then",
            "        Fib = n",
            "    Else",
            "        a = Fib(n - 1)",
            "        b = Fib(n - 2)",
            "        Fib = a + b",
            "    End If",
            "End Function");
        var (observed, direct, indirect) = await AssertAlikeAsync(program, "Fib");

        // Fib(15) makes 1,972 calls of Fib besides the first, at most 14 deep below it.
        StringAssert.Contains(observed, "| 610 |");
        AssertCalls(1972, (direct, indirect));
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var (frames, activations) = await MadeAsync(program, "Fib");
            Assert.AreEqual(0L, frames);
            Assert.IsLessThanOrEqualTo(15L, activations, "one for each place of the stack, at most");
        }
    }

    // an error raised in a procedure the interpreter runs, called by the innermost of three activations compiled code made directly: each of the three is
    // given its frame when the procedure's is pushed above it, and the stack trace of the error has every activation, in order, as the interpreter has it: the
    // innermost located where the error was raised, and each caller at the call it is suspended at, which the frame it was given says.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AnErrorBelowThreeCallsMadeDirectly_IsTracedWithEveryActivationInOrder()
    {
        var program = Program(
            "Public Sub Main()",
            "    Debug.Print First(4)",
            "End Sub",
            "Private Function First(ByVal n As Long) As Long",
            "    Dim r As Long",
            "    r = Second(n + 1)",
            "    First = r",
            "End Function",
            "Private Function Second(ByVal n As Long) As Long",
            "    Dim r As Long",
            "    r = Third(n + 1)",
            "    Second = r",
            "End Function",
            "Private Function Third(ByVal n As Long) As Long",
            "    Dim r As Long",
            "    r = Interpreted(n + 1)",
            "    Third = r",
            "End Function",
            "Private Function Interpreted(ByVal n As Long) As Long",
            "    Dim s As String",
            "    s = \"x\"",
            "    Interpreted = n \\ 0",
            "End Function");
        var (observed, direct, _) = await AssertAlikeAsync(program, "First", "Second");

        StringAssert.Matches(observed, new System.Text.RegularExpressions.Regex(@"\| Interpreted@21:\d+ < Third@15:8 < Second@10:8 < First@5:8 < Main@1:16$"));
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(2L, direct, "First calls Second, and Second calls Third, through their typed entries");
            Assert.AreEqual(2L, await FramesMadeAsync(program, "Second", "Third"), "Second and Third, given their frames when Interpreted's is pushed");
        }
    }
}
