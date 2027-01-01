using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.Runtime.Support.Host;
using RDCore.CLI.Host.Handlers;
using RDCore.Parsing;
using RDCore.Runtime.Compiled;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Platform.Components;
using RDCore.Runtime.Semantics;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call inside an expression (an operand, a condition, an argument of another call) is made by compiled code: what the program does is what it does
/// when the interpreter makes it, and so is what a call it is in the middle of goes on with, after the interpreter is handed the instruction there (its
/// error, a break, a variable a debugger set, an edit).
/// </summary>
[TestClass]
public sealed class CompiledNestedCallTests
{
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private static string Program(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    internal sealed record class Run(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled);

    internal static async Task<Run> RunAsync(string program, VBExecutionEngine engine, IReadOnlyList<(string Name, string Source)>? classes = null)
    {
        classes ??= [];
        var observed = string.Empty;
        IReadOnlyDictionary<string, CompilationResult> compiled = new Dictionary<string, CompilationResult>();
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(classes, program, (provider, run, _) =>
        {
            observed = CompiledDirectCallTests.Observed(run);
            compiled = CompiledExecutionTests.ByName(provider);
            return Task.CompletedTask;
        }, engine: engine);
        return new Run(observed, compiled);
    }

    // the program run both ways: the compiled run is the interpreted one; the caller is compiled, and made its calls in compiled code, all directly but the
    // indirect ones, made through the invoker; it was handed to the interpreter only where it is said to be.
    internal static async Task<string> AssertAlikeAsync(string program, string caller, long calls, bool walksBack = false,
        IReadOnlyList<(string Name, string Source)>? classes = null, long indirect = 0)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, classes);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, classes);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);

        Assert.IsTrue(compiled.Compiled.TryGetValue(caller, out var result), $"{caller} was not called");
        Assert.IsNotNull(result.Body, $"{caller}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        if (walksBack)
        {
            Assert.IsGreaterThan(0L, result.Body.WalkBacks, $"{caller} ran to its end in compiled code");
        }
        else if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual(0L, result.Body.WalkBacks, $"{caller} was handed to the interpreter");
            CompiledDirectCallTests.AssertCalls(calls, (result.Body.DirectCalls, result.Body.IndirectCalls), indirect);
        }

        return compiled.Observed;
    }

    private static string Twice(string type = "Long") => $"Private Function Twice(ByVal x As {type}) As {type}\r\n    Twice = x * 2\r\nEnd Function";

    [TestMethod]
    [DataRow("t = t + Twice(i) + 1", "| 120 |", DisplayName = "a variable given a call and more")]
    [DataRow("t = Twice(i) * Twice(i) - t", "| 220 |", DisplayName = "two calls of one operation")]
    [DataRow("t = t + (Twice(i) \\ 3) Mod 2", "| 3 |", DisplayName = "a call in parentheses")]
    [DataRow("t = t - -Twice(i)", "| 110 |", DisplayName = "a call negated")]
    public async Task ACallInsideTheValueAVariableIsGiven_IsCompiled(string statement, string printed)
    {
        var observed = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Outer(10)",
            "End Sub",
            "Private Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long",
            "    For i = 1 To n",
            $"        {statement}",
            "    Next",
            "    Outer = t",
            "End Function",
            Twice()), "Outer", statement.Split("Twice").Length - 1 == 2 ? 20 : 10);
        StringAssert.Contains(observed, printed);
    }

    // MS-VBAL §3.3.5.2: a bound the array has not is error 9, which the interpreter raises from the instruction, handed what compiled code evaluated before
    // it: the call before the bound is made once, and compiled code goes on after the error its On Error Resume Next was given.
    [TestMethod]
    [DataRow("n = Counted() + UBound(a)", DisplayName = "an array never allocated")]
    [DataRow("n = Counted() + LBound(b, 2)", DisplayName = "a dimension the array has not")]
    public async Task ACallBeforeABoundThatFails_IsMadeOnce(string statement)
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Private Calls As Long",
            "Public Sub Main()",
            "    Debug.Print Outer()",
            "End Sub",
            "Private Function Outer() As String",
            "    Dim a() As Long, b() As Long, n As Long, i As Long",
            "    ReDim b(3)",
            "    On Error Resume Next",
            "    For i = 1 To 1",
            $"        {statement}",
            "    Next",
            "    Outer = Calls & \" \" & Err.Number",
            "End Function",
            "Private Function Counted() As Long",
            "    Calls = Calls + 1",
            "    Counted = 1",
            "End Function"), "Outer", 1), "| 1 9 |");

    // the function result variable given a call, and read with one: the result read is the one before the call.
    [TestMethod]
    public async Task ACallInsideTheValueTheFunctionResultIsGiven_IsCompiled()
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Outer(10)",
            "End Sub",
            "Private Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long",
            "    For i = 1 To n",
            "        Outer = Outer + Twice(i) - 1",
            "    Next",
            "End Function",
            Twice()), "Outer", 10), "| 100 |");

    [TestMethod]
    [DataRow("If Twice(i) > 10 Then t = t + i", "| 40 |", DisplayName = "an If")]
    [DataRow("If Twice(i) Mod 4 = 0 Then t = t + i Else t = t - 1", "| 25 |", DisplayName = "an If with an Else")]
    [DataRow("If Twice(i) Then t = t + 1", "| 10 |", DisplayName = "a call as the condition")]
    public async Task ACallInsideACondition_IsCompiled(string statement, string printed)
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Outer(10)",
            "End Sub",
            "Private Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long",
            "    For i = 1 To n",
            $"        {statement}",
            "    Next",
            "    Outer = t",
            "End Function",
            Twice()), "Outer", 10), printed);

    [TestMethod]
    [DataRow("Do While Twice(i) < 20", "Loop", 11, DisplayName = "a Do While")]
    [DataRow("Do", "Loop Until Twice(i) >= 20", 10, DisplayName = "a Loop Until")]
    [DataRow("While Twice(i) < 20", "Wend", 11, DisplayName = "a While")]
    public async Task ACallInsideTheConditionOfALoop_IsCompiled(string opener, string closer, long calls)
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Outer(0)",
            "End Sub",
            "Private Function Outer(ByVal i As Long) As Long",
            $"    {opener}",
            "        i = i + 1",
            $"    {closer}",
            "    Outer = i",
            "End Function",
            Twice()), "Outer", calls), "| 10 |");

    // a call given the value of another: as an argument of a function whose result is assigned whole, and of a call statement, by value and by reference.
    [TestMethod]
    [DataRow("t = t + Twice(Twice(i))", 20, "| 220 |", DisplayName = "a call of a call")]
    [DataRow("t = Twice(Twice(i) + t)", 20, "| 8144 |", DisplayName = "a call of an operation of a call")]
    [DataRow("Add t, Twice(i)", 20, "| 110 |", DisplayName = "a call statement")]
    [DataRow("Call Add(t, Twice(i) - 1)", 20, "| 100 |", DisplayName = "an explicit call statement")]
    public async Task ACallInsideAnArgument_IsCompiled(string statement, long calls, string printed)
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Outer(10)",
            "End Sub",
            "Private Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long",
            "    For i = 1 To n",
            $"        {statement}",
            "    Next",
            "    Outer = t",
            "End Function",
            "Private Sub Add(ByRef total As Long, ByVal x As Long)",
            "    total = total + x",
            "End Sub",
            Twice()), "Outer", calls), printed);

    // a function called by its bare name, and a function member of an object.
    [TestMethod]
    public async Task AFunctionCalledByItsName_InsideAnExpression_IsCompiled()
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Outer(10)",
            "End Sub",
            "Private Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long",
            "    For i = 1 To n",
            "        t = t + Seven + i",
            "    Next",
            "    Outer = t",
            "End Function",
            "Private Function Seven() As Long",
            "    Seven = 7",
            "End Function"), "Outer", 10), "| 125 |");

    // a function that calls itself inside an expression.
    [TestMethod]
    public async Task AFunctionThatCallsItselfInsideAnExpression_IsCompiled()
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Fib(15)",
            "End Sub",
            "Private Function Fib(ByVal n As Long) As Long",
            CompiledDirectCallTests.Held,
            "    If n < 2 Then",
            "        Fib = n",
            "    Else",
            "        Fib = Fib(n - 1) + Fib(n - 2)",
            "    End If",
            "End Function"), "Fib", 1972), "| 610 |");

    // a callee the interpreter runs: compiled code calls it through the invoker.
    [TestMethod]
    public async Task ACallee_TheInterpreterRuns_IsCalledInsideAnExpression()
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Program(
            "Public Sub Main()",
            "    Debug.Print Outer(10)",
            "End Sub",
            "Private Function Outer(ByVal n As Long) As Long",
            "    Dim i As Long, t As Long",
            "    For i = 1 To n",
            "        t = t + Parsed(i) * 2",
            "    Next",
            "    Outer = t",
            "End Function",
            "Private Function Parsed(ByVal x As Long) As Long",
            "    Parsed = CLng(StrReverse(StrReverse(CStr(x))))",
            "End Function");
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        StringAssert.Contains(compiled.Observed, "| 110 |");
        Assert.IsNull(compiled.Compiled["Parsed"].Body, "Parsed is the interpreter's");
        var outer = compiled.Compiled["Outer"].Body;
        Assert.IsNotNull(outer, string.Join("; ", compiled.Compiled["Outer"].Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual((0L, 10L, 0L), (outer.DirectCalls, outer.IndirectCalls, outer.WalkBacks));
        }
    }

    // an operation that overflows after the call: the interpreter is handed the instruction with the call made, and raises the error; the callee is not
    // called again.
    private static string Overflowing(params string[] handling) => Program([
        "Private Calls As Long",
        "Public Sub Main()",
        "    Debug.Print Outer(32000)",
        "    Debug.Print Calls",
        "End Sub",
        "Private Function Outer(ByVal k As Integer) As Integer",
        "    Dim x As Integer",
        .. handling,
        "End Function",
        "Private Function Big() As Integer",
        "    Calls = Calls + 1",
        "    Big = 1000",
        "End Function"]);

    [TestMethod]
    public async Task AnOperationThatOverflowsAfterTheCall_RaisesItsError_TheCallMadeOnce()
    {
        var observed = await AssertAlikeAsync(Overflowing("    x = Big() + k", "    Outer = x"), "Outer", 1, walksBack: true);
        StringAssert.Contains(observed, "| 6 ");
    }

    [TestMethod]
    public async Task AnOperationThatOverflowsAfterTheCall_UnderResumeNext_GoesOnAfterIt()
        => StringAssert.Contains(await AssertAlikeAsync(Overflowing(
            "    On Error Resume Next",
            "    x = 5",
            "    x = Big() + k",
            "    Outer = x"), "Outer", 1, walksBack: false), "| 5 ; 1 |");

    // Resume runs the statement again, from its start: the call is made again.
    [TestMethod]
    public async Task AnOperationThatOverflowsAfterTheCall_ResumedByAHandler_MakesTheCallAgain()
        => StringAssert.Contains(await AssertAlikeAsync(Overflowing(
            "    On Error GoTo Handler",
            "    x = Big() + k",
            "    Outer = x",
            "    Exit Function",
            "Handler:",
            "    k = 1",
            "    Resume"), "Outer", 2, walksBack: false), "| 1001 ; 2 |");

    // an operand of an integral type or of Currency, in an expression that passes it by reference to a call: read where it is written, before the call left
    // of it, after the call right of it. Compiled code reads it, and makes the call.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Long", "x = a + Bump(a)", 1, "| 3 ; 2 |", DisplayName = "read before the call")]
    [DataRow("Long", "x = Bump(a) + a", 1, "| 4 ; 2 |", DisplayName = "read after the call")]
    [DataRow("Long", "x = a * 10 + Bump(a) * Bump(a)", 2, "| 16 ; 3 |", DisplayName = "read before two calls")]
    [DataRow("Integer", "x = a + Bump(a)", 1, "| 3 ; 2 |", DisplayName = "an Integer")]
    [DataRow("Long", "If a < Bump(a) Then x = 1 Else x = 2", 1, "| 1 ; 2 |", DisplayName = "a condition")]
    [DataRow("Long", "x = (a) + Bump(a)", 1, "| 3 ; 2 |", DisplayName = "in parentheses")]
    [DataRow("Long", "x = a + 0 + Bump(a)", 1, "| 3 ; 2 |", DisplayName = "an operation of it")]
    [DataRow("Long", "x = -a + Bump(a)", 1, "| 1 ; 2 |", DisplayName = "negated")]
    [DataRow("Byte", "x = a + Bump(a)", 1, "| 3 ; 2 |", DisplayName = "a Byte")]
    [DataRow("Currency", "x = a + Bump(a)", 1, "| 3 ; 2 |", DisplayName = "a Currency")]
    [DataRow("LongLong", "x = a + Bump(a)", 1, "| 3 ; 2 |", DisplayName = "a LongLong")]
    [DataRow("Long", "x = Bump(a) + a + Bump(a)", 2, "| 7 ; 3 |", DisplayName = "read between two calls")]
    public async Task AnOperandOfAnIntegralTypeOrCurrency_PassedByReferenceBesideIt_IsReadWhereItIsWritten(string type, string statement, long calls, string printed)
        => StringAssert.Contains(await AssertAlikeAsync(Changing(type, statement), "Outer", calls), printed);

    [TestMethod]
    [DataRow("x = a + Bump(a)", DisplayName = "a Boolean")]
    public async Task ABooleanOperand_PassedByReferenceBesideIt_IsReadWhereItIsWritten(string statement)
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Outer",
            "End Sub",
            "Private Sub Outer()",
            "    Dim a As Boolean, x As Integer",
            "    a = False",
            $"    {statement}",
            "    Debug.Print x",
            "    Debug.Print a",
            "End Sub",
            "Private Function Bump(ByRef y As Boolean) As Boolean",
            "    y = Not y",
            "    Bump = y",
            "End Function"), "Outer", 1), "| -1 ; True |");

    // an operand of a floating-point type or a Date, in an expression that passes it by reference to a call: read when its operation is computed, after the
    // call. Compiled code leaves the statement to the interpreter.
    [TestMethod]
    [DataRow("Double", "Double", "x = a + Bump(a)", "| 4 ; 2 |", DisplayName = "a Double")]
    [DataRow("Single", "Single", "x = a + Bump(a)", "| 4 ; 2 |", DisplayName = "a Single")]
    [DataRow("Date", "Double", "x = a + Bump(a)", "| 4 ; 2 |", DisplayName = "a Date")]
    [DataRow("Double", "Double", "x = (a) + Bump(a)", "| 4 ; 2 |", DisplayName = "in parentheses")]
    [DataRow("Double", "Double", "If a < Bump(a) Then x = 1 Else x = 2", "| 2 ; 2 |", DisplayName = "a condition")]
    public async Task AnOperandOfAFloatingPointTypeOrDate_PassedByReferenceBesideIt_IsReadWhenItsOperationIsComputed(string type, string result, string statement,
        string printed)
        => StringAssert.Contains(await AssertSteppedAlikeAsync(Changing(type, statement, result, "CDbl(a)"), "a"), printed);

    // an operand compiled code does not read, in an expression that passes it by reference to a call: of a Variant, a String, a variable of the module, a
    // field of a record, an element of an array. Its type decides when it is read, whatever it is.
    [TestMethod]
    [DataRow("Variant", "", "Dim a As Variant, x As Variant", "a = 1", "x = a + Bump(a)", "x ;; a", "| 4 ; 2 |", DisplayName = "a Variant")]
    [DataRow("Variant", "", "Dim a As Variant, x As Variant", "a = CLng(1)", "x = a + Bump(a)", "x ;; a ;; TypeName(a)", "| 4 ; 2 ; Long |",
        DisplayName = "a Variant holding a Long")]
    [DataRow("Long", "", "Dim s As String, t As String", "s = \"a\"", "t = s & Ap(s)", "t ;; s", "| abab ; ab |", DisplayName = "a String")]
    [DataRow("Long", "", "Dim s As String, t As String", "s = \"a\"", "t = (s) & Ap(s)", "t ;; s", "| abab ; ab |", DisplayName = "a String in parentheses")]
    [DataRow("Long", "", "Dim s As String, t As String", "s = \"a\"", "t = s & \"\" & Ap(s)", "t ;; s", "| aab ; ab |",
        DisplayName = "an operation of a String")]
    [DataRow("Long", "", "Dim s As String * 3, t As String", "s = \"a\"", "t = s & Pre(s)", "\"[\" & t & \"]\"", "| [a  ba  ] |",
        DisplayName = "a fixed-length String")]
    [DataRow("Long", "Private g As Long ;; Private Function SetG() As Long ;; g = g + 1 ;; SetG = 0 ;; End Function", "Dim x As Long", "g = 1",
        "x = g + SetG()", "x ;; g", "| 1 ; 2 |", DisplayName = "a Long of the module")]
    [DataRow("Long", "Private gd As Double ;; Private Function SetD() As Double ;; gd = gd + 1 ;; SetD = 0 ;; End Function", "Dim x As Double", "gd = 1",
        "x = gd + SetD()", "x ;; gd", "| 2 ; 2 |", DisplayName = "a Double of the module")]
    [DataRow("Long", "Private Type TPair ;; X As Long ;; Y As Long ;; End Type", "Dim r As TPair, x As Long", "r.X = 1", "x = r.X + Bump(r.X)", "x ;; r.X",
        "| 3 ; 2 |", DisplayName = "a Long field")]
    [DataRow("Long", "", "Dim v(1 To 2) As Long, x As Long", "v(1) = 1", "x = v(1) + Bump(v(1))", "x ;; v(1)", "| 3 ; 2 |", DisplayName = "a Long element")]
    [DataRow("Double", "", "Dim v(1 To 2) As Double, x As Double", "v(1) = 1", "x = v(1) + Bump(v(1))", "x ;; v(1)", "| 4 ; 2 |",
        DisplayName = "a Double element")]
    [DataRow("Long", "", "Dim v(1 To 3) As Long, i As Long, x As Long", "v(1) = 10 : v(2) = 20 : v(3) = 30 : i = 1", "x = v(i) + Bump(i)", "x ;; i",
        "| 12 ; 2 |", DisplayName = "a Long element, its index changed")]
    [DataRow("Long", "", "Dim v(1 To 3) As Long, i As Long, x As Long", "v(1) = 10 : v(2) = 20 : v(3) = 30 : i = 1", "x = v(i) + Poke(v, i)", "x ;; i ;; v(1)",
        "| 10 ; 2 ; 11 |", DisplayName = "a Long element, it and its index changed")]
    [DataRow("Double", "", "Dim v(1 To 3) As Double, i As Long, x As Double", "v(1) = 10 : v(2) = 20 : v(3) = 30 : i = 1", "x = v(i) + Poke(v, i)",
        "x ;; i ;; v(1)", "| 20 ; 2 ; 11 |", DisplayName = "a Double element, it and its index changed")]
    [TestCategory(TestCategories.Slow)]
    public async Task AnOperandCompiledCodeDoesNotRead_PassedByReferenceBesideIt_IsReadAsItsTypeHasIt(string type, string head, string declared, string assigned,
        string statement, string printed, string expected)
        => StringAssert.Contains(await AssertInterpretedAlikeAsync(Ordering(type, head, declared, assigned, statement, printed)), expected);

    // what MS-VBA computes of an operand after a call right of it, beside one it computes before.
    [TestMethod]
    [Ignore("measured in MS-VBA, rule not yet known; ticket")]
    [DataRow("Double", "", "Dim a As Double, x As Double", "a = 1", "x = a + 0 + Bump(a)", "x ;; a", "| 4 ; 2 |", DisplayName = "an operation of a Double")]
    [DataRow("Double", "", "Dim a As Double, x As Double", "a = 1", "x = -a + Bump(a)", "x ;; a", "| 0 ; 2 |", DisplayName = "a Double negated")]
    [DataRow("Long", "", "Dim s As String, x As Double", "s = \"1\"", "x = -s + One(s)", "x ;; s", "| 0 ; 11 |", DisplayName = "a String negated")]
    [DataRow("Double", "", "Dim a As Double, x As Double", "a = 1", "x = Bump(a) + a + Bump(a)", "x ;; a", "| 8 ; 3 |",
        DisplayName = "a Double read between two calls")]
    public async Task AnOperationOfAnOperand_PassedByReferenceBesideIt_IsComputedAsMSVBAComputesIt(string type, string head, string declared, string assigned,
        string statement, string printed, string expected)
        => StringAssert.Contains(await AssertInterpretedAlikeAsync(Ordering(type, head, declared, assigned, statement, printed)), expected);

    // a field of a record of a floating-point type, read beside a call given it by reference: read when the operation is computed.
    [TestMethod]
    [Ignore("measured in MS-VBA: a Double field is read when its operation is computed; the interpreter reads a field where it is written; ticket")]
    public async Task AFieldOfAFloatingPointType_PassedByReferenceBesideIt_IsReadWhenItsOperationIsComputed()
        => StringAssert.Contains(await AssertInterpretedAlikeAsync(Ordering("Double", "Private Type TReal ;; X As Double ;; Y As Double ;; End Type",
            "Dim r As TReal, x As Double", "r.X = 1", "x = r.X + Bump(r.X)", "x ;; r.X")), "| 4 ; 2 |");

    // an argument that makes no call, beside a call given the variable it reads by reference: evaluated after the call, wherever it is written (RD-VBAL
    // §5.3.1.11). Compiled code evaluates it, and makes both calls.
    [TestMethod]
    [DataRow("Long", "x = Sum2(a, Bump(a))", DisplayName = "a variable left of the call")]
    [DataRow("Long", "x = Sum2(Bump(a), a)", DisplayName = "a variable right of the call")]
    [DataRow("Double", "x = Sum2(a, Bump(a))", DisplayName = "a Double")]
    [DataRow("Long", "x = Sum2(a + 0, Bump(a))", DisplayName = "an operation of it")]
    [DataRow("Long", "x = Sum2((a), Bump(a))", DisplayName = "in parentheses")]
    [DataRow("Long", "x = Sum2(a * 1, Bump(a)) + 0", DisplayName = "an operation of it, in an operation")]
    public async Task AnArgumentReadingAVariable_BesideACallGivenItByReference_TakesItsValueAfterTheCall(string type, string statement)
        => StringAssert.Contains(await AssertAlikeAsync(Changing(type, statement), "Outer", 2), "| 22 ; 2 |");

    // the same of an element, a field and a variable of the module, which the call beside the argument changes: each is read as the call left it. Poke adds
    // 1 to the element, then to its index, and returns 0; Lift adds 1 to the field, SetG to the module's variable, field and element, and they return 0.
    // The array of the procedure is a dynamic one, which compiled code gives whole to Poke.
    [TestMethod]
    [DataRow("Long", "x = Sum2(v(1), Poke(v, i))", 2, "| 20 ; 2 |", DisplayName = "an element left of the call")]
    [DataRow("Long", "x = Sum2(Poke(v, i), v(1))", 2, "| 2 ; 2 |", DisplayName = "an element right of the call")]
    [DataRow("Double", "x = Sum2(v(1), Poke(v, i))", 2, "| 20 ; 2 |", DisplayName = "an element of an array of Doubles")]
    [DataRow("Long", "x = Sum2(v(i), Poke(v, i))", 2, "| 50 ; 2 |", DisplayName = "an element whose index the call changes")]
    [DataRow("Long", "x = Sum2(Sum2(v(1), 0), Poke(v, i))", 3, "| 100 ; 2 |", DisplayName = "an argument of a call made before")]
    [DataRow("Long", "x = v(1) + Sum2(v(1), Poke(v, i))", 2, "| 21 ; 2 |", DisplayName = "an operand, read where it is written, and an argument")]
    [DataRow("Long", "x = Sum2(mv(1), SetG())", 2, "| 20 ; 1 |", DisplayName = "an element of an array of the module")]
    [DataRow("Long", "x = Sum2(r.X, Lift(r))", 2, "| 20 ; 1 |", DisplayName = "a field of a record")]
    [DataRow("Long", "x = Sum2(m.X + i, SetG())", 2, "| 30 ; 1 |", DisplayName = "a field of a record of the module, in an operation")]
    [DataRow("Long", "x = Sum2(g, SetG())", 2, "| 20 ; 1 |", DisplayName = "a variable of the module")]
    public async Task AnArgumentReadingWhatTheCallBesideItChanges_TakesItsValueAfterTheCall(string type, string statement, long calls, string expected)
        => StringAssert.Contains(await AssertAlikeAsync(Ordering(type, string.Join(" ;; ",
            "Private Type TPair", "X As Long", "Y As Long", "End Type", "Private m As TPair", "Private g As Long", "Private mv(1 To 3) As Long",
            "Private Function Lift(ByRef p As TPair) As Long", "p.X = p.X + 1", "Lift = 0", "End Function",
            "Private Function SetG() As Long", "g = g + 1", "m.X = m.X + 1", "mv(1) = mv(1) + 1", "SetG = 0", "End Function"),
            $"Dim v() As {type}, r As TPair, i As Long, x As {type}",
            "ReDim v(1 To 3) : v(1) = 1 : v(2) = 5 : i = 1 : r.X = 1 : m.X = 1 : g = 1 : mv(1) = 1", statement, "x ;; i"),
            "Outer", calls), expected);

    // what MS-VBA may compute after the call, compiled code leaves to the interpreter.
    [TestMethod]
    [DataRow("Double", "x = a + 0 + Bump(a)", DisplayName = "an operation of a Double")]
    [DataRow("Double", "x = -a + Bump(a)", DisplayName = "a Double negated")]
    public async Task AnOperandMSVBAMayComputeAfterTheCall_IsLeftToTheInterpreter(string type, string statement)
        => await AssertSteppedAlikeAsync(Changing(type, statement, printed: "CDbl(a)"), "a");

    // a variable given to a String parameter by value, beside a call given it by reference: its text is taken when the call is made.
    [TestMethod]
    public async Task AVariableGivenByValueToAStringParameter_BesideACallGivenItByReference_IsReadWhenTheCallIsMade()
        => StringAssert.Contains(await AssertAlikeAsync(Ordering("Long",
            "Private Function Joined(ByVal u As String, ByVal w As Long) As Long ;;     Joined = Val(u) * 10 + w ;; End Function",
            "Dim a As Long, x As Long", "a = 1", "x = Joined(a, Bump(a))", "x ;; a"), "Outer", 2), "| 22 ; 2 |");

    // calls given what other calls return and elements of arrays, as a digest's rounds are written: compiled code makes every call.
    [TestMethod]
    [DataRow("Private", "", "e = Add(Add(Add(e, a), K(i And 3)), B(i And 3))", 18, "| 3384 |", DisplayName = "arrays of the module")]
    [DataRow("", "Dim", "e = Add(Add(Add(e, a), K(i And 3)), B(i And 3))", 18, "| 3384 |", DisplayName = "arrays of the procedure")]
    [DataRow("", "Static", "e = Add(Add(Add(e, a), K(i And 3)), B(i And 3))", 18, "| 3384 |", DisplayName = "Static arrays")]
    [DataRow("Private", "", "e = Add(e, a) Xor Add(e Xor a, K(i And 3) Xor a)", 12, "| 23 |", DisplayName = "an element in an operation")]
    [DataRow("Private", "", "e = Add(Add(e, 5) Xor Add(a, 2), Add(a, 3) Xor Add(e, 4)) Xor Add(i Xor a, K((i And 3) Xor 1) Xor e)", 36, "| 2175 |",
        DisplayName = "operations of calls")]
    public async Task ACallGivenElementsAndWhatOtherCallsReturn_IsCompiled(string ofTheModule, string ofTheProcedure, string statement, long calls, string printed)
        => StringAssert.Contains(await AssertAlikeAsync(Mixing(ofTheModule, ofTheProcedure, statement), "Outer", calls), printed);

    // Outer mixes the elements of two arrays, declared by the module or by itself, into e.
    private static string Mixing(string ofTheModule, string ofTheProcedure, string statement)
    {
        const string arrays = "K(0 To 3) As Long, B(0 To 3) As Long";
        return Program([
            .. ofTheModule.Length > 0 ? [$"{ofTheModule} {arrays}"] : Array.Empty<string>(),
            "Public Sub Main()",
            "    Debug.Print Outer(5)",
            "End Sub",
            "Private Function Outer(ByVal n As Long) As Long",
            .. ofTheProcedure.Length > 0 ? [$"    {ofTheProcedure} {arrays}"] : Array.Empty<string>(),
            "    Dim i As Long, a As Long, e As Long",
            "    For i = 0 To 3",
            "        K(i) = i * 11 + 1",
            "        B(i) = i * 5 + 2",
            "    Next",
            "    a = 7",
            "    For i = 0 To n",
            $"        {statement}",
            "    Next",
            "    Outer = e",
            "End Function",
            "Private Function Add(ByVal x As Long, ByVal y As Long) As Long",
            "    Add = (x * 3 + y) Mod 10007",
            "End Function"]);
    }

    // an operation of calls given to a call, ahead of another call: the calls inside it are made first, each given what its arguments read then (RD-VBAL
    // §5.3.1.11). Sqr is such a call, and Bump changes the variable after it.
    [TestMethod]
    [DataRow("x = Sum2(Sum2(a, 1) + Sum2(a, 2), Bump(a))", 4, "| 835 ; 5 |", DisplayName = "of functions of the module")]
    [DataRow("x = Sum2(Sqr(a) * 10, Bump(a))", 2, "| 205 ; 5 |", DisplayName = "of a function of the standard library")]
    public async Task AnOperationOfCalls_BesideACallThatChangesWhatTheyAreGiven_IsOfWhatTheyWereGiven(string statement, long calls, string expected)
        => StringAssert.Contains(await AssertAlikeAsync(Ordering("Long", "", "Dim a As Long, x As Long", "a = 4", statement, "x ;; a"), "Outer", calls), expected);

    // what an operation of a call reads outside the call, it reads after the calls among the arguments, its own included, whatever runs it (RD-VBAL
    // §5.3.1.11).
    [TestMethod]
    [DataRow("x = Sum2(a + Bump(a), 0)", "| 40 ; 2 |", DisplayName = "beside the call that changes it")]
    [DataRow("x = Sum2(Sqr(a) + a, Bump(a))", "| 32 ; 2 |", DisplayName = "beside a function of the standard library")]
    [DataRow("x = Sum2(Sum2(1, 1) + a, Bump(a))", "| 132 ; 2 |", DisplayName = "beside a function of the module")]
    public async Task AVariableReadBesideACallInAnArgument_TakesItsValueAfterTheCallThatChangesIt(string statement, string expected)
        => StringAssert.Contains(await AssertInterpretedAlikeAsync(Changing("Long", statement)), expected);

    // a parameter passed by reference, of a variable of the module that the call beside its read changes: the parameter is that variable, read after the call,
    // whatever is right of the argument.
    [TestMethod]
    [DataRow("0", "| 20 ; 2 |", DisplayName = "left of a literal")]
    [DataRow("Sqr(4)", "| 22 ; 2 |", DisplayName = "left of a function of the standard library")]
    public async Task AParameterReadBesideACallThatChangesItsVariable_IsReadAfterTheCall(string right, string expected)
        => StringAssert.Contains(await AssertAlikeAsync(Ordering("Long", string.Join(" ;; ",
            "Private g As Long", "Private Function SetG() As Long", "g = g + 1", "End Function",
            "Private Function Own(ByRef p As Long) As Long", $"Own = Sum2(p + SetG(), {right})", "End Function"),
            "Dim x As Long", "g = 1", "x = Own(g)", "x ;; g"), "Own", 2), expected);

    // a public variable of an object declared As New, read in an argument: the read makes the object, whose Initialize changes what the argument reads beside
    // it, or what the argument left of it reads outside its own calls. The object is made once, and so is the call.
    [TestMethod]
    [DataRow("x = Sum3(Five(), g + o.X, 5)", "| 50205 ; 2 ; 1 |", DisplayName = "in the same argument")]
    [DataRow("x = Sum3(Five(), Sqr(g) + g, o.X)", "| 50300 ; 2 ; 1 |", DisplayName = "in the argument right of it")]
    public async Task AReadThatMakesAnObject_ComesBeforeWhatAnArgumentReadsOutsideItsCalls(string statement, string expected)
        => StringAssert.Contains(await AssertInterpretedAlikeAsync(Ordering("Long", string.Join(" ;; ",
            "Public g As Long", "Private Fives As Long",
            "Private Function Five() As Long", "Fives = Fives + 1", "Five = 5", "End Function",
            "Private Function Sum3(ByVal u As Long, ByVal v As Long, ByVal w As Long) As Long", "Sum3 = u * 10000 + v * 100 + w", "End Function"),
            "Dim o As New Counter, x As Long", "g = 1", statement, "x ;; g ;; Fives"),
            [("Counter", ModuleWorkspace.ClassModule("Counter", "Option Explicit", "Public X As Long",
                "Private Sub Class_Initialize()", "    g = g + 1", "End Sub"))]), expected);

    // a call that returns a String, given to the default member of a Collection an array holds: made ahead of the rest of the argument, once, and given to
    // the member as the value it is.
    [TestMethod]
    public async Task ACallGivenToTheDefaultMemberOfAnElement_OfACollection_IsMadeOnce()
        => StringAssert.Contains(await AssertCompiledAlikeAsync(Ordering("Long", string.Join(" ;; ",
            "Private Onces As Long", "Private Function KeyOf(ByVal n As Long) As String", "Onces = Onces + 1", "KeyOf = \"k\" & n", "End Function"),
            "Dim c(1 To 2) As Collection, i As Long, x As Long", "i = 1 : Set c(1) = New Collection : c(1).Add 7, \"k1\"",
            "x = Sum2(c(i)(KeyOf(1)), 3)", "x ;; Onces")), "| 73 ; 1 |");

    // a call inside an argument of the default member of an element, which is itself inside an argument: ahead of the rest of both, it is made once, and
    // again at each pass of a loop. Item(2, 2) is 22, and Item(3, 2) is 32.
    [TestMethod]
    [DataRow("x = Sum2(a(i)(Once() + 1, 2), 3)", "| 223 ; 1 |", DisplayName = "one statement")]
    [DataRow("For k = 1 To 2 : x = x + Sum2(a(i)(Once() + 1, 2), 3) : Next", "| 546 ; 2 |", DisplayName = "in a loop")]
    public async Task ACallInsideAnArgumentOfTheDefaultMemberOfAnElement_IsMadeOnce(string statement, string expected)
        => StringAssert.Contains(await AssertCompiledAlikeAsync(Ordering("Long", Once,
            "Dim a(1 To 2) As Grid, i As Long, k As Long, x As Long", "i = 1 : Set a(1) = New Grid", statement, "x ;; Onces"),
            [("Grid", ModuleWorkspace.ClassModule("Grid", "Option Explicit", "Public Property Get Item(ByVal u As Long, ByVal w As Long) As Long",
                "Attribute Item.VB_UserMemId = 0", "    Item = u * 10 + w", "End Property"))]), expected);

    // an object made in the rest of an argument whose calls are made ahead, given to the default member of an element, and one given to the call itself: the
    // one the call is given is let go of last (RD-VBAL §5.3.1.11). First adds 1 to the text when it terminates, Second adds 2.
    [TestMethod]
    public async Task AnObjectMadeInTheRestOfAnArgument_TerminatesBeforeTheOneTheCallIsGiven()
        => StringAssert.Contains(await AssertCompiledAlikeAsync(Ordering("Long", string.Join(" ;; ", "Public Gone As String", Once,
            "Private Function Take(ByVal n As Long, ByVal s As Second) As Long", "Take = n", "End Function"),
            "Dim a(1 To 2) As Holder, i As Long, x As Long", "i = 1 : Set a(1) = New Holder", "x = Take(a(i)(New First, Once()), New Second)", "x ;; Gone"),
            [
                ("Holder", ModuleWorkspace.ClassModule("Holder", "Option Explicit", "Public Property Get Item(ByVal t As First, ByVal n As Long) As Long",
                    "Attribute Item.VB_UserMemId = 0", "    Item = n", "End Property")),
                ("First", ModuleWorkspace.ClassModule("First", "Option Explicit", "Private Sub Class_Terminate()", "    Gone = Gone & \"1\"", "End Sub")),
                ("Second", ModuleWorkspace.ClassModule("Second", "Option Explicit", "Private Sub Class_Terminate()", "    Gone = Gone & \"2\"", "End Sub")),
            ]), "| 1 ; 12 |");

    private const string Once = "Private Onces As Long ;; Private Function Once() As Long ;; Onces = Onces + 1 ;; Once = Onces ;; End Function";

    // an operation that fails, in an argument that also calls: it is computed once the calls among the arguments are made, its own argument's included, and
    // the arguments right of it are evaluated, so each call is made, once, and the error raised is the first of that order (RD-VBAL §5.3.1.11). Big() + Big()
    // is 20000 + 20000, of type Integer. Nothing is assigned.
    [TestMethod]
    [DataRow("x = Sum2(Big() + Big(), Other())", "| 6 ; 5 ; 2 ; 1 |", DisplayName = "left of a call")]
    [DataRow("x = Sum2(Big() + Big(), 1 \\ z)", "| 11 ; 5 ; 2 ; 0 |", DisplayName = "left of an operation that fails")]
    [DataRow("x = Sum2(1 \\ z + Big(), 0)", "| 11 ; 5 ; 1 ; 0 |", DisplayName = "left of its own argument's call")]
    [DataRow("x = Sum2(1 \\ z + Sqr(-1), 0)", "| 5 ; 5 ; 0 ; 0 |", DisplayName = "left of a function of the standard library that fails")]
    public async Task AnOperationThatFails_InAnArgumentThatCalls_FailsAfterWhatComesBeforeIt(string statement, string expected)
        => StringAssert.Contains(await AssertInterpretedAlikeAsync(Ordering("Long", string.Join(" ;; ",
            "Private Bigs As Long", "Private Others As Long",
            "Private Function Big() As Integer", "Bigs = Bigs + 1", "Big = 20000", "End Function",
            "Private Function Other() As Long", "Others = Others + 1", "Other = 1", "End Function"),
            "Dim x As Long, z As Long", "x = 5 : On Error Resume Next", statement, "Err.Number ;; x ;; Bigs ;; Others")), expected);

    // the fields of the record a With names, given to a call inside another.
    [TestMethod]
    public async Task ACallGivenFieldsOfTheRecordOfAWith_InsideAnother_IsCompiled()
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Private Type TPair",
            "    H1 As Long",
            "    H2 As Long",
            "End Type",
            "Public Sub Main()",
            "    Dim R As TPair",
            "    R.H1 = 1",
            "    R.H2 = 2",
            "    Outer R",
            "    Debug.Print R.H1 & \",\" & R.H2",
            "End Sub",
            "Private Sub Outer(ByRef R As TPair)",
            "    Dim i As Long",
            "    With R",
            "        For i = 1 To 3",
            "            .H1 = Add(Add(.H2, 4), i)",
            "            .H2 = Add(.H1, Add(4, .H2))",
            "        Next",
            "    End With",
            "End Sub",
            "Private Function Add(ByVal x As Long, ByVal y As Long) As Long",
            "    Add = (x * 3 + y) Mod 10007",
            "End Function"), "Outer", 12), "| 7451,5401 |");

    // a function that makes an object, given a sum with a field of the module's record, inside the call its object is given to.
    [TestMethod]
    public async Task ACallThatMakesAnObject_GivenASumWithAField_InsideAnother_IsCompiled()
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Private Type TPair",
            "    X As Long",
            "    Y As Long",
            "End Type",
            "Private this As TPair",
            "Public Sub Main()",
            "    this.X = 1",
            "    this.Y = 2",
            "    Debug.Print Outer(3)",
            "End Sub",
            "Private Function Outer(ByVal a As Long) As Long",
            "    Dim x As Long",
            "    x = Shown(Create(this.X + a, this.Y))",
            "    Outer = x",
            "End Function",
            "Private Function Create(ByVal X As Long, ByVal Y As Long) As Place",
            "    Dim Made As Place",
            "    Set Made = New Place",
            "    Made.X = X",
            "    Made.Y = Y",
            "    Set Create = Made",
            "End Function",
            "Private Function Shown(ByVal P As Place) As Long",
            "    Shown = P.X * 100 + P.Y",
            "End Function"), "Outer", 2, classes: [("Place", ModuleWorkspace.ClassModule("Place", "Option Explicit", "Public X As Long", "Public Y As Long"))]),
            "| 402 |");

    // a subscript out of range in an argument that makes no call: the call beside it was made, once, wherever it is written, and the call given both is not
    // (RD-VBAL §5.3.1.11). The interpreter raises the error, handed what compiled code evaluated.
    [TestMethod]
    [DataRow("x = Sum2(Counted(), v(9))", DisplayName = "right of the call")]
    [DataRow("x = Sum2(v(9), Counted())", DisplayName = "left of the call")]
    public async Task AnArgumentThatFails_BesideACall_FailsOnceTheCallIsMade(string statement)
        => StringAssert.Contains(await AssertAlikeAsync(Ordering("Long",
            "Private Calls As Long ;; Private Function Counted() As Long ;; Calls = Calls + 1 ;; Counted = 1 ;; End Function",
            "Dim v(1 To 3) As Long, x As Long", "x = 5 : On Error Resume Next", statement, "Err.Number ;; x ;; Calls"), "Outer", 1), "| 9 ; 5 ; 1 |");

    // a call on the object another call returns, given an element of the array that call changes.
    [TestMethod]
    public async Task AnArgumentOfACallOnWhatACallReturns_RunsAsTheInterpreterRunsIt()
        => await AssertInterpretedAlikeAsync(Ordering("Long",
            "Private Function Made(ByRef w() As Long) As Echo ;; w(1) = w(1) + 1 ;; Set Made = New Echo ;; End Function",
            "Dim v() As Long, x As Long", "ReDim v(1 To 3) : v(1) = 1", "x = Made(v).Same(v(1))", "x ;; v(1)"),
            [("Echo", ModuleWorkspace.ClassModule("Echo", "Option Explicit", "Public Function Same(ByVal N As Long) As Long", "    Same = N", "End Function"))]);

    // an argument read beside one that makes an object whose Initialize changes what it reads.
    [TestMethod]
    public async Task AnArgumentRightOfANewWhoseInitializeChangesIt_RunsAsTheInterpreterRunsIt()
        => await AssertInterpretedAlikeAsync(Ordering("Long",
            "Public g As Long ;; Private Function Five() As Long ;; Five = 5 ;; End Function",
            "Dim B As Box, x As Long", "Set B = New Box : g = 1", "x = B.Take3(New Marker, g, Five())", "x ;; g"),
            [
                ("Box", ModuleWorkspace.ClassModule("Box", "Option Explicit",
                    "Public Function Take3(ByVal M As Marker, ByVal U As Long, ByVal W As Long) As Long", "    Take3 = U * 10 + W", "End Function")),
                ("Marker", ModuleWorkspace.ClassModule("Marker", "Option Explicit", "Private Sub Class_Initialize()", "    g = g + 1", "End Sub")),
            ]);

    // two parameters passed by reference, which may be the same variable of the caller: one read, the other passed by reference inside the same expression.
    // The one read is a Long, read where it is written.
    [TestMethod]
    public async Task AParameterReadInAnExpressionThatPassesAnotherByReference_IsReadWhereItIsWritten()
        => StringAssert.Contains(await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim a As Long",
            "    a = 1",
            "    Outer a, a",
            "End Sub",
            "Private Sub Outer(ByRef p As Long, ByRef q As Long)",
            "    Dim x As Long",
            "    x = p + Bump(q)",
            "    x = x * 10",
            "    Debug.Print x",
            "    Debug.Print p",
            "End Sub",
            "Private Function Bump(ByRef y As Long) As Long",
            "    y = y + 1",
            "    Bump = y",
            "End Function"), "Outer", 1), "| 30 ; 2 |");

    // a variable read beside a call given another by reference: compiled code reads it, and makes the call.
    [TestMethod]
    [DataRow("Long", DisplayName = "a Long")]
    [DataRow("Double", DisplayName = "a Double")]
    public async Task AVariableReadBesideACallGivenAnotherByReference_IsCompiled(string type)
        => StringAssert.Contains(await AssertAlikeAsync(Ordering(type, "", $"Dim a As {type}, b As {type}, x As {type}", "a = 1 : b = 1", "x = a + Bump(b)",
            "x ;; a"), "Outer", 1), "| 3 ; 1 |");

    // the program run both ways, alike, whatever runs it.
    private static async Task<string> AssertInterpretedAlikeAsync(string program, IReadOnlyList<(string Name, string Source)>? classes = null)
    {
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, classes);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, classes);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        return compiled.Observed;
    }

    // the program run both ways, alike, with calls of Outer made in compiled code.
    private static async Task<string> AssertCompiledAlikeAsync(string program, IReadOnlyList<(string Name, string Source)>? classes = null)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, classes);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, classes);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        Assert.IsTrue(compiled.Compiled.TryGetValue("Outer", out var result), "Outer was not called");
        Assert.IsNotNull(result.Body, $"Outer: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsGreaterThan(0L, result.Body.DirectCalls + result.Body.IndirectCalls,
                string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));
        }

        return compiled.Observed;
    }

    private static async Task<string> AssertSteppedAlikeAsync(string program, string variable)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        Assert.IsTrue(compiled.Compiled.TryGetValue("Outer", out var result), "Outer was not called");
        Assert.IsNotNull(result.Body, $"Outer: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
        Assert.IsTrue(result.Stepped.Any(reason => reason is { Kind: IneligibilityKind.OperandPassedByReference } && reason.Detail == variable),
            string.Join("; ", result.Stepped.Select(reason => $"{reason.Kind} {reason.Detail}")));
        return compiled.Observed;
    }

    // a statement of Outer that reads a and passes it by reference to Bump, which adds 1 to it (or to Sum2, which is given two values by value).
    private static string Changing(string type, string statement, string? result = null, string printed = "a")
        => Ordering(type, "", $"Dim a As {type}, x As {result ?? type}", "a = 1", statement, $"x ;; {printed}");

    // a program whose Outer declares, assigns, runs a statement and prints what it says (lines apart by " ;; "), the module's head first. Bump adds 1 to a
    // variable of type it is given by reference, Sum2 is given two by value; Ap appends "b" to a String, Pre prepends "b", One appends "1"; Poke adds 1 to
    // the element of an array of type it is given the index of, and 1 to the index.
    private static string Ordering(string type, string head, string declared, string assigned, string statement, string printed) => Program([
        .. head.Split(" ;; ", StringSplitOptions.RemoveEmptyEntries),
        "Public Sub Main()",
        "    Outer",
        "End Sub",
        "Private Sub Outer()",
        $"    {declared}",
        $"    {assigned}",
        $"    {statement}",
        .. printed.Split(" ;; ").Select(line => $"    Debug.Print {line}"),
        "End Sub",
        $"Private Function Bump(ByRef y As {type}) As {type}",
        "    y = y + 1",
        "    Bump = y",
        "End Function",
        $"Private Function Sum2(ByVal u As {type}, ByVal w As {type}) As {type}",
        "    Sum2 = u * 10 + w",
        "End Function",
        "Private Function Ap(ByRef y As String) As String",
        "    y = y & \"b\"",
        "    Ap = y",
        "End Function",
        "Private Function Pre(ByRef y As String) As String",
        "    y = \"b\" & y",
        "    Pre = y",
        "End Function",
        "Private Function One(ByRef y As String) As String",
        "    y = y & \"1\"",
        "    One = y",
        "End Function",
        $"Private Function Poke(ByRef w() As {type}, ByRef k As Long) As {type}",
        "    w(k) = w(k) + 1",
        "    k = k + 1",
        "    Poke = 0",
        "End Function"]);

    private static Task<ExecuteResult> Resume(EnvironmentSessionProvider provider)
        => new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
            .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(Patience);

    private static Task<DebugAck> Terminate(EnvironmentSessionProvider provider)
        => new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams(), CancellationToken.None).WaitAsync(Patience);

    private static SyntaxNode Statement(string text)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Execute.bas"), $"Public Sub E()\r\n{text}\r\nEnd Sub\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        return parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single().Children.OfType<StatementNode>().Single();
    }

    // Main waits at its Stop; resumed, it calls Outer, which waits in a call inside an expression, of Inner; then the module is defined again as edited, or
    // a debugger runs statements in Outer's frame, and the program goes on to its end.
    private static async Task<(string Observed, CompiledBody? Outer)> WaitedInAsync(string program, string? edited, string[] statements, VBExecutionEngine engine)
    {
        var observed = "";
        CompiledBody? outer = null;
        await ModuleWorkspace.InspectAsync([], program, async (provider, first, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, first.Outcome, first.ErrorMessage);
            try
            {
                var stopped = await Resume(provider);
                Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
                Assert.AreEqual(("Inner", "Outer"), (provider.Execution.Stack().Frames[0].Procedure, provider.Execution.Stack().Frames[1].Procedure));
                if (edited is not null)
                {
                    Assert.IsEmpty(await ModuleWorkspace.ReloadOnlyAsync(provider, ["Program"], ("Program", ModuleType.StdModule, edited)));
                }

                foreach (var statement in statements)
                {
                    var frame = provider.Execution.Stack().Frames.Single(frame => frame.Procedure == "Outer");
                    var made = await new HostDebugExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>())
                        .Handle(new HostDebugExecuteParams { FrameId = frame.Id, Json = PlatformJson.Serialize(Statement(statement)) }, CancellationToken.None)
                        .WaitAsync(Patience);
                    Assert.IsTrue(made.Success, made.Error);
                }

                var run = await Resume(provider);
                observed = $"{run.Outcome} | {string.Join(" ; ", run.Output.Select(line => line.Trim()))} | {run.ErrorNumber} {run.ErrorMessage} @{run.ErrorLine}";
                outer = provider.Image.Compiler.Results.SingleOrDefault(result => result.Procedure.Name == "Outer").Result?.Body;
            }
            finally
            {
                if (provider.Execution.State is not ProgramState.Idle)
                {
                    _ = await Terminate(provider);
                }
            }
        }, debug: true, engine: engine);
        return (observed, outer);
    }

    private static async Task<string> AssertWaitedAlikeAsync(string program, string? edited, params string[] statements)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await WaitedInAsync(program, edited, statements, VBExecutionEngine.Interpreter);
        var (observed, outer) = await WaitedInAsync(program, edited, statements, VBExecutionEngine.Compiled);
        Assert.AreEqual(interpreted.Observed, observed);
        Assert.IsNotNull(outer, "Outer runs compiled");
        Assert.IsGreaterThan(0L, outer.DirectCalls, "Outer called Inner in compiled code");
        return observed;
    }

    // Outer sums a and what Inner returns, and waits in Inner's first call, inside the sum: a was read before the call.
    private static string Summing(string sum = "t = t + a + Inner(i)", string after = "a = a * 2") => Program(
        "Public Sub Main()",
        "    Stop",
        "    Debug.Print Outer(3)",
        "End Sub",
        "Private Function Outer(ByVal n As Long) As Long",
        "    Dim i As Long, t As Long, a As Long",
        "    a = 1",
        "    For i = 1 To n",
        $"        {sum}",
        $"        {after}",
        "    Next",
        "    Outer = t",
        "End Function",
        "Private Function Inner(ByVal x As Long) As Long",
        "    If x = 1 Then Stop",
        "    Inner = x * 10",
        "End Function");

    [TestMethod]
    public async Task ACallInsideAnExpression_ThatWaits_GoesOnWithWhatWasEvaluated()
        => StringAssert.Contains(await AssertWaitedAlikeAsync(Summing(), null), "| 67 |");

    // a variable read before the call, that a debugger sets while the program waits in the callee: the sum is of what it was read as.
    [TestMethod]
    public async Task AnOperandReadBeforeTheCall_SetWhileItWaits_IsWhatItWasRead()
        => StringAssert.Contains(await AssertWaitedAlikeAsync(Summing(), null, "a = 100", "t = 1000"), "| 661 |");

    // a variable given beside the call, that a debugger sets while the program waits in the callee: read after the call, it is what the debugger set.
    [TestMethod]
    public async Task AnArgumentReadAfterTheCall_SetWhileItWaits_IsWhatItWasSetTo()
        => StringAssert.Contains(await AssertWaitedAlikeAsync(Summing("t = t + Pair(a, Inner(i))") + Pair, null, "a = 100"), "| 7060 |");

    // a variable read beside a call in the same argument, set while the program waits in the call beside that argument: read after it. Twice(0) is the call
    // compiled code makes in the same body.
    [TestMethod]
    public async Task AVariableReadBesideACallInAnArgument_SetWhileTheCallBesideItWaits_IsWhatItWasSetTo()
        => StringAssert.Contains(await AssertWaitedAlikeAsync(
            Summing("t = t + Twice(0) : t = t + Pair(Twice(1) + a, Inner(i))") + Pair + Twice(), null, "a = 100"), "| 7120 |");

    // a variable read left of the call in the same argument, set while the program waits in that call: read after it.
    [TestMethod]
    [DataRow("4", DisplayName = "left of a literal")]
    [DataRow("Sqr(16)", DisplayName = "left of a function of the standard library")]
    public async Task AVariableReadLeftOfACallInAnArgument_SetWhileItWaits_IsWhatItWasSetTo(string right)
        => StringAssert.Contains(await AssertWaitedAlikeAsync(Summing($"t = t + Pair(a + Inner(i), {right})") + Pair, null, "a = 100"), "| 7612 |");

    // a member of an object of the standard library read before a call that changes it, the procedure edited while the program waits in that call: the
    // statement goes on with what was read. (0 + 1) * 10 + 1, 22 and 33, times 3.
    [TestMethod]
    public async Task AMemberOfACollectionReadBeforeACall_EditedAroundWhileItWaits_IsWhatItWasRead()
        => StringAssert.Contains(await AssertWaitedAlikeAsync(Counting("t * 2"), Counting("t * 3")), "| 198 |");

    private static string Counting(string returned) => Program(
        "Public Sub Main()",
        "    Stop",
        "    Debug.Print Outer(3)",
        "End Sub",
        "Private Function Outer(ByVal n As Long) As Long",
        "    Dim i As Long, t As Long, C As Collection",
        "    Set C = New Collection",
        "    For i = 1 To n",
        "        t = t + Twice(0)",
        "        t = t + Pair(C.Count + 1, Inner(C, i))",
        "    Next",
        $"    Outer = {returned}",
        "End Function",
        "Private Function Inner(ByVal C As Collection, ByVal x As Long) As Long",
        "    C.Add x",
        "    If x = 1 Then Stop",
        "    Inner = x",
        "End Function") + Pair + Twice();

    private static readonly string Pair = Program(
        "Private Function Pair(ByVal u As Long, ByVal w As Long) As Long",
        "    Pair = u * 10 + w",
        "End Function");

    // the procedure edited while the program waits in the call: the instruction it waits in is as it was, and what follows it is as it was edited.
    [TestMethod]
    public async Task ACallInsideAnExpression_EditedAroundWhileItWaits_GoesOnInTheEditedBody()
        => StringAssert.Contains(await AssertWaitedAlikeAsync(Summing(), Summing(after: "a = a * 3")), "| 73 |");

    // what a function or a member of the standard library gave left of a call that changes what it read (a Collection, the clock), when the interpreter is
    // handed the instruction after that call: AddTo returns a String in a Variant, which compiled code does not go on with. A Count read before the call
    // is a Long's: its product with a Long overflows (MS-VBAL §5.6.9.3), where one of a Variant would not.
    [TestMethod]
    [DataRow("x = Sum2(C.Count, AddTo(C))", "\"5\"", "| 2005 |", DisplayName = "a count given to a call")]
    [DataRow("x = C.Count * 1000 + AddTo(C)", "\"5\"", "| 2005 |", DisplayName = "a count as an operand")]
    [DataRow("x = Sum2(C(1), AddTo(C))", "\"5\"", "| 10005 |", DisplayName = "an item given to a call")]
    [DataRow("If C.Count < AddTo(C) Then x = 1 Else x = 2", "\"3\"", "| 1 |", DisplayName = "a count compared in a condition")]
    [DataRow("For i = C.Count To AddTo(C) : x = x + 1 : Next", "\"3\"", "| 2 |", DisplayName = "a count a For starts at")]
    [DataRow("x = Round(C(1)) * 1000 + AddTo(C)", "\"5\"", "| 10005 |", DisplayName = "a function of an item")]
    [DataRow("x = Sum2(Time * 24, Move(C))", "\"5\"", "| 1005 |", DisplayName = "the time of day")]
    [DataRow("x = C.Count * Same(AddTo(C))", "\"1500000000\"", "| 6 1 |", DisplayName = "a count whose product overflows")]
    public async Task WhatTheLibraryGaveBeforeACall_IsWhatTheStatementGoesOnWith(string statement, string returned, string printed)
    {
        var compiled = await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Private Calls As Long",
            "Public Sub Main()",
            "    Debug.Print Outer()",
            "End Sub",
            "Private Function Outer() As String",
            "    Dim C As Collection, x As Long, i As Long",
            "    Set C = New Collection",
            "    C.Add 10",
            "    C.Add 20",
            "    Time = #1:00:00 AM#",
            "    On Error Resume Next",
            $"    {statement}",
            "    If Err.Number = 0 Then Outer = x Else Outer = Err.Number & \" \" & Calls",
            "End Function",
            "Private Function AddTo(ByVal C As Collection) As Variant",
            "    Calls = Calls + 1",
            "    C.Add 9, , 1",
            $"    AddTo = {returned}",
            "End Function",
            "Private Function Move(ByVal C As Collection) As Variant",
            "    Time = #2:00:00 PM#",
            "    Move = AddTo(C)",
            "End Function",
            "Private Function Same(ByVal n As Long) As Long",
            "    Same = n",
            "End Function",
            "Private Function Sum2(ByVal a As Long, ByVal b As Long) As Long",
            "    Sum2 = a * 1000 + b",
            "End Function"), expected: printed);

        var body = compiled["Outer"].Body;
        Assert.IsNotNull(body, string.Join("; ", compiled["Outer"].Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsGreaterThan(0L, body.DirectCalls + body.IndirectCalls, "Outer made its call in compiled code");
        }
    }

    // a value computed left of a call from what that call changes (a Collection, a String), when AddTo returns a String in a Variant, which compiled code
    // does not go on with: the value is computed from what was read before the call. Bound early, C.Count is itself a call, made before AddTo, left to
    // right; bound late, each argument is evaluated whole, left to right (ArgumentOrder). ATexts is the first class that has Take, Values the one called.
    [TestMethod]
    [DataRow("r = Sum2(C.Count + 1, AddTo(C))", "| 3005 |", DisplayName = "a count and more, given to a call")]
    [DataRow("x = (C.Count + 1) * 1000 + AddTo(C) : r = x", "| 3005 |", DisplayName = "a count and more, as an operand")]
    [DataRow("T.TakeText C.Count + 1, AddTo(C) : r = T.Got", "| 3 5 |", DisplayName = "a count and more, given late bound to a String")]
    [DataRow("T.TakeText Len(s), AddTo(C) : r = T.Got", "| 2 5 |", DisplayName = "a length, given late bound to a String")]
    [DataRow("T.Take Len(s), AddTo(C) : r = T.Got", "| Long 2 5 |", DisplayName = "a length, given late bound to a Variant of another class")]
    public async Task AValueComputedBeforeACall_IsOfWhatWasReadBeforeIt(string statement, string printed)
        => await CompiledErrorHandlingTests.AssertAlikeAsync(Program(
            "Private s As String",
            "Public Sub Main()",
            "    Debug.Print Outer()",
            "End Sub",
            "Private Function Outer() As String",
            "    Dim C As Collection, T As Object, r As String, x As Long",
            "    Set C = New Collection",
            "    C.Add 10",
            "    C.Add 20",
            "    Set T = New Values",
            "    s = \"ab\"",
            $"    {statement}",
            "    Outer = r",
            "End Function",
            "Private Function AddTo(ByVal C As Collection) As Variant",
            "    C.Add 30",
            "    s = \"longer\"",
            "    AddTo = \"5\"",
            "End Function",
            "Private Function Sum2(ByVal a As Long, ByVal b As Long) As Long",
            "    Sum2 = a * 1000 + b",
            "End Function"),
            [
                ("ATexts", ModuleWorkspace.ClassModule("ATexts", "Option Explicit",
                    "Public Got As String",
                    "Public Sub Take(ByVal a As String, ByVal n As Long)",
                    "    Got = \"text\"",
                    "End Sub")),
                ("Values", ModuleWorkspace.ClassModule("Values", "Option Explicit",
                    "Public Got As String",
                    "Public Sub Take(ByVal a As Variant, ByVal n As Long)",
                    "    Got = TypeName(a) & \" \" & a & \" \" & n",
                    "End Sub",
                    "Public Sub TakeText(ByVal a As String, ByVal n As Long)",
                    "    Got = a & \" \" & n",
                    "End Sub")),
            ],
            expected: printed);

    // the same, of a call that waits while the procedure is edited after the instruction: compiled code hands the activation to the interpreter once it
    // returns.
    [TestMethod]
    [DataRow("s = TypeName(C(1)) & Inner(C)", "| Integer5! |", DisplayName = "the type of an item")]
    [DataRow("s = C.Count * 1000 + Inner(C)", "| 2005! |", DisplayName = "a count")]
    public async Task WhatTheLibraryGaveBeforeACallThatWaits_IsWhatTheStatementGoesOnWith(string statement, string printed)
        => StringAssert.Contains(await AssertWaitedAlikeAsync(Waiting(statement, "s"), Waiting(statement, "s & \"!\"")), printed);

    private static string Waiting(string statement, string returned) => Program(
        "Public Sub Main()",
        "    Stop",
        "    Debug.Print Outer()",
        "End Sub",
        "Private Function Outer() As String",
        "    Dim C As Collection, s As String",
        "    Set C = New Collection",
        "    C.Add 10",
        "    C.Add 20",
        $"    {statement}",
        $"    Outer = {returned}",
        "End Function",
        "Private Function Inner(ByVal C As Collection) As Long",
        "    C.Add \"a\", , 1",
        "    Stop",
        "    Inner = 5",
        "End Function");
}
