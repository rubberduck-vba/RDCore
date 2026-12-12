using RDCore.External.Protocol;
using RDCore.Runtime.Execution.External.Native;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// The data of an array an element of which is passed to a <c>Declare</c>d procedure (<strong>MS-VBAL §5.2.3.5</strong>), as it crosses to the function and
/// as what the function left in it comes back. These hold on any platform, where the calls that show it are made on Windows only.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class NativeRecordsTests
{
    private const int PointerWidth = 8;

    private static object NoObject(long handle) => throw new AssertFailedException("no object crosses");

    private static long NoHandle(object value) => throw new AssertFailedException("no object crosses");

    private static void NoWriteBySubscripts(int[] subscripts, VBTypedValue value)
        => Assert.Fail("an element held as bytes is written where the array holds it, not given to the caller to write");

    // what the function left in an array's data, as the external host tells it: no value of a field, and the memory of the run.
    private static ExternalValue LeftAsBytes(byte[] bytes) => ExternalValues.ToWire(Array.Empty<object?>(), NoHandle) with { Bytes = bytes };

    // an array of bytes crosses as its memory, copied out and let back where the array holds them: a 4 KB buffer crosses and comes back with no cell made
    // for an element, which the array would keep for as long as it lives.
    [TestMethod]
    public void TheElementsOfAnArrayOfBytes_CrossAndComeBack_WithNoCellMadeForAnElement()
    {
        var array = new VBFixedSizeArrayValue([(0, 4095)], VBByteType.TypeInfo);
        Assert.AreEqual(RecordFieldEncoding.Byte, array.ElementEncoding, "premise: an array of bytes holds them as bytes");
        for (var index = 0; index < array.Length; index++)
        {
            Assert.IsTrue(array.TryWriteElementAt(index, RecordFieldEncoding.Byte, index % 256, 0));
        }

        Assert.IsTrue(NativeRecords.TryDescribeElements(new VBArrayElementLocation(array, [2]), PointerWidth, NoWriteBySubscripts,
            out var record, out var offset, out var takeBack, out _));
        var crossed = record.Values.Bytes;
        Assert.IsNotNull(crossed);
        takeBack(LeftAsBytes([.. crossed.Select(value => (byte)(255 - value))]));

        Assert.AreEqual(2, offset, "the element given is 2 bytes into the data");
        Assert.AreEqual(4096, record.Size);
        Assert.IsTrue(Assert.ContainsSingle(record.Fields).AsBytes, "the elements are one run, which crosses as its memory");
        Assert.IsEmpty(Assert.IsInstanceOfType<object?[]>(ExternalValues.FromWire(record.Values, NoObject)), "no element crosses as a value");
        CollectionAssert.AreEqual(Enumerable.Range(0, 4096).Select(index => (byte)(index % 256)).ToArray(), crossed, "each element crosses as its byte");
        var back = Enumerable.Range(0, 4096).Select(index => array.TryReadElementAt(index, RecordFieldEncoding.Byte, out var integral, out _) ? integral : -1);
        CollectionAssert.AreEqual(Enumerable.Range(0, 4096).Select(index => 255L - (index % 256)).ToArray(), back.ToArray(),
            "each element holds what the function left in it");
        Assert.IsEmpty(array.MadeCells, "no cell is made for an element");
    }

    // MS-VBAL §5.4.2.4.1: the data of an array is its elements side by side, the first subscript varying fastest, each little-endian as MS-VBA holds it.
    [TestMethod]
    public void TheDataOfAnArrayOfTwoDimensions_CrossesAsItsElementsBytes_TheFirstSubscriptVaryingFastest()
    {
        var array = new VBFixedSizeArrayValue([(0, 1), (1, 3)], VBIntegerType.TypeInfo);
        foreach (var subscripts in array.Subscripts())
        {
            Assert.IsTrue(array.TryWriteElementAt(array.IndexOf(subscripts), RecordFieldEncoding.Int16, (256 * subscripts[1]) + subscripts[0], 0));
        }

        Assert.IsTrue(NativeRecords.TryDescribeElements(new VBArrayElementLocation(array, [1, 2]), PointerWidth, NoWriteBySubscripts,
            out var record, out var offset, out _, out _));

        Assert.AreEqual(new NativeField { Offset = 0, Slot = NativeSlot.Int16, Count = 6, Stride = 2, AsBytes = true }, Assert.ContainsSingle(record.Fields));
        Assert.AreEqual(6, offset, "(1, 2) is the fourth element, 6 bytes into the data");
        // (0, 1), (1, 1), (0, 2), (1, 2), (0, 3), (1, 3): the low byte the first subscript, the high byte the second
        CollectionAssert.AreEqual(new byte[] { 0, 1, 1, 1, 0, 2, 1, 2, 0, 3, 1, 3 }, record.Values.Bytes);
    }

    // a Boolean the function left as any number but 0 reads back True, as a number let to a Boolean does: held as -1, whichever of its bytes was set.
    [TestMethod]
    public void ABooleanTheFunctionLeftAsANumberOtherThanZero_ReadsBackTrue()
    {
        var array = new VBFixedSizeArrayValue([(0, 3)], VBBooleanType.TypeInfo);

        Assert.IsTrue(NativeRecords.TryDescribeElements(new VBArrayElementLocation(array, [0]), PointerWidth, NoWriteBySubscripts,
            out _, out _, out var takeBack, out _));
        takeBack(LeftAsBytes([1, 0, 0, 0, 0xFF, 0xFF, 0, 1]));

        var held = Enumerable.Range(0, 4).Select(index => array.TryReadElementAt(index, RecordFieldEncoding.Boolean, out var integral, out _) ? integral : 99);
        CollectionAssert.AreEqual(new[] { -1L, 0L, -1L, -1L }, held.ToArray(), "1, 0, -1 and 256 are held as True, False, True and True");
    }
}
