using RDCore.Runtime.Execution.External.Native;
using RDCore.External.Protocol;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// What an argument of a <c>Declare</c>d procedure's <c>As Any</c> parameter is passed as, from what it is stored as (<strong>MS-VBAL §5.2.3.5</strong>):
/// a <c>String</c> is the runtime value that holds its data, so <c>vbNullString</c> is the <c>String</c> the provider passes as a null pointer, and
/// <c>""</c> is a zero-length string. These hold on any platform, where the calls that show it are made on Windows only.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.2.3.5 External Procedure Declaration")]
public sealed class NativeValuesTests
{
    [TestMethod]
    public void TypedOf_TheNullString_IsTheNullString()
        // its managed value is null, which no case of the managed value takes.
        => Assert.IsTrue(Assert.IsInstanceOfType<VBStringValue>(NativeValues.TypedOf(VBStringValue.VBNullString.RuntimeValue)).IsNullString);

    [TestMethod]
    public void TypedOf_AZeroLengthString_IsAZeroLengthString_NotTheNullString()
    {
        var text = Assert.IsInstanceOfType<VBStringValue>(NativeValues.TypedOf(new VBStringValue(string.Empty).RuntimeValue));

        Assert.IsFalse(text.IsNullString);
        Assert.AreEqual(string.Empty, text.Value);
    }

    // where pointers are 32 bits every argument is on the stack: a floating-point number takes there what its bits take, 4 bytes or 8, and an address 4.
    [TestMethod]
    public void ByValueAsAny_Of32Bits_IsAsWideAsTheNumber()
    {
        Assert.AreEqual((NativeSlot.Int32, (object)1069547520), NativeValues.ByValueAsAny(new VBSingleValue(1.5f), pointerWidth: 4)!.Value);
        Assert.AreEqual((NativeSlot.Int64, (object)4609434218613702656L), NativeValues.ByValueAsAny(new VBDoubleValue(1.5), pointerWidth: 4)!.Value);
        Assert.AreEqual((NativeSlot.Pointer, (object)0L), NativeValues.ByValueAsAny(VBEmptyValue.Empty, pointerWidth: 4)!.Value);
    }

    // each value a Variant holds, the bytes of its VARIANT (its type at 0, its data at 8), and the type of the value they are read as.
    private static IEnumerable<object[]> Variants()
    {
        yield return [VBEmptyValue.Empty, "00000000000000000000000000000000", "Empty"];
        yield return [VBNullValue.Null, "01000000000000000000000000000000", "Null"];
        yield return [new VBIntegerValue((short)-2), "0200000000000000FEFF000000000000", "Integer"];
        yield return [new VBLongValue(70000), "03000000000000007011010000000000", "Long"];
        yield return [new VBSingleValue(2.5f), "04000000000000000000204000000000", "Single"];
        yield return [new VBDoubleValue(2.5), "05000000000000000000000000000440", "Double"];
        yield return [new VBCurrencyValue(1.5m), "0600000000000000983A000000000000", "Currency"];
        yield return [new VBDateValue(36526.75), "070000000000000000000000D8D5E140", "Date"];
        yield return [new VBErrorValue(2000), "0A00000000000000D0070A8000000000", "Error"];
        yield return [new VBBooleanValue(true), "0B00000000000000FFFF000000000000", "Boolean"];
        yield return [new VBDecimalValue(-1.5m), "0E000180000000000F00000000000000", "Decimal"];
        yield return [new VBByteValue(200), "1100000000000000C800000000000000", "Byte"];
        yield return [new VBLongLongValue(-2), "1400000000000000FEFFFFFFFFFFFFFF", "LongLong"];
        yield return [new VBLongPtrValue(-2L), "1400000000000000FEFFFFFFFFFFFFFF", "LongLong"];
        yield return [new VBVariantValue(new VBLongValue(70000)), "03000000000000007011010000000000", "Long"];
    }

