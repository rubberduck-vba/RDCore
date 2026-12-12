using System.Globalization;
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

    // an array of bytes is read and written where it holds them: a 4 KB buffer crosses and comes back with no cell made for an element, which the array
    // would keep for as long as it lives.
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
        var crossed = Assert.IsInstanceOfType<object?[]>(ExternalValues.FromWire(record.Values, NoObject));
        var left = crossed.Select(value => (object?)(byte)(255 - Convert.ToInt32(value, CultureInfo.InvariantCulture))).ToArray();
        takeBack(ExternalValues.ToWire(left, NoHandle));

        Assert.AreEqual(2, offset, "the element given is 2 bytes into the data");
        Assert.AreEqual(4096, record.Size);
        CollectionAssert.AreEqual(Enumerable.Range(0, 4096).Select(index => (long)(index % 256)).ToArray(),
            crossed.Select(value => Convert.ToInt64(value, CultureInfo.InvariantCulture)).ToArray(), "each element crosses as the byte it holds");
        var back = Enumerable.Range(0, 4096).Select(index => array.TryReadElementAt(index, RecordFieldEncoding.Byte, out var integral, out _) ? integral : -1);
        CollectionAssert.AreEqual(Enumerable.Range(0, 4096).Select(index => 255L - (index % 256)).ToArray(), back.ToArray(),
            "each element holds what the function left in it");
        Assert.IsEmpty(array.MadeCells, "no cell is made for an element");
    }

    // a Boolean the function left as any number but 0 reads back True, as a number let to a Boolean does.
    [TestMethod]
    public void ABooleanTheFunctionLeftAsANumberOtherThanZero_ReadsBackTrue()
    {
        var array = new VBFixedSizeArrayValue([(0, 2)], VBBooleanType.TypeInfo);

        Assert.IsTrue(NativeRecords.TryDescribeElements(new VBArrayElementLocation(array, [0]), PointerWidth, NoWriteBySubscripts,
            out _, out _, out var takeBack, out _));
        takeBack(ExternalValues.ToWire(new object?[] { (short)1, (short)0, (short)-1 }, NoHandle));

        var truths = Enumerable.Range(0, 3).Select(index => (bool)Assert.IsInstanceOfType<VBBooleanValue>(array.ElementAt(index)).Value);
        CollectionAssert.AreEqual(new[] { true, false, true }, truths.ToArray());
    }
}
