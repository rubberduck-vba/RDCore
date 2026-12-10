using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A function compiled code calls directly, whose statement assigns what it returns to a <c>String</c> of the activation (MS-VBAL §5.4.3.8): the text of a
/// <c>String</c> function that holds it with no frame is written into the String's cell as it is, as a String's Let writes it; anything else (a result
/// held in a frame or never assigned, what a function of another type returns) is assigned as the interpreter assigns it. A program runs the same either way.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class CompiledReturnedTextTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Shape", ModuleWorkspace.ClassModule("Shape", "Option Explicit",
            "Public Count As Long",
            "Public Property Get Name() As String",
            "    Count = Count + 1",
            "    Name = \"s\" & Count",
            "End Property")),
    ];

    // the program run to its end with engine: what it did, and the bodies compiled for it, by name.
    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled)> RunAsync(string program, VBExecutionEngine engine)
    {
        (string, IReadOnlyDictionary<string, CompilationResult>) made = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync(Classes, program, (provider, run, _) =>
        {
            made = (Observed(run), CompiledExecutionTests.ByName(provider));
            return Task.CompletedTask;
        }, engine: engine);
        return made;
    }

    // the program run both ways: the compiled run is the interpreted one.
    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled)> AssertAlikeAsync(string program)
    {
        CompiledExecutionTests.RequirePayloads();
        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled);
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        return compiled;
    }

    private static CompiledBody Body(IReadOnlyDictionary<string, CompilationResult> compiled, string name)
    {
        Assert.IsTrue(compiled.TryGetValue(name, out var result), $"{name} was not called");
        return result.Body
            ?? throw new AssertFailedException($"{name}: {string.Join("; ", result.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}"))}");
    }

    // the text of a function, of a member, vbNullString, and the text a String that compiled code appends to is given between its appends: each is
    // written into the String it is assigned to.
    [TestMethod]
    public async Task TheTextAStringFunctionReturns_AssignedToAString_IsWrittenIntoIt()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim I As Long, T As String, S As String, Sh As Shape",
            "    Set Sh = New Shape",
            "    For I = 1 To 3",
            "        T = Joined(\"n\", I)",
            "        S = S & T & \",\"",
            "    Next",
            "    S = Joined(\"m\", 4)",
            "    S = S & \",\"",
            "    For I = 1 To 2",
            "        T = Sh.Name",
            "        S = S & T & \",\"",
            "    Next",
            "    T = Nul()",
            "    Go = S & Len(T) & \",\" & (StrPtr(T) = 0)",
            "End Function",
            "Private Function Joined(ByVal P As String, ByVal N As Long) As String",
            "    Joined = P & N",
            "End Function",
            "Private Function Nul() As String",
            "    Nul = vbNullString",
            "End Function"));

        StringAssert.Contains(observed, "| m4,s1,s2,0,True |");

        // under the random walk-back any activation may be handed to the interpreter, which makes frames and assigns what calls return.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var go = Body(compiled, "Go");
            Assert.AreEqual((7L, 0L), (go.DirectCalls, go.IndirectCalls), "Go's calls made directly, and through the invoker");
            Assert.AreEqual(7L, go.TextsWritten, "each text Go's calls returned is written into its String");
        }
    }

    // a String function whose result is in a frame (an error it handles) or was never assigned, and a function of another type: what each returns is
    // assigned as the interpreter assigns it, let-coerced to String. Only the last text is written.
    [TestMethod]
    public async Task WhatACallReturns_ThatIsNotTextHeldWithNoFrame_IsAssignedAsTheInterpreterAssignsIt()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim T As String",
            "    T = Tagged(3)",
            "    Go = T & \",\"",
            "    T = Unassigned()",
            "    Go = Go & Len(T) & \",\"",
            "    T = Boxed(3)",
            "    Go = Go & T & \",\"",
            "    T = Counted(4)",
            "    Go = Go & T & \",\"",
            "    T = Joined(\"k\", 5)",
            "    Go = Go & T",
            "End Function",
            "Private Function Tagged(ByVal N As Long) As String",
            "    On Error Resume Next",
            "    Tagged = \"t\" & N",
            "    Err.Raise 5",
            "    Tagged = Tagged & \"!\"",
            "End Function",
            "Private Function Unassigned() As String",
            "End Function",
            "Private Function Boxed(ByVal N As Long) As Variant",
            "    Boxed = N - 0.5",
            "End Function",
            "Private Function Counted(ByVal N As Long) As Long",
            "    Counted = N * 10",
            "End Function",
            "Private Function Joined(ByVal P As String, ByVal N As Long) As String",
            "    Joined = P & N",
            "End Function"));

        StringAssert.Contains(observed, "| t3!,0,2.5,40,k5 |");

        // under the random walk-back any activation may be handed to the interpreter, which makes frames and assigns what calls return.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var go = Body(compiled, "Go");
            Assert.AreEqual((5L, 0L), (go.DirectCalls, go.IndirectCalls), "Go's calls made directly, and through the invoker");
            Assert.AreEqual(1L, Body(compiled, "Tagged").FramesMade, "Tagged is given its frame at its error, its result assigned");
            Assert.AreEqual(1L, go.TextsWritten, "only the last text Go's calls returned is written into T");
        }
    }
}
