using RDCore.Runtime.Compiled;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A field of a fixed-width type of an element of an array of records, compiled, is read and written in the array's block while the element has no cell
/// (<see cref="VBArrayValue.TryGetRecordField"/>), as a variable is (MS-VBAL §2.1, §5.4.3.8): no cell is made of the element. Once something is given the
/// element or its field (a <c>ByRef</c> parameter, the interpreter), its cell holds it, and copying, letting, resetting and preserving the array keep what was
/// written in place. A program runs the same either way.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.6.13 Index Expressions")]
public sealed class CompiledRecordElementInPlaceTests
{
    private const string Declarations = """
        Option Explicit
        Private Type TPoint
            X As Long
            Y As Double
        End Type
        Private Type TLine
            N As Long
            Small As Integer
            Flag As Boolean
            Price As Currency
            When As Date
            Total As Double
            At As TPoint
            Text As String
        End Type
        Private Lines() As TLine
        """;

    // every field of a fixed-width type written and read in each element, in a procedure that makes no cell of an element: the module's array has none.
    [TestMethod]
    public async Task TheFieldsOfAnElement_AreReadAndWrittenInTheArray_WithNoCellMadeOfTheElement()
    {
        var program = Program(
            Declarations,
            "Public Sub Main()",
            "    ReDim Lines(1 To 3)",
            "    Debug.Print Fill()",
            "End Sub",
            "Private Function Fill() As Double",
            "    Dim I As Long, T As Double",
            "    For I = 1 To 3",
            "        Lines(I).N = I",
            "        Lines(I).Small = I * 2",
            "        Lines(I).Flag = I = 2",
            "        Lines(I).Price = I / 4",
            "        Lines(I).When = I + 0.5",
            "        Lines(I).Total = Lines(I).N * Lines(I).Price",
            "        Lines(I).At.X = Lines(I).Small + 1",
            "        Lines(I).At.Y = Lines(I).When * 2",
            "    Next",
            "    For I = 1 To 3",
            "        If Lines(I).Flag Then T = T + 1000",
            "        If Lines(I).When > 2 Then T = T + 100",
            "        T = T + Lines(I).N + Lines(I).Small + Lines(I).Price + Lines(I).Total + Lines(I).At.X + Lines(I).At.Y",
            "    Next",
            "    Fill = T",
            "End Function");

        var interpreted = await RunAsync(program, VBExecutionEngine.Interpreter);
        var compiled = await RunAsync(program, VBExecutionEngine.Compiled);

        Assert.AreEqual(interpreted.Observed, compiled.Observed);
        StringAssert.Contains(compiled.Observed, "| 1253 |");

        // what compiled code did is to be seen only where values are unboxed: the program's values above hold either way.
        CompiledExecutionTests.RequirePayloads();
        if (CompiledExecution.HandsOverAtRandom)
        {
            return;
        }

        var body = compiled.Compiled["Fill"].Body;
        Assert.IsNotNull(body, "Fill is compiled");
        Assert.AreEqual((0L, 0L), (body.Recoveries, body.WalkBacks), "Fill ran in compiled code: its recoveries and walk-backs; stepped: "
            + string.Join("; ", compiled.Compiled["Fill"].Stepped.Select(reason => $"{reason.Kind} {reason.Detail} {reason.Location}")));
        Assert.AreEqual(string.Empty, string.Join(", ", compiled.Made), "a cell was made of an element whose fields compiled code read and wrote");
    }

    // a field written in place, then given by reference, read and written while the parameter holds it, and the elements copied, let, erased and preserved:
    // twice, the second pass on the module's arrays as the first left them.
    [TestMethod]
    public async Task AFieldWrittenInPlace_IsTheOneACellOfTheElementReads_AndTheArrayKeepsIt()
        => await AssertAlikeAsync(Program(
            Declarations,
            "Private Fixed(1 To 3) As TLine",
            "Public Sub Main()",
            "    Dim Pass As Long",
            "    For Pass = 1 To 2",
            "        Debug.Print Work(Pass)",
            "    Next",
            "End Sub",
            "Private Sub Bump(ByRef N As Long)",
            "    N = N + 10",
            "    Lines(2).N = Lines(2).N + 100",
            "    Debug.Print N;",
            "End Sub",
            "Private Sub Take(ByRef L As TLine)",
            "    L.Total = L.Total + 0.5",
            "End Sub",
            "Private Function Work(ByVal Pass As Long) As String",
            "    Dim I As Long, Copy() As TLine",
            "    ReDim Lines(1 To 3)",
            "    For I = 1 To 3",
            "        Lines(I).N = I * Pass",
            "        Lines(I).Total = I / 2",
            "        Fixed(I).N = Fixed(I).N + I",
            "    Next",
            "    Bump Lines(2).N",
            "    Take Lines(3)",
            "    Lines(3).Total = Lines(3).Total * 2",
            "    Copy = Lines",
            "    Lines(1).N = 50",
            "    Work = Lines(1).N & \",\" & Lines(2).N & \",\" & Lines(3).Total & \",\" & Copy(1).N & \",\" & Copy(2).N & \",\" & Copy(3).Total",
            "    ReDim Preserve Lines(1 To 4)",
            "    Lines(4).N = Lines(1).N + Lines(2).N",
            "    Work = Work & \"|\" & Lines(4).N & \",\" & Fixed(3).N",
            "    Lines = Copy",
            "    Work = Work & \"|\" & Lines(1).N & \",\" & UBound(Lines)",
            "    Erase Fixed",
            "    Work = Work & \"|\" & Fixed(3).N",
            "End Function"),
            expected: "| 112 50,112,4,1,112,4|162,3|1,3|0 ; 114 50,114,4,2,114,4|164,3|2,3|0 |");

    // the program run to its end with engine: what it did, what was compiled, and the flat indices of the elements of Lines that have a cell.
    private static async Task<(string Observed, IReadOnlyDictionary<string, CompilationResult> Compiled, int[] Made)> RunAsync(string program,
        VBExecutionEngine engine)
    {
        (string, IReadOnlyDictionary<string, CompilationResult>, int[]) made = default;
        using var running = CompiledExecution.Running(engine);
        await ModuleWorkspace.InspectAsync([], program, (provider, run, _) =>
        {
            var symbols = provider.Session.Symbols;
            Assert.IsTrue(symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            Assert.IsTrue(symbols.TryResolveValue("Lines", module!, out var symbol));
            var array = ArrayOperations.KnownArray(symbols.Resolver.GetValue(symbol!));
            Assert.IsNotNull(array, "Lines holds an array");
            made = (Observed(run), CompiledExecutionTests.ByName(provider), [.. array.MadeCells.Select(cell => cell.FlatIndex)]);
            return Task.CompletedTask;
        }, engine: engine);
        return made;
    }
}
