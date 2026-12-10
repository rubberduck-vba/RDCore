using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A function compiled code calls directly, whose statement assigns what it returns to a Variant of the activation (MS-VBAL §5.4.3.8): a value of a scalar
/// type the function holds with no frame is written into the Variant as a payload, of its own subtype (MS-VBAL §5.5.1.2.12); anything else (a String,
/// Null, Empty, a result held in a frame, a Variant that holds an object) is assigned as the interpreter assigns it. A program runs the same either way.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class CompiledReturnedPayloadTests
{
    private static readonly (string Name, string Source)[] Classes =
    [
        ("Shape", ModuleWorkspace.ClassModule("Shape", "Option Explicit",
            "Public Count As Long",
            "Public Property Get Tag() As Variant",
            "    Count = Count + 1",
            "    Tag = Count * 1.5",
            "End Property")),
        ("Probe", ModuleWorkspace.ClassModule("Probe", "Option Explicit",
            "Private Sub Class_Terminate()",
            "    Debug.Print \"probe terminated\"",
            "End Sub")),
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

    // a function of the Variant type, of a scalar type, and a member that returns a Variant: each value is written into V of the subtype the function
    // returned it as.
    [TestMethod]
    public async Task AScalarValueACallReturns_AssignedToAVariant_IsWrittenAsAPayloadOfItsSubtype()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim I As Long, V As Variant, Sh As Shape",
            "    Set Sh = New Shape",
            "    For I = 1 To 2",
            "        V = Boxed(I)",
            "        Go = Go & TypeName(V) & \"=\" & V & \",\"",
            "    Next",
            "    V = Small(3)",
            "    Go = Go & TypeName(V) & \"=\" & V & \",\"",
            "    V = Half(3)",
            "    Go = Go & TypeName(V) & \"=\" & V & \",\"",
            "    V = Money(3)",
            "    Go = Go & TypeName(V) & \"=\" & V & \",\"",
            "    V = Flag(3)",
            "    Go = Go & TypeName(V) & \"=\" & V & \",\"",
            "    V = Sh.Tag",
            "    Go = Go & TypeName(V) & \"=\" & V",
            "End Function",
            "Private Function Boxed(ByVal N As Long) As Variant",
            "    If N = 1 Then",
            "        Boxed = N",
            "    Else",
            "        Boxed = N / 4",
            "    End If",
            "End Function",
            "Private Function Small(ByVal N As Long) As Integer",
            "    Small = N * 2",
            "End Function",
            "Private Function Half(ByVal N As Long) As Single",
            "    Half = N / 2",
            "End Function",
            "Private Function Money(ByVal N As Long) As Currency",
            "    Money = N / 8",
            "End Function",
            "Private Function Flag(ByVal N As Long) As Boolean",
            "    Flag = N > 2",
            "End Function"));

        StringAssert.Contains(observed, "| Long=1,Double=0.5,Integer=6,Single=1.5,Currency=0.375,Boolean=True,Double=1.5 |");

        // under the random walk-back any activation may be handed to the interpreter, which makes frames and assigns what calls return.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var go = Body(compiled, "Go");
            Assert.AreEqual((7L, 0L), (go.DirectCalls, go.IndirectCalls), "Go's calls made directly, and through the invoker");
            Assert.AreEqual(7L, go.PayloadsWritten, "each value Go's calls returned is written into V");
        }
    }

    // what the function returns is not a value of a scalar type held with no frame, or V holds an object: the interpreter assigns it, and lets go of the
    // object V held. Only the last value is written.
    [TestMethod]
    public async Task WhatACallReturns_ThatIsNotAPayloadOrIsAssignedOverAnObject_IsAssignedAsTheInterpreterAssignsIt()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim V As Variant",
            "    Set V = New Probe",
            "    V = Boxed(1)",
            "    Go = TypeName(V) & \"=\" & V & \",\"",
            "    V = Texty(2)",
            "    Go = Go & TypeName(V) & \"=\" & V & \",\"",
            "    V = Nil()",
            "    Go = Go & TypeName(V) & \",\"",
            "    V = Unassigned()",
            "    Go = Go & TypeName(V) & \",\"",
            "    V = Tagged(3)",
            "    Go = Go & TypeName(V) & \"=\" & V & \",\"",
            "    V = Boxed(4)",
            "    Go = Go & TypeName(V) & \"=\" & V",
            "End Function",
            "Private Function Boxed(ByVal N As Long) As Variant",
            "    Boxed = N",
            "End Function",
            "Private Function Texty(ByVal N As Long) As Variant",
            "    Texty = N",
            "    Texty = \"t\" & N",
            "End Function",
            "Private Function Nil() As Variant",
            "    Nil = 1",
            "    Nil = Null",
            "End Function",
            "Private Function Unassigned() As Variant",
            "End Function",
            "Private Function Tagged(ByVal N As Long) As Variant",
            "    On Error Resume Next",
            "    Tagged = N * 10",
            "    Err.Raise 5",
            "    Tagged = Tagged + 1",
            "End Function"));

        StringAssert.Contains(observed, "| probe terminated ; Long=1,String=t2,Null,Empty,Long=31,Long=4 |");

        // under the random walk-back any activation may be handed to the interpreter, which makes frames and assigns what calls return.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var go = Body(compiled, "Go");
            Assert.AreEqual((6L, 0L), (go.DirectCalls, go.IndirectCalls), "Go's calls made directly, and through the invoker");
            Assert.AreEqual(1L, Body(compiled, "Tagged").FramesMade, "Tagged is given its frame at its error, its result assigned");
            Assert.AreEqual(1L, go.PayloadsWritten, "only the last value Go's calls returned is written into V");
        }
    }
}
