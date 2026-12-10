using RDCore.Runtime.Compiled;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Cli;

/// <summary>
/// A call compiled code makes directly is on the stack without a frame until something looks at the stack, which gives every activation on it its frame. One
/// given its frame while it runs returns as one that has none: with what it assigned to its result, letting go of what it holds as it returns, and the next
/// call made at its place of the stack is made in it, begun again.
/// </summary>
[TestClass]
public sealed class CompiledFramedReturnTests
{
    // the program run to its end with engine, a probe library given: what it did, the depths of the stack the probe saw, and how many activations compiled
    // code made of the procedure named.
    private static async Task<(string Observed, IReadOnlyList<int> Traced, long Made)> RunAsync(string program, VBExecutionEngine engine,
        IReadOnlyList<(string Name, string Source)> classes, string procedure)
    {
        var probe = new ProbeLibrary();
        (string Observed, IReadOnlyList<int> Traced, long Made) ran = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(classes, program, (provider, run, _) =>
        {
            ran = (CompiledDirectCallTests.Observed(run), probe.Traced,
                engine is VBExecutionEngine.Compiled ? CompiledDirectCallTests.BodyOf(provider, procedure).ActivationsMade : 0);
            return Task.CompletedTask;
        }, libraries: probe.Libraries, engine: engine);
        return ran;
    }

