using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// An element of an array of <c>Variant</c>s compiled code let a number, a <c>Boolean</c> or a <c>Date</c>, which the array holds in place
/// (<see cref="VBArrayValue.TryWriteVariantAt"/>) until something is given the element itself: a <c>ByRef</c> parameter, or the interpreter. From there on
/// its cell holds it. A program runs the same whichever holds an element (MS-VBAL §5.4.3.8, §5.5.1.2.12).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.13 Index Expressions")]
public sealed class CompiledVariantElementInPlaceTests
{
    private static VBResizableArrayValue NewArray()
        => new([(0, 2)], VBVariantType.TypeInfo, elementCell: ElementCells.Of(VBVariantType.TypeInfo));

    private static IEnumerable<object[]> Payloads => Enum.GetValues<ScalarKind>().Select(kind => new object[] { kind });

    // read back as it was written, in place and then in the cell the element is given.
    [TestMethod]
    [DynamicData(nameof(Payloads))]
    public void AnElementLetAPayload_HoldsIt_InPlaceAndInItsCell(ScalarKind kind)
    {
        var payload = ScalarKinds.IsIntegral(kind) ? new ScalarPayload(ScalarKinds.TypeOf(kind), -1, 0) : new ScalarPayload(ScalarKinds.TypeOf(kind), 0, -1.5);
        if (kind is ScalarKind.Byte)
        {
            payload = payload with { Integral = 200 };
        }

        var array = NewArray();

        Assert.IsTrue(ArrayOperations.WriteHeld(array, 1, new VariantPayload(payload)));
        Assert.IsEmpty(array.MadeCells, "compiled code made a cell of the element");
        Assert.IsTrue(ArrayOperations.ReadHeld(array, 1, out var held));
        Assert.AreEqual(payload, held.Value);

        // the cell holds it as a Variant whichever way values are held: a Variant's cell where they are unboxed, the cell the array makes otherwise. An
        // element held in place is reached boxed too (AutomationMarshaller, a block of cells).
        var inCell = (VBRuntimeVariantValue)array.CellAt(1)!.Value;
        Assert.AreEqual(payload.Type, inCell.WrappedValue.TypeInfo);
        Assert.IsTrue(ScalarPayload.TryOf(payload.Type, inCell.WrappedValue.RuntimeValue, out var read));
        Assert.AreEqual(payload, read);

        // compiled code reads it back from the cell: it runs only where values are unboxed (CompiledExecutionTests.RequirePayloads).
        if (UnboxedEvaluation.IsEnabled)
        {
            Assert.IsTrue(ArrayOperations.ReadHeld(array, 1, out held));
            Assert.AreEqual(payload, held.Value);
        }
    }

    // a ByRef parameter given an element is the element, whoever writes it, and the elements beside it stay as they are.
    [TestMethod]
    public async Task AnElementGivenByReference_IsTheElement()
        => await AssertAlikeAsync(Program(
            "Private A() As Variant",
            "Public Sub Main()",
            "    ReDim A(1 To 3)",
            "    Work",
            "    Debug.Print A(1) & \",\" & A(2) & \",\" & A(3) & \",\" & TypeName(A(2))",
            "End Sub",
            "Private Sub Work()",
            "    Dim I As Long",
            "    For I = 1 To 3",
            "        A(I) = I",
            "    Next",
            "    Bump A(2)",
            "    For I = 1 To 3",
            "        A(I) = A(I) * 2",
            "    Next",
            "End Sub",
            "Private Sub Bump(ByRef Element As Variant)",
            "    Element = Element + 0.5",
            "    A(2) = A(2) * 10",
            "    Element = Element + 1",
            "End Sub"), expected: "| 2,52,6,Double |");

