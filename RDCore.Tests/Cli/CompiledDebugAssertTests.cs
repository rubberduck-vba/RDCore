using Microsoft.Extensions.Logging.Abstractions;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledModuleFieldTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// <c>Debug.Assert</c> in compiled code: a true condition goes on in compiled code, and a false one is the interpreter's statement, which waits there as
/// at a <c>Stop</c>. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledDebugAssertTests
{
    // a cap on a hang, not a budget: each wait is on the event itself.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    // conditions of a Long, a comparison, a comparison of what UBound returns, a conjunction and a Variant holding True, all true: nothing is stepped.
    [TestMethod]
    public async Task ATrueAssert_IsCompiled()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim B(63) As Byte",
            "    Debug.Print Summed(5, B); Summed(31, B)",
            "End Sub",
            "Private Function Summed(ByVal N As Long, B() As Byte) As Long",
            "    Dim I As Long, V As Variant",
            "    V = True",
            "    For I = 1 To 3",
            "        Debug.Assert N",
            "        Debug.Assert N <> 0",
            "        Debug.Assert UBound(B) + 1 >= 64",
            "        Debug.Assert N > 0 And I <= 3",
            "        Debug.Assert V",
            "        Summed = Summed + N * I",
            "    Next",
            "End Function"), [("Summed", 0)]);

    // the third pass's condition is false: the program stops there, as the interpreter's does. Only that pass is the interpreter's, and a statement the
    // program stops at is not a recovery (CompiledActivation.Recover), so none is counted.
    [TestMethod]
    public async Task AFalseAssert_StopsWhereTheInterpreterStops()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Counted(5)",
            "End Sub",
            "Private Function Counted(ByVal N As Long) As Long",
            "    Dim I As Long",
            "    For I = 1 To N",
            "        Debug.Print \"pass\"; I",
            "        Debug.Assert I <> 3",
            "        Counted = Counted + I",
            "    Next",
            "End Function"), [("Counted", 0)]);

    // a Variant holding a String that is not a number: compiled code does not evaluate it, and the interpreter raises 13 at the statement, which Resume Next
    // goes on after.
    [TestMethod]
    public async Task AnAssertOfAVariantThatIsNoBoolean_RaisesWhereTheInterpreterRaises()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Raised(\"abc\")",
            "End Sub",
            "Private Function Raised(ByVal S As String) As Long",
            "    Dim V As Variant",
            "    V = S",
            "    On Error Resume Next",
            "    Debug.Assert V",
            "    Raised = Err.Number",
            "End Function"), [("Raised", 1)]);

    private static Task<ExecuteResult> Resume(EnvironmentSessionProvider provider)
        => new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
            .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(Patience);

    // the program waits at a false Assert, which calls a function of the library, and goes on after it, resumed: the interpreter is given what compiled
    // code's call returned (ProcedureEmitter.Fail), the variables written before it are where they are, and a parameter passed by reference too.
    private static readonly string Drawn = Program(
        "Public Sub Main()",
        "    Dim D As Double",
        "    D = -2.5",
        "    Debug.Print Drawn(4, D)",
        "    Debug.Print D",
        "End Sub",
        "Private Function Drawn(ByVal N As Long, D As Double) As String",
        "    Dim I As Long, T As Long",
        "    For I = 1 To N",
        "        T = T + I",
        "        Debug.Assert Abs(D) < 0 Or I <> 2",
        "    Next",
        "    D = D + T",
        "    Drawn = T & \"|\" & D",
        "End Function");

    // the lines are counted from 0: the Assert is line 10.
    private const int AssertLine = 10;

    // what the run printed and the stop showed; and, compiled, what of Drawn's Assert line the interpreter runs alone, and why.
    private static async Task<(string Observed, string SteppedAtTheAssert)> StoppedAndResumedAsync(VBExecutionEngine engine)
    {
        (string, string) observed = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([], Drawn, async (provider, stopped, _) =>
        {
            Assert.AreEqual((ExecutionOutcome.Suspended, AssertLine), (stopped.Outcome, stopped.ErrorLine), stopped.ErrorMessage);
            var frame = provider.Execution.Stack().Frames[0];
            var locals = provider.Execution.Variables(frame.Id, DebugVariableScope.Locals, 0).Variables
                .ToDictionary(variable => variable.Name, variable => variable.Value);
            var done = await Resume(provider);
            Assert.AreEqual(ExecutionOutcome.Completed, done.Outcome, done.ErrorMessage);
            var stepped = CompiledExecutionTests.ByName(provider).TryGetValue("Drawn", out var result)
                ? string.Join("; ", result.Stepped.Where(reason => reason.Location?.Range.Start.Line == AssertLine)
                    .Select(reason => $"{reason.Kind} {reason.Detail}"))
                : "not compiled";
            observed = ($"{frame.Procedure} {locals["I"]} {locals["T"]} | {string.Join(" ; ", done.Output.Select(line => line.Trim()))}", stepped);
        }, debug: true, engine: engine);
        return observed;
    }

    [TestMethod]
    public async Task AFalseAssertWaitedAt_GoesOnAsTheInterpretersDoes()
    {
        CompiledExecutionTests.RequirePayloads();
        var (interpreted, _) = await StoppedAndResumedAsync(VBExecutionEngine.Interpreter);
        var (compiled, stepped) = await StoppedAndResumedAsync(VBExecutionEngine.Compiled);

        // the premise: the Assert is compiled code's, which calls Abs, and hands the interpreter what it returned when the condition is false.
        Assert.AreEqual(string.Empty, stepped, "what of the Assert's line the interpreter runs alone");
        StringAssert.StartsWith(interpreted, "Drawn 2 3 |");
        Assert.AreEqual(interpreted, compiled);
    }
}
