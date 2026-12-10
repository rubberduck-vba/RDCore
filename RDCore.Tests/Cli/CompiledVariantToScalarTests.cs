using RDCore.Runtime.Compiled;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A function that returns a <c>Variant</c>, whose result a statement of compiled code assigns to a variable of a scalar type or to the scalar result of its
/// own function: what it returns is let-coerced to the type of the target (MS-VBAL §5.4.3.8, §5.5.1.2), as the interpreter coerces it, and an error of the
/// coercion (Overflow, Type mismatch, Invalid use of Null) is the one the interpreter raises, the function called once. A program runs the same either way.
/// </summary>
[TestClass]
public sealed class CompiledVariantToScalarTests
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

    // each value is let-coerced to the type of its target: a Double rounded to even into a Long and an Integer, a Long into a Double, a String of digits
    // into a Long, Empty into 0; and so is what a member returns, and what the function assigns its own result.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task WhatAVariantFunctionReturns_AssignedToAScalar_IsLetCoercedToItsType()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Private Calls As Long",
            "Public Sub Main()",
            "    Debug.Print Go() & \"|\" & Own(5) & \"|\" & Calls",
            "End Sub",
            "Private Function Go() As String",
            "    Dim I As Long, L As Long, N As Integer, D As Double, Sh As Shape",
            "    Set Sh = New Shape",
            "    For I = 1 To 3",
            "        L = Boxed(I)",
            "        Go = Go & L & \",\"",
            "    Next",
            "    N = Boxed(5)",
            "    D = Boxed(1)",
            "    L = Digits()",
            "    Go = Go & N & \",\" & D & \",\" & L & \",\"",
            "    L = Unassigned()",
            "    Go = Go & L & \",\"",
            "    For I = 1 To 3",
            "        L = Sh.Tag",
            "        Go = Go & L & \",\"",
            "    Next",
            "End Function",
            "Private Function Own(ByVal N As Long) As Long",
            "    Own = Boxed(N)",
            "End Function",
            "Private Function Boxed(ByVal N As Long) As Variant",
            "    Calls = Calls + 1",
            "    If N = 1 Then",
            "        Boxed = N",
            "    Else",
            "        Boxed = N - 0.5",
            "    End If",
            "End Function",
            "Private Function Digits() As Variant",
            "    Calls = Calls + 1",
            "    Digits = 0",
            "    Digits = \"12\"",
            "End Function",
            "Private Function Unassigned() As Variant",
            "    Calls = Calls + 1",
            "End Function"));

        StringAssert.Contains(observed, "| 1,2,2,4,1,12,0,2,3,4,|4|8 |");

        // under the random walk-back any activation may be handed to the interpreter, which makes the calls after.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var go = Body(compiled, "Go");
            Assert.AreEqual((10L, 0L), (go.DirectCalls, go.IndirectCalls), "Go's calls made directly, and through the invoker");
            Assert.AreEqual((1L, 0L), (Body(compiled, "Own").DirectCalls, Body(compiled, "Own").IndirectCalls), "Own's call made directly");
        }
    }

    // a value the target's type cannot hold raises the interpreter's error, which the procedure's handler is given, the target left as it was, and the
    // function called once for each statement.
    [TestMethod]
    public async Task WhatAVariantFunctionReturns_ThatTheScalarCannotHold_RaisesTheInterpretersError()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Private Calls As Long",
            "Public Sub Main()",
            "    Debug.Print Go() & \"|\" & Calls",
            "End Sub",
            "Private Function Go() As String",
            "    Dim L As Long, N As Integer",
            "    On Error GoTo Failed",
            "    L = 7",
            "    L = Big()",
            "    Go = Go & L & \",\"",
            "    L = Texty()",
            "    Go = Go & L & \",\"",
            "    L = Nil()",
            "    Go = Go & L & \",\"",
            "    N = Wide()",
            "    Go = Go & N",
            "    Exit Function",
            "Failed:",
            "    Go = Go & \"E\" & Err.Number & \",\"",
            "    Resume Next",
            "End Function",
            "Private Function Big() As Variant",
            "    Calls = Calls + 1",
            "    Big = 1E+10",
            "End Function",
            "Private Function Texty() As Variant",
            "    Calls = Calls + 1",
            "    Texty = 0",
            "    Texty = \"abc\"",
            "End Function",
            "Private Function Nil() As Variant",
            "    Calls = Calls + 1",
            "    Nil = 0",
            "    Nil = Null",
            "End Function",
            "Private Function Wide() As Variant",
            "    Calls = Calls + 1",
            "    Wide = 40000",
            "End Function"));

        StringAssert.Contains(observed, "| E6,7,E13,7,E94,7,E6,0|4 |");

        // under the random walk-back any activation may be handed to the interpreter, which makes the calls after.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var go = Body(compiled, "Go");
            Assert.AreEqual((4L, 0L), (go.DirectCalls, go.IndirectCalls), "Go's calls made directly, and through the invoker");
        }
    }

    // what a function that returns a Variant returns, given to the standard library: a payload, given as a Variant holding it; an object, held by the
    // statement until it ends, as the interpreter holds it.
    [TestMethod]
    public async Task WhatAVariantFunctionReturns_GivenToTheStandardLibrary_IsGivenAsTheInterpreterGivesIt()
    {
        var (observed, compiled) = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Go()",
            "End Sub",
            "Private Function Go() As String",
            "    Dim B As Boolean, N As Integer, E As Boolean, L As Long",
            "    B = IsEmpty(Boxed(2))",
            "    N = VarType(Boxed(3))",
            "    L = Len(Boxed(3))",
            "    E = IsObject(Made())",
            "    Debug.Print \"made\"",
            "    Go = B & \",\" & N & \",\" & L & \",\" & E",
            "End Function",
            "Private Function Boxed(ByVal N As Long) As Variant",
            "    Boxed = N - 0.5",
            "End Function",
            "Private Function Made() As Variant",
            "    Set Made = New Probe",
            "End Function"));

        StringAssert.Contains(observed, "| probe terminated ; made ; False,5,3,True |");

        // under the random walk-back any activation may be handed to the interpreter, which makes the calls after.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            var go = Body(compiled, "Go");
            Assert.AreEqual(4L, go.DirectCalls + go.IndirectCalls, "Go's calls are compiled code's to make");
        }
    }
}