    [TestMethod]
    [DynamicData(nameof(Variants))]
    public void VariantImageOf_AValue_IsItsVariant_WhichIsReadAsTheValue(VBTypedValue held, string bytes, string type)
    {
        var image = NativeValues.VariantImageOf(held, pointerWidth: 8);

        Assert.AreEqual(bytes, Convert.ToHexString(image!.Bytes!));
        var read = NativeValues.VariantOf(image, pointerWidth: 8);
        Assert.AreEqual(type, read!.TypeInfo.Name);
        Assert.AreEqual(bytes, Convert.ToHexString(NativeValues.VariantImageOf(read, pointerWidth: 8)!.Bytes!));
    }

    // where pointers are 32 bits, a LongPtr is a Long.
    [TestMethod]
    public void VariantImageOf_ALongPtrOf32Bits_IsALong()
        => Assert.AreEqual("0300000000000000FEFFFFFF00000000", Convert.ToHexString(NativeValues.VariantImageOf(new VBLongPtrValue(-2), pointerWidth: 4)!.Bytes!));

    // a String's pointer is made where the call is made, of its characters: vbNullString has none.
    [TestMethod]
    public void VariantImageOf_AString_IsItsCharactersBesideItsType()
    {
        foreach (var (value, text) in new[] { (new VBStringValue("abc"), "abc"), (new VBStringValue(string.Empty), string.Empty), (VBStringValue.VBNullString, (string?)null) })
        {
            var image = NativeValues.VariantImageOf(value, pointerWidth: 8)!;

            Assert.AreEqual("08000000000000000000000000000000", Convert.ToHexString(image.Bytes!));
            Assert.AreEqual(text, image.Text);
            Assert.AreEqual(text is null, Assert.IsInstanceOfType<VBStringValue>(NativeValues.VariantOf(image, pointerWidth: 8)).IsNullString);
        }
    }

    [TestMethod]
    public void VariantImageOf_AnArgumentLeftOut_IsReadAsOneLeftOut()
    {
        var image = NativeValues.VariantImageOf(VBMissingValue.Missing, pointerWidth: 8)!;

        Assert.AreEqual("0A000000000000000400028000000000", Convert.ToHexString(image.Bytes!));
        Assert.IsInstanceOfType<VBMissingValue>(NativeValues.VariantOf(image, pointerWidth: 8));
    }

    [TestMethod]
    public void VariantImageOf_Nothing_IsANullPointer_WhichIsReadAsNothing()
    {
        var image = NativeValues.VariantImageOf(VBObjectValue.Nothing, pointerWidth: 8)!;

        Assert.AreEqual("09000000000000000000000000000000", Convert.ToHexString(image.Bytes!));
        Assert.IsTrue(Assert.IsInstanceOfType<VBObjectValue>(NativeValues.VariantOf(image, pointerWidth: 8)).IsNothing());
    }

    // an array is never passed as a copy of it.
    [TestMethod]
    public void VariantImageOf_AnArray_IsNone()
        => Assert.IsNull(NativeValues.VariantImageOf(new VBFixedSizeArrayValue([(0, 1)], VBLongType.TypeInfo), pointerWidth: 8));

    // a type the language has none of, an object and an array a function left, and a Decimal of 29 decimals.
    [TestMethod]
    [DataRow("63000000000000000100000000000000", DisplayName = "type 99")]
    [DataRow("09000000000000000100000000000000", DisplayName = "an object")]
    [DataRow("03200000000000000100000000000000", DisplayName = "an array")]
    [DataRow("0E001D00000000000100000000000000", DisplayName = "a Decimal of 29 decimals")]
    public void VariantOf_WhatTheLanguageHasNoValueOf_IsNone(string bytes)
        => Assert.IsNull(NativeValues.VariantOf(new ExternalValue { Bytes = Convert.FromHexString(bytes) }, pointerWidth: 8));
}
