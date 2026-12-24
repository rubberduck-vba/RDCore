using RDCore.Runtime.Semantics.Conversion;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Shared;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Semantics.Runtime;

/// <summary>
/// Characterization matrix for ResizableByteArray let-coercion (MS-VBAL §5.5.1.2.6).
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §5.5.1.2.6 Let-coercion to and from a resizable Byte array")]
public sealed class VBResizableByteArrayLetCoercionTests : LetCoercionRuntimeSemanticsTests
{
    private static VBResizableByteArrayLetCoercionRuntimeSemantics Sut() => new(FakeProvider(), Formatter());

    [TestMethod]
    public void StringSource_CoercesToByteArray()
        // "x" is U+0078, so its UTF-16LE storage is the two bytes 0x78, 0x00.
        => CollectionAssert.AreEqual(new byte[] { (byte)'x', 0 },
            BytesOf(Coerce(Sut(), new VBStringValue("x"), VBResizableByteArrayType.TypeInfo)));

    [TestMethod]
    public void EmptyStringSource_CoercesToZeroLengthByteArray()
        => Assert.AreEqual(0, BytesOf(Coerce(Sut(), VBStringValue.ZeroLengthString, VBResizableByteArrayType.TypeInfo)).Length);

    [TestMethod]
    public void ByteArraySource_CopiesElementsAndPreservesBounds()
    {
        var source = new VBResizableByteArrayValue([(5, 6)]);
        source.TrySetElement(new ValueBindingHandle(new VBRuntimeValue<byte>(1)), 5);
        source.TrySetElement(new ValueBindingHandle(new VBRuntimeValue<byte>(2)), 6);

        var result = Coerce(Sut(), source, VBResizableByteArrayType.TypeInfo);

        Assert.IsTrue(result.IsSuccess, result.ErrorInfo?.Description);
        var copy = (VBResizableByteArrayValue)result.Result!;
        Assert.AreEqual((5, 6), (copy.Dimensions[0].LowerBound, copy.Dimensions[0].UpperBound));
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, BytesOf(result));
    }

    [TestMethod]
    public void ByteArraySource_OfTwoDimensions_IsCopied_SharingNothing()
    {
        var source = new VBResizableByteArrayValue([(1, 2), (0, 1)]);
        source.TrySetElement(Cell(12), 1, 1);
        source.TrySetElement(Cell(21), 2, 0);

        var copy = (VBResizableByteArrayValue)Coerce(Sut(), source, VBResizableByteArrayType.TypeInfo).Result!;
        source.TrySetElement(Cell(99), 1, 1);
        copy.TrySetElement(Cell(77), 2, 0);

        Assert.AreEqual((byte)12, ((VBByteValue)copy[1, 1]!).Value);
        Assert.AreEqual((byte)21, ((VBByteValue)source[2, 0]!).Value);
        Assert.AreEqual((1, 2), (copy.Dimensions[0].LowerBound, copy.Dimensions[0].UpperBound));
        Assert.AreEqual((0, 1), (copy.Dimensions[1].LowerBound, copy.Dimensions[1].UpperBound));
    }

    [TestMethod]
    public void ByteArraySource_AnElementThatIsNotKnown_IsNotKnownInTheCopy()
    {
        var source = new VBResizableByteArrayValue([(0, 1)]);
        source.TrySetElement(Cell(1), 0);
        source.TrySetElement(BindingKnowledge.NewCell(new VBRuntimeValue<byte>(2), isKnown: false), 1);

        var copy = (VBResizableByteArrayValue)Coerce(Sut(), source, VBResizableByteArrayType.TypeInfo).Result!;

        Assert.IsFalse(copy[0]!.IsIndeterminate);
        Assert.IsTrue(copy[1]!.IsIndeterminate);
    }

    [TestMethod]
    public void TheBytesOfAnArrayOfTwoDimensions_AreInOrder_TheFirstSubscriptVaryingFastest()
    {
        var source = new VBResizableByteArrayValue([(1, 2), (0, 1)]);
        source.TrySetElement(Cell(10), 1, 0);
        source.TrySetElement(Cell(20), 2, 0);
        source.TrySetElement(Cell(11), 1, 1);
        source.TrySetElement(Cell(21), 2, 1);

        CollectionAssert.AreEqual(new byte[] { 10, 20, 11, 21 }, VBByteArrayCoercionHelpers.Flatten(source));
    }

    private static ValueBindingHandle Cell(byte value) => new(new VBRuntimeValue<byte>(value));

    [TestMethod]
    public void StringSource_WithATrailingByte_CoercesToAnOddLengthArray()
        => CollectionAssert.AreEqual(new byte[] { 0x41, 0x00, 0x42 },
            BytesOf(Coerce(Sut(), VBStringValue.FromBytes([0x41, 0x00, 0x42]), VBResizableByteArrayType.TypeInfo)));

    [TestMethod]
    public void StringSource_ALoneSurrogate_CoercesToItsOwnTwoBytes()
        // U+D800 on its own is the bytes 00 D8, not the FD FF of the replacement character a text encoding writes.
        => CollectionAssert.AreEqual(new byte[] { 0x00, 0xD8 },
            BytesOf(Coerce(Sut(), new VBStringValue("\uD800"), VBResizableByteArrayType.TypeInfo)));

    [TestMethod]
    public void NumericSource_IsTypeMismatch()
        => AssertError(Coerce(Sut(), new VBLongValue(5), VBResizableByteArrayType.TypeInfo), VBRuntimeErrorId.TypeMismatch);

    private static byte[] BytesOf(LetCoercionResult result)
    {
        var array = (VBResizableByteArrayValue)result.Result!;
        if (!array.IsInitialized)
        {
            return [];
        }
        var (lower, upper) = array.Dimensions[0];
        return [.. Enumerable.Range(lower, upper - lower + 1).Select(i => ((VBByteValue)array[i]!).Value)];
    }
}