    // the array a Variant is assigned is a copy of its own, whichever way each element is held.
    [TestMethod]
    public async Task TheCopyAVariantHolds_IsItsOwn()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A(1 To 2, 0 To 1) As Variant, V As Variant, C As Long",
            "    For C = 0 To 1",
            "        A(1, C) = 10 + C",
            "        A(2, C) = \"t\" & C",
            "    Next",
            "    V = A",
            "    For C = 0 To 1",
            "        V(1, C) = V(1, C) * 2",
            "        A(1, C) = A(1, C) + 5",
            "        V(2, C) = C",
            "    Next",
            "    Debug.Print A(1, 0) & \",\" & A(1, 1) & \",\" & A(2, 0) & \",\" & A(2, 1) & \";\" & V(1, 0) & \",\" & V(1, 1) & \",\" & V(2, 0) & \",\" & V(2, 1)",
            "End Sub"), expected: "| 15,16,t0,t1;20,22,0,1 |");

    // an element that holds an object, a String or Null is written over, and an object counted out, as an assignment to a Variant does.
    [TestMethod]
    public async Task AnElement_ThatHoldsSomethingElse_IsAssignedANumber()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A(0 To 3) As Variant, I As Long, S As Double",
            "    Set A(0) = New Noisy",
            "    A(1) = \"text\"",
            "    A(2) = Null",
            "    For I = 0 To 3",
            "        A(I) = I + 1",
            "    Next",
            "    Debug.Print \"assigned\"",
            "    For I = 0 To 3",
            "        S = S + A(I)",
            "    Next",
            "    Debug.Print S",
            "End Sub"),
            classes: [("Noisy", ModuleWorkspace.ClassModule("Noisy", "Private Sub Class_Terminate()", "    Debug.Print \"gone\"", "End Sub"))],
            expected: "| gone ; assigned ; 10 |");

    // arithmetic on two whole numbers is done in the wider of their types, and a result past its range is the next type's (MS-VBAL §5.6.9.3); a division by
    // zero is error 11.
    [TestMethod]
    public async Task ArithmeticOnWholeNumbers_IsOfTheWiderType_AndWidensWhenItOverflows()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A(0 To 7) As Variant, I As Long, S As String",
            "    A(0) = CByte(200)",
            "    A(1) = 300",
            "    A(2) = 70000",
            "    A(3) = 5^",
            "    A(0) = A(0) + CByte(100)",
            "    A(4) = A(1) * 200",
            "    A(5) = A(2) * 70000",
            "    A(6) = A(1) - A(2)",
            "    A(7) = A(3) * A(1)",
            "    A(1) = A(2) \\ A(1)",
            "    A(2) = A(2) Mod 9",
            "    For I = 0 To 7",
            "        S = S & TypeName(A(I)) & A(I) & \",\"",
            "    Next",
            "    Debug.Print S",
            "    On Error Resume Next",
            "    A(2) = A(2) \\ 0",
            "    Debug.Print Err.Number & TypeName(A(2))",
            "End Sub"), expected: "| Integer300,Long233,Long7,LongLong5,Long60000,Double4900000000,Long-69700,LongLong1500, ; 11Long |");

    // a fraction on either side of an integer division or a Mod is rounded first (MS-VBAL §5.6.9.3.6), and the quotient of two whole numbers is a Double:
    // compiled code does each on what the two elements hold.
    [TestMethod]
    public async Task ArithmeticOnAFraction_OrThatGivesOne_IsDoneInCompiledCode()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A(0 To 7) As Variant",
            "    Work A",
            "    Debug.Print A(4) & \",\" & A(5) & \",\" & A(6) & \",\" & A(7)",
            "End Sub",
            "Private Sub Work(ByRef A() As Variant)",
            "    A(0) = 7.5",
            "    A(1) = 2",
            "    A(2) = 7",
            "    A(3) = 2.5",
            "    A(4) = A(0) \\ A(1)",
            "    A(5) = A(2) \\ A(3)",
            "    A(6) = A(2) / A(1)",
            "    A(7) = A(0) Mod A(2)",
            "End Sub"), "Work", recoveries: 0, expected: "| 4,3,3.5,1 |");

    // IsEmpty, IsNull, VarType and TypeName of an element held in place answer from its subtype (MS-VBAL §6.1.2.7.1.4, .7, .12, .13), in an array of
    // Variants and in the array a Variant holds, as a pass over a block of cells asks them (If Not IsEmpty(V(R, C)) Then ...): they make no cell of the
    // element, which the array would keep for as long as it lives. An Empty, Null or String element is read in its cell.
    [TestMethod]
    public async Task WhatAnElementHeldInPlaceIs_IsAnswered_WithNoCellMadeForIt()
    {
        CompiledExecutionTests.RequirePayloads();
        var program = Program(
            "Private Direct(1 To 12) As Variant",
            "Private Held As Variant",
            "Private Empties As Long, Nulls As Long, Subtypes As Long, Names As String",
            "Public Sub Main()",
            "    FillNumbers Direct",
            "    Direct(11) = Null",
            "    Direct(12) = \"t\"",
            "    Held = Direct",
            "    Names = Ask(Direct, Held)",
            "    Debug.Print Empties & \";\" & Nulls & \";\" & Subtypes & \";\" & Names",
            "End Sub",
            "Private Sub FillNumbers(ByRef D() As Variant)",
            "    D(1) = CByte(7)",
            "    D(2) = 300",
            "    D(3) = 70000",
            "    D(4) = 5^",
            "    D(5) = 1.5!",
            "    D(6) = 2.25",
            "    D(7) = 3.5@",
            "    D(8) = #1/2/2003#",
            "    D(9) = True",
            "End Sub",
            "Private Function Ask(ByRef D() As Variant, ByRef H As Variant) As String",
            "    Dim I As Long, E As Long, N As Long, T As Long, S As String",
            "    For I = 1 To 12",
            "        If IsEmpty(H(I)) Then E = E + I",
            "        If IsEmpty(D(I)) Then E = E + 100 * I",
            "        If IsNull(D(I)) Then N = N + I",
            "        If IsNull(H(I)) Then N = N + 100 * I",
            "        T = T + VarType(H(I)) * I + VarType(D(I)) * 1000 * I",
            "        S = S & TypeName(D(I)) & TypeName(H(I)) & \",\"",
            "    Next",
            "    Empties = E",
            "    Nulls = N",
            "    Subtypes = T",
            "    Ask = S",
            "End Function");

        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled);

        // the subtypes, 17 2 3 20 4 5 6 7 11 0 1 8, each times its subscript: 464.
        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        StringAssert.Contains(compiled.Observed, "| 1010;1111;464464;ByteByte,IntegerInteger,LongLong,LongLongLongLong,SingleSingle,DoubleDouble,"
            + "CurrencyCurrency,DateDate,BooleanBoolean,EmptyEmpty,NullNull,StringString, |");
        if (CompiledExecution.HandsOverAtRandom)
        {
            return;
        }

        foreach (var procedure in new[] { "FillNumbers", "Ask" })
        {
            var body = compiled.Compiled[procedure].Body;
            Assert.IsNotNull(body, $"{procedure} is compiled");
            Assert.AreEqual((0L, 0L), (body.Recoveries, body.WalkBacks), $"{procedure} ran in compiled code: its recoveries and walk-backs; stepped: "
                + string.Join("; ", compiled.Compiled[procedure].Stepped.Select(reason => $"{reason.Kind} {reason.Detail} {reason.Location}")));
        }

        foreach (var (name, made) in compiled.MadeCells)
        {
            Assert.IsFalse(made.Any(index => index < 9), $"{name}: a cell was made of a number held in place, at {string.Join(", ", made)}");
        }
    }

    // an element no number is held in place in is read in its cell, or by the standard library: an object, an array, Empty, of a block of two dimensions
    // a Variant holds; one outside its dimension is error 9.
    [TestMethod]
    public async Task WhatAnElementNotHeldInPlaceIs_IsAnsweredFromItsCell()
    {
        var compiled = await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Dim A(1 To 2, 0 To 2) As Variant",
            "    A(1, 0) = 1.5",
            "    Set A(2, 0) = New Thing",
            "    A(1, 1) = Array(1, 2)",
            "    A(2, 1) = Empty",
            "    A(1, 2) = \"t\"",
            "    Debug.Print Ask(A)",
            "End Sub",
            "Private Function Ask(ByVal V As Variant) As String",
            "    Dim R As Long, C As Long, S As String",
            "    On Error Resume Next",
            "    For C = 0 To 3",
            "        For R = 1 To 2",
            "            S = S & IsEmpty(V(R, C)) & IsNull(V(R, C)) & VarType(V(R, C)) & TypeName(V(R, C)) & \",\"",
            "            If Err.Number <> 0 Then S = S & \"E\" & Err.Number & \",\"",
            "            Err.Clear",
            "        Next",
            "    Next",
            "    Ask = S",
            "End Function"),
            classes: [("Thing", ModuleWorkspace.ClassModule("Thing", "Public Name As String"))],
            expected: "| FalseFalse5Double,FalseFalse9Thing,FalseFalse8204Variant(),TrueFalse0Empty,FalseFalse8String,TrueFalse0Empty,E9,E9, |");
        Assert.IsNotNull(compiled["Ask"].Body, "Ask is compiled");
    }

    // the program run to its end with engine: what it did, what was compiled, and the flat indices of the elements of Direct and of Held that have a cell.
    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled, (string Name, int[] Made)[] MadeCells)> RunAsync(
        string program, VBExecutionEngine engine)
    {
        (string, IReadOnlyDictionary<string, CompilationResult>, (string, int[])[]) made = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([], program, (provider, run, _) =>
        {
            var symbols = provider.Session.Symbols;
            Assert.IsTrue(symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            int[] MadeIn(string variable)
            {
                Assert.IsTrue(symbols.TryResolveValue(variable, module!, out var symbol));
                var handle = symbols.Resolver.GetValue(symbol!);
                var array = ArrayOperations.KnownArray(handle) ?? (handle.Value is VBRuntimeVariantValue { WrappedValue: VBArrayValue held } ? held : null);
                Assert.IsNotNull(array, $"{variable} holds an array");
                return [.. array.MadeCells.Select(cell => cell.FlatIndex)];
            }

            made = (Observed(run), CompiledExecutionTests.ByName(provider), new (string, int[])[] { ("Direct", MadeIn("Direct")), ("Held", MadeIn("Held")) });
            return Task.CompletedTask;
        }, engine: engine);
        return made;
    }
}