    // the program run both ways, the probe looking at the stack where it is called: the compiled run is the interpreted one, and how many activations compiled
    // code made of the procedure named.
    private static async Task<(string Observed, long Made)> AssertAlikeAsync(string program, string procedure, params (string Name, string Source)[] classes)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, classes, procedure);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, classes, procedure);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        Assert.IsNotEmpty(compiled.Traced, "the probe looked at the stack");
        return (compiled.Observed, compiled.Made);
    }

    private static string Program(params string[] lines) => CompiledDirectCallTests.Program(lines);

    // a recursion whose deepest level looks at the stack, which gives every level its frame, run twice: each level is made once, on the first descent, and the
    // second descent is made in the activations the first returned in, one at each place of the stack. The deepest level, whose call of the probe compiled
    // code hands to the interpreter, may be made again: it is the interpreter's.
    [TestMethod]
    public async Task ARecursionGivenItsFramesAtTheBottom_IsMadeOnce_ItsSecondDescentInTheFirstsActivations()
    {
        const int Depth = 50;
        var (_, made) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            $"    Descend {Depth}",
            $"    Descend {Depth}",
            "End Sub",
            "Private Sub Descend(ByVal Depth As Long)",
            "    If Depth > 1 Then",
            "        Descend Depth - 1",
            "    Else",
            "        Probe.Trace",
            "    End If",
            "End Sub"), "Descend");

        // under the random walk-back and the random failed reloads, a level handed to the interpreter is the interpreter's, and the next call is made again.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsGreaterThanOrEqualTo((long)Depth, made, "an activation a level");
            Assert.IsLessThanOrEqualTo(Depth + 1L, made, "the second descent made in the first's activations, the deepest level's aside");
        }
    }

    // the object each level holds is let go of as the level returns, deepest first, and its Class_Terminate runs then: on both descents.
    [TestMethod]
    public async Task ARecursionHoldingAnObjectAtEachLevel_LetsGoOfEachAsItsLevelReturns()
    {
        var (observed, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Descend 3",
            "    Descend 3",
            "End Sub",
            "Private Sub Descend(ByVal n As Long)",
            "    Dim h As Holder",
            "    Set h = New Holder",
            "    h.Id = n",
            "    If n > 1 Then",
            "        Descend n - 1",
            "    Else",
            "        Probe.Trace",
            "    End If",
            "    Debug.Print \"back \" & n",
            "End Sub"), "Descend", ("Holder", ModuleWorkspace.ClassModule("Holder",
            "Public Id As Long",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"T\" & Id",
            "End Sub")));

        StringAssert.Contains(observed, "back 1 ; T1 ; back 2 ; T2 ; back 3 ; T3 ; back 1 ; T1 ; back 2 ; T2 ; back 3 ; T3");
    }

    // the object a level holds is let go of as the level returns, and its Class_Terminate calls the recursive function, while the caller has the level's result
    // still to read: each caller reads what the level it called assigned.
    [TestMethod]
    public async Task AFunctionsResult_IsWhatItAssigned_WhenATerminateCallsTheFunctionAsItReturns()
    {
        var (observed, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Tagged(3)",
            "    Debug.Print Tagged(3)",
            "End Sub",
            "Public Function Tagged(ByVal n As Long) As Long",
            "    Dim h As Caller",
            "    If n > 0 Then",
            "        Set h = New Caller",
            "        h.Id = n",
            "        Tagged = Tagged(n - 1) * 10 + n",
            "    Else",
            "        Probe.Trace",
            "    End If",
            "End Function"), "Tagged", ("Caller", ModuleWorkspace.ClassModule("Caller",
            "Public Id As Long",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"T\" & Id & \" \" & Tagged(0)",
            "End Sub")));

        StringAssert.Contains(observed, "T1 0 ; T2 0 ; T3 0 ; 123 ; T1 0 ; T2 0 ; T3 0 ; 123");
    }

    // what a function returns is read by its caller after the function's activation is off the stack: a recursive function given its frames at its deepest
    // level returns what each level assigned, a String's and a Long's alike, on both descents.
    [TestMethod]
    public async Task ARecursiveFunctionGivenItsFrames_ReturnsWhatEachLevelAssigned()
    {
        var (observed, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Words(4)",
            "    Debug.Print Words(4)",
            "    Debug.Print Total(4)",
            "    Debug.Print Total(4)",
            "End Sub",
            "Private Function Words(ByVal n As Long) As String",
            "    If n > 0 Then",
            "        Words = Words(n - 1) & n & \" \"",
            "    Else",
            "        Probe.Trace",
            "        Words = \"\"",
            "    End If",
            "End Function",
            "Private Function Total(ByVal n As Long) As Long",
            "    If n > 0 Then",
            "        Total = Total(n - 1) + n",
            "    Else",
            "        Probe.Trace",
            "    End If",
            "End Function"), "Total");

        StringAssert.Contains(observed, "| 1 2 3 4 ; 1 2 3 4 ; 10 ; 10 |");
    }

    // an error raised at the deepest level is handled where a handler is set, three levels up; a level that set its handler and returned is begun again for
    // the next call at its place with none, so the next error goes up to the caller's handler.
    [TestMethod]
    public async Task AnErrorAtTheBottomOfARecursion_IsHandledWhereAHandlerIsSet_AndOnlyThere()
    {
        var (observed, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    On Error GoTo Failed",
            "    Descend 5, 3, True",
            "    Descend 5, 3, False",
            "    Descend 5, 0, True",
            "    Exit Sub",
            "Failed:",
            "    Debug.Print \"main \" & Err.Number",
            "End Sub",
            "Private Sub Descend(ByVal n As Long, ByVal handleAt As Long, ByVal fails As Boolean)",
            "    If n = handleAt Then On Error GoTo Handled",
            "    If n > 1 Then",
            "        Descend n - 1, handleAt, fails",
            "    Else",
            "        Probe.Trace",
            "        If fails Then Err.Raise 5",
            "    End If",
            "    Debug.Print \"back \" & n",
            "    Exit Sub",
            "Handled:",
            "    Debug.Print \"handled at \" & n & \" \" & Err.Number",
            "End Sub"), "Descend");

        StringAssert.Contains(observed, "| handled at 3 5 ; back 4 ; back 5 ; back 1 ; back 2 ; back 3 ; back 4 ; back 5 ; main 5 |");
    }

    // a For loop and a With block open around the recursive call at each level go on where they were once the call returns, on both descents.
    [TestMethod]
    public async Task ALoopAndAWithBlockOpenAroundARecursiveCall_GoOnAfterIt()
    {
        var (observed, _) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Descend 2",
            "    Descend 2",
            "End Sub",
            "Private Sub Descend(ByVal n As Long)",
            "    Dim i As Long",
            "    For i = 1 To 2",
            "        With New Box",
            "            .Value = n * 10 + i",
            "            If n > 1 Then",
            "                Descend n - 1",
            "            Else",
            "                Probe.Trace",
            "            End If",
            "            Debug.Print .Value",
            "        End With",
            "    Next",
            "End Sub"), "Descend", ("Box", ModuleWorkspace.ClassModule("Box", "Public Value As Long")));

        StringAssert.Contains(observed, "| 11 ; 12 ; 21 ; 11 ; 12 ; 22 ; 11 ; 12 ; 21 ; 11 ; 12 ; 22 |");
    }
}
