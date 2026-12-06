using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A function that returns a <c>String</c> of variable length, called by compiled code (MS-VBAL §5.3.1): its result variable is held by its activation
/// while it has no frame, so the function is called directly, through its typed entry, with no frame made; one made later (a walk-back) is given the text
/// the result holds. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledTextResultTests
{
    private static readonly (string Name, string Source)[] Shapes =
    [
        ("Shape", ModuleWorkspace.ClassModule("Shape", "Option Explicit",
            "Public Count As Long",
            "Public Property Get Name() As String",
            "    Count = Count + 1",
            "    Name = \"shape\" & Count",
            "End Property")),
    ];

    // the program run to its end with engine: what it did, and the bodies compiled for it, by name.
    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled)> RunAsync(string program, VBExecutionEngine engine,
        IReadOnlyList<(string Name, string Source)> classes)
    {
        (string, IReadOnlyDictionary<string, CompilationResult>) made = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(classes, program, (provider, run, _) =>
        {
            made = (Observed(run), CompiledExecutionTests.ByName(provider));
            return Task.CompletedTask;
        }, engine: engine);
        return made;
    }

    // the program run both ways: the compiled run is the interpreted one.
    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled)> AssertAlikeAsync(string program,
        IReadOnlyList<(string Name, string Source)>? classes = null)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter, classes ?? []);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled, classes ?? []);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        return compiled;
    }

    private static CompiledBody Body(IReadOnlyDictionary<string, CompilationResult> compiled, string name)
    {
        Assert.IsTrue(compiled.TryGetValue(name, out var result), $"{name} was not called");
        return result.Body
            ?? throw new AssertFailedException($"{name}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
    }

    [TestMethod]
    public async Task AStringFunctionCompiledCodeCalls_IsCalledDirectly_AndReturnsItsText()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim I As Long, T As String",
            "    For I = 1 To 5",
            "        T = Label(I)",
            "        Go = Go & T & \",\"",
            "    Next",
            "    T = Grown(3)",
            "    Go = Go & T",
            "    T = Unassigned()",
            "    Go = Go & \"|\" & T & \"|\" & Len(T)",
            "End Function",
            "Private Function Label(ByVal N As Long) As String",
            "    Label = \"n\" & N",
            "End Function",
            "Private Function Grown(ByVal N As Long) As String",
            "    Dim I As Long",
            "    For I = 1 To N",
            "        Grown = Grown & \"x\"",
            "    Next",
            "End Function",
            "Private Function Unassigned() As String",
            "End Function"));

        StringAssert.Contains(observed, "| n1,n2,n3,n4,n5,xxx||0 |");

        // under the random walk-back any activation may be handed to the interpreter, which makes frames and the calls after.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var go = Body(compiled, "Go");
            Assert.AreEqual((7L, 0L), (go.DirectCalls, go.IndirectCalls), "Go's calls made directly, and through the invoker");
            foreach (var callee in new[] { "Label", "Grown", "Unassigned" })
            {
                Assert.AreEqual(0L, Body(compiled, callee).FramesMade, $"{callee} runs with no frame");
            }
        }
    }

    [TestMethod]
    public async Task APropertyGetOfAMemberThatReturnsAString_IsEnteredDirectly_AndReturnsItsText()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim I As Long, T As String, Sh As Shape",
            "    Set Sh = New Shape",
            "    For I = 1 To 3",
            "        T = Sh.Name",
            "        Go = Go & T & \";\"",
            "    Next",
            "End Function"), Shapes);

        StringAssert.Contains(observed, "| shape1;shape2;shape3; |");

        // under the random walk-back any activation may be handed to the interpreter, which makes frames and the calls after.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var go = Body(compiled, "Go");
            Assert.AreEqual((3L, 0L), (go.DirectCalls, go.IndirectCalls), "Go's calls of Name made directly, and through a binding");
            Assert.IsTrue(Body(compiled, "Name").EntersWithoutFrame, "Name is entered with no frame");
            Assert.AreEqual(0L, Body(compiled, "Name").FramesMade, "Name runs with no frame");
        }
    }

    // the interpreter given the activation after its result was assigned (an error it handles) reads the text compiled code assigned, in the frame made for
    // it then.
    [TestMethod]
    public async Task AStringFunctionHandedToTheInterpreter_AfterItsResultWasAssigned_ReturnsTheText()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim I As Long, T As String",
            "    For I = 1 To 3",
            "        T = Tagged(I)",
            "        Go = Go & T & \";\"",
            "    Next",
            "End Function",
            "Private Function Tagged(ByVal N As Long) As String",
            "    On Error Resume Next",
            "    Tagged = \"t\" & N",
            "    Err.Raise 5",
            "    Tagged = Tagged & \"!\"",
            "End Function"));

        StringAssert.Contains(observed, "| t1!;t2!;t3!; |");
        // under the random walk-back any activation may be handed to the interpreter, which makes frames and the calls after.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual((3L, 0L), (Body(compiled, "Go").DirectCalls, Body(compiled, "Go").IndirectCalls), "Go's calls of Tagged made directly");
            Assert.AreEqual(3L, Body(compiled, "Tagged").FramesMade, "each activation of Tagged is given its frame at its error, its result assigned");
        }
    }
}
