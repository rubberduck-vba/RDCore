using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A function that returns a <c>Variant</c>, called by compiled code (MS-VBAL §5.3.1): while its result variable holds a value of a scalar type, of its
/// own subtype, the activation holds it with no frame, so the function is called directly, through its typed entry; <c>Empty</c> before it is first
/// assigned. One made later (a walk-back) is given what the result holds, and anything else assigned is the interpreter's, in that frame. A program runs
/// the same either way.
/// </summary>
[TestClass]
public sealed class CompiledHeldVariantResultTests
{
    private static readonly (string Name, string Source)[] Shapes =
    [
        ("Shape", ModuleWorkspace.ClassModule("Shape", "Option Explicit",
            "Public Count As Long",
            "Public Property Get Tag() As Variant",
            "    Count = Count + 1",
            "    Tag = Count * 1.5",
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

    // each callee returns a value of a scalar type of its own subtype, or Empty when it assigns none: what the caller is given is that Variant.
    [TestMethod]
    public async Task AVariantFunctionCompiledCodeCalls_IsCalledDirectly_AndReturnsItsPayloadOfItsSubtype()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim I As Long, V As Variant",
            "    For I = 1 To 3",
            "        V = Boxed(I)",
            "        Go = Go & TypeName(V) & \"=\" & V & \",\"",
            "    Next",
            "    V = Grown(4)",
            "    Go = Go & TypeName(V) & \"=\" & V & \",\"",
            "    V = Unassigned()",
            "    Go = Go & TypeName(V) & \"|\" & IsEmpty(V)",
            "End Function",
            "Private Function Boxed(ByVal N As Long) As Variant",
            "    If N = 1 Then",
            "        Boxed = N",
            "    ElseIf N = 2 Then",
            "        Boxed = N / 4",
            "    Else",
            "        Boxed = N > 2",
            "    End If",
            "End Function",
            "Private Function Grown(ByVal N As Long) As Variant",
            "    Dim I As Long",
            "    Grown = 0",
            "    For I = 1 To N",
            "        Grown = Grown + I",
            "    Next",
            "End Function",
            "Private Function Unassigned() As Variant",
            "End Function"));

        StringAssert.Contains(observed, "| Long=1,Double=0.5,Boolean=True,Long=10,Empty|True |");

        // under the random walk-back any activation may be handed to the interpreter, which makes frames and the calls after.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var go = Body(compiled, "Go");
            Assert.AreEqual((5L, 0L), (go.DirectCalls, go.IndirectCalls), "Go's calls made directly, and through the invoker");
            foreach (var callee in new[] { "Boxed", "Grown", "Unassigned" })
            {
                Assert.AreEqual(0L, Body(compiled, callee).FramesMade, $"{callee} runs with no frame");
            }
        }
    }

    [TestMethod]
    public async Task APropertyGetOfAMemberThatReturnsAVariant_IsEnteredDirectly_AndReturnsItsPayload()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim I As Long, V As Variant, Sh As Shape",
            "    Set Sh = New Shape",
            "    For I = 1 To 3",
            "        V = Sh.Tag",
            "        Go = Go & TypeName(V) & \"=\" & V & \";\"",
            "    Next",
            "End Function"), Shapes);

        StringAssert.Contains(observed, "| Double=1.5;Double=3;Double=4.5; |");

        // under the random walk-back any activation may be handed to the interpreter, which makes frames and the calls after.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var go = Body(compiled, "Go");
            Assert.AreEqual((3L, 0L), (go.DirectCalls, go.IndirectCalls), "Go's calls of Tag made directly, and through a binding");
            Assert.IsTrue(Body(compiled, "Tag").EntersWithoutFrame, "Tag is entered with no frame");
            Assert.AreEqual(0L, Body(compiled, "Tag").FramesMade, "Tag runs with no frame");
        }
    }

    // the interpreter given the activation after its result was assigned (an error it handles) reads the payload compiled code assigned, in the frame made for
    // it then; and a value of no scalar type assigned (a String, Null) is the interpreter's to assign, in a frame.
    [TestMethod]
    public async Task AVariantFunctionHandedToTheInterpreter_AfterItsResultWasAssigned_ReturnsThePayload()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim I As Long, V As Variant",
            "    For I = 1 To 3",
            "        V = Tagged(I)",
            "        Go = Go & TypeName(V) & \"=\" & V & \";\"",
            "    Next",
            "    V = Texty(2)",
            "    Go = Go & TypeName(V) & \"=\" & V & \";\"",
            "    V = Nil()",
            "    Go = Go & TypeName(V)",
            "End Function",
            "Private Function Tagged(ByVal N As Long) As Variant",
            "    On Error Resume Next",
            "    Tagged = N * 10",
            "    Err.Raise 5",
            "    Tagged = Tagged + 1",
            "End Function",
            "Private Function Texty(ByVal N As Long) As Variant",
            "    Texty = N",
            "    Texty = \"t\" & N",
            "End Function",
            "Private Function Nil() As Variant",
            "    Nil = 1",
            "    Nil = Null",
            "End Function"));

        StringAssert.Contains(observed, "| Long=11;Long=21;Long=31;String=t2;Null |");

        // under the random walk-back any activation may be handed to the interpreter, which makes frames and the calls after.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.AreEqual((5L, 0L), (Body(compiled, "Go").DirectCalls, Body(compiled, "Go").IndirectCalls), "Go's calls made directly");
            Assert.AreEqual(3L, Body(compiled, "Tagged").FramesMade, "each activation of Tagged is given its frame at its error, its result assigned");
        }
    }
}
