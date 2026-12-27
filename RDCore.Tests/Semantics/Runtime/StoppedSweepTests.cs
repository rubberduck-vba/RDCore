using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Semantics.Runtime;

/// <summary>
/// A sweep that is told to stop (<see cref="ModuleSweep"/>) makes no element of a fixed-size array a procedure declares: an element is made the first time
/// it is used, and an array of millions of elements is seconds and gigabytes, which a sweep nobody waits for any more does not spend.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §5.0.3 Semantic Analysis")]
public sealed class StoppedSweepTests
{
    private static string Program(string type, long length) => "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\n"
        + "Private Type TPoint\r\n    X As Long\r\n    Y As Long\r\nEnd Type\r\n"
        + $"Public Sub Main()\r\n    Dim b(1 To {length}) As {type}\r\nEnd Sub\r\n";

    // the sweep of Main, told to stop before it begins: whether it was complete, what it throws, if it throws, and the array its local b starts as in the
    // sweep's session.
    private static async Task<(bool Complete, Exception? Thrown, VBArrayValue Array)> SweepStoppedAsync(string type, long length = 1000)
    {
        var complete = true;
        Exception? thrown = null;
        VBArrayValue? array = null;
        await ModuleWorkspace.WithHostAsync([], Program(type, length), provider =>
        {
            Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Main", module!, out var main));

            var stopped = new CancellationToken(canceled: true);
            var analysis = RuntimeSessionComposer.ComposeForAnalysis(provider.Session);
            var pipeline = RuntimeExecutionPipeline.CreateForSweep(
                analysis, provider.Image, Substitute.For<IErrorDetailsRecorder>(), new RecordingAnalysisObserver(), stopped);

            try
            {
                complete = pipeline.Sweeper!.Sweep((VBTypeMemberSymbol)main!);
            }
            catch (Exception exception)
            {
                thrown = exception;
            }

            var b = ((VBProcedureMemberSymbol)main!).Locals.OfType<VBLocalVariableSymbol>().Single(local => local.Name == "b");
            array = Assert.IsInstanceOfType<VBArrayValue>(analysis.Symbols.Defaults!.DefaultValueOf(b));
            return Task.CompletedTask;
        });

        return (complete, thrown, array!);
    }

    // an element made once the sweep is told to stop throws (DeclaredVariableDefaults): a sweep that made every element of the array, or any, would throw.
    // It makes none, and stops before Main's first instruction.
    [TestMethod]
    [DataRow("Byte", DisplayName = "of a Byte, in a cell of its own")]
    [DataRow("Variant", DisplayName = "of a Variant, in a Variant's cell")]
    [DataRow("TPoint", DisplayName = "of a record")]
    [DataRow("String", DisplayName = "of a String")]
    public async Task ASweepThatIsStopped_MakesNoElementOfAnArray_AndStops(string type)
    {
        var (complete, thrown, _) = await SweepStoppedAsync(type);

        Assert.IsNull(thrown, "no element is made");
        Assert.IsFalse(complete, "the sweep stopped before it was complete");
    }

    // an array of the largest length costs nothing until its elements are used: the sweep makes none. The first element used of an array of cells then
    // asks the token whether to stop: the token says it is, so that one is not made either. An element held as bytes is made with nothing asked, and so is
    // a value that is boxed, in the cell the array makes of its default: the analysis stops at its next instruction.
    [TestMethod]
    [DataRow("Byte", false, DisplayName = "of a Byte, held as bytes")]
    [DataRow("Variant", true, DisplayName = "of a Variant, in a Variant's cell")]
    [DataRow("TPoint", true, DisplayName = "of a record")]
    public async Task AnArrayOfTheLargestLength_IsMadeNoElementOf_UntilOneIsUsed(string type, bool asks)
    {
        if (type is not "TPoint" && !UnboxedEvaluation.IsEnabled)
        {
            Assert.Inconclusive(
                "values are boxed (RDCORE_UNBOXED=0): an element is in the cell the array makes of its default value, made with nothing asked");
        }

        var most = type is "Byte" ? VBArrayValue.MaximumLengthOf(VBByteType.TypeInfo) : VBArrayValue.MaximumLength;
        var (_, thrown, array) = await SweepStoppedAsync(type, most);

        Assert.IsNull(thrown, $"{thrown}");
        Assert.AreEqual(most, array.Length);
        Assert.IsEmpty(array.MadeCells, "no element is made");
        Assert.AreEqual(!asks, array.ElementEncoding != RecordFieldEncoding.None, "the premise: an element made with nothing asked is held as bytes");
        if (asks)
        {
            Assert.ThrowsExactly<OperationCanceledException>(() => array.CellAt(0));
        }
        else
        {
            // an analysis lets go of the bytes of a large array: nothing is known of an element.
            Assert.IsFalse(Assert.IsInstanceOfType<IKnowledgeBinding>(array.CellAt(0)).IsKnown);
        }
    }

    // two arrays of 2,147,483,591 Bytes: an element is written at a subscript that is not known, and they are copied, erased, and dimensioned again. None of
    // it takes the memory of the elements, or the time of a look at each.
    [TestMethod]
    public async Task AnAnalysis_HoldsNoElementOfALargeArray()
    {
        const string program = "Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPrivate m(1 To 2147483591) As Byte\r\n"
            + "Public Sub Main()\r\n    Dim b(1 To 2147483591) As Byte, d() As Byte, v As Variant, i As Long\r\n    i = m(1)\r\n    b(i) = 1\r\n    m(i) = 1\r\n"
            + "    ReDim d(1 To 2147483591)\r\n    d(i) = 2\r\n    ReDim Preserve d(1 To 2147483590)\r\n    d = b\r\n    v = b\r\n    Erase b\r\nEnd Sub\r\n";
        var complete = false;
        var allocated = long.MaxValue;
        await ModuleWorkspace.WithHostAsync([], program, provider =>
        {
            Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
            Assert.IsTrue(provider.Session.Symbols.TryResolveValue("Main", module!, out var main));

            var start = GC.GetAllocatedBytesForCurrentThread();
            var pipeline = RuntimeExecutionPipeline.CreateForSweep(RuntimeSessionComposer.ComposeForAnalysis(provider.Session), provider.Image,
                Substitute.For<IErrorDetailsRecorder>(), new RecordingAnalysisObserver(), CancellationToken.None);
            complete = pipeline.Sweeper!.Sweep((VBTypeMemberSymbol)main!);
            allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            return Task.CompletedTask;
        });

        Assert.IsTrue(complete);
        Assert.IsLessThan(1L << 24, allocated);
    }
}
