using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;

namespace RDCore.Runtime.Execution.Memory;

/// <summary>
/// The bytes of a <c>VARIANT</c>, as MS-VBA lays one out (observed in Excel): its type, the <c>VarType</c>, in the first two, and its data eight bytes in,
/// where pointers are 32 bits and where they are 64.
/// </summary>
/// <remarks>
/// A number is its bytes, and a <c>Decimal</c> goes across the whole of it. The data of a <c>String</c>, an object or an array is a pointer, which only what
/// holds the memory it points to can give: it is left as it was here, and read as no value.
/// </remarks>
internal static class VariantImage
{
    /// <summary>
    /// Where the data begins.
    /// </summary>
    public const int DataOffset = 8;

    /// <summary>
    /// How many bytes a value is in. A <c>VARIANT</c> is as many where pointers are 32 bits; where they are 64 it is 24, and no value of the language is in
    /// the last 8.
    /// </summary>
    public const int UsedSize = 16;

    /// <summary>
    /// The type a <c>VARIANT</c> that holds <paramref name="held"/> says it holds, as <c>VarType</c> says it: an array's, its elements' and <c>vbArray</c>; an
    /// object's, <c>vbObject</c>; a <c>LongPtr</c>'s, the integer a pointer is.
    /// </summary>
    public static VBVarType TypeOf(VBTypedValue held, int pointerWidth) => held switch
    {
        VBArrayValue array => VBVarType.VBArray | ElementTypeOf(array.ItemType, pointerWidth),
        VBObjectValue => VBVarType.VBObject,
        VBLongPtrValue => PointerType(pointerWidth),
        _ => held.TypeInfo.VarType(),
    };

    /// <summary>
    /// Writes the type of <paramref name="held"/>, and its data when that is no pointer, in <paramref name="image"/>: zeros, <see cref="UsedSize"/> of them or
    /// more.
    /// </summary>
    public static void Encode(VBTypedValue held, int pointerWidth, Span<byte> image)
    {
        BitConverter.TryWriteBytes(image, unchecked((short)TypeOf(held, pointerWidth)));
        switch (held)
        {
            case VBEmptyValue or VBNullValue or VBArrayValue or VBStringValue or VBObjectValue:
                return;
            case VBDecimalValue @decimal:
                EncodeDecimal(@decimal.Value, image);
                return;
        }

        var data = VBUserDefinedTypeImage.Encode(held.TypeInfo, held, Math.Max(1, VBUserDefinedTypeLayout.WidthOf(held.TypeInfo, pointerWidth)), pointerWidth);
        data?.AsSpan(0, Math.Min(data.Length, image.Length - DataOffset)).CopyTo(image[DataOffset..]);
    }

    /// <summary>
    /// The value a <c>VARIANT</c> of <paramref name="type"/> holds, from its bytes.
    /// </summary>
    /// <returns><see langword="null"/> for a type whose data is a pointer or an error code, one the language has no value of, and a <c>Decimal</c> of more
    /// than 28 decimals.</returns>
    public static VBTypedValue? Decode(VBVarType type, ReadOnlySpan<byte> image, int pointerWidth)
    {
        switch (type)
        {
            case VBVarType.VBEmpty:
                return VBEmptyValue.Empty;
            case VBVarType.VBNull:
                return VBNullValue.Null;
            case VBVarType.VBDecimal:
                return image[2] > 28 ? null : new VBDecimalValue(DecodeDecimal(image));
        }

        VBType? scalar = type switch
        {
            VBVarType.VBInteger => VBIntegerType.TypeInfo,
            VBVarType.VBLong => VBLongType.TypeInfo,
            VBVarType.VBSingle => VBSingleType.TypeInfo,
            VBVarType.VBDouble => VBDoubleType.TypeInfo,
            VBVarType.VBCurrency => VBCurrencyType.TypeInfo,
            VBVarType.VBDate => VBDateType.TypeInfo,
            VBVarType.VBBoolean => VBBooleanType.TypeInfo,
            VBVarType.VBByte => VBByteType.TypeInfo,
            VBVarType.VBLongLong => VBLongLongType.TypeInfo,
            _ => null,
        };

        return scalar is null
            ? null
            : VBUserDefinedTypeImage.Decode(scalar, image.Slice(DataOffset, Math.Max(1, VBUserDefinedTypeLayout.WidthOf(scalar, pointerWidth))), pointerWidth);
    }

    private static VBVarType ElementTypeOf(VBType type, int pointerWidth)
        => type is VBLongPtrType_x64 or VBLongPtrType_x86 ? PointerType(pointerWidth) : type.VarType();

    private static VBVarType PointerType(int pointerWidth) => pointerWidth == sizeof(long) ? VBVarType.VBLongLong : VBVarType.VBLong;

    // a Decimal is a DECIMAL over the whole of the VARIANT but its type: its scale at 2, its sign at 3, its high 32 bits at 4 - and the data, its low 64 bits, at 8.
    private static void EncodeDecimal(decimal value, Span<byte> image)
    {
        var bits = decimal.GetBits(value);
        image[2] = (byte)((bits[3] >> 16) & 0xFF);
        image[3] = (byte)(bits[3] < 0 ? 0x80 : 0);
        BitConverter.TryWriteBytes(image[4..], bits[2]);
        BitConverter.TryWriteBytes(image[DataOffset..], ((long)bits[1] << 32) | (uint)bits[0]);
    }

    private static decimal DecodeDecimal(ReadOnlySpan<byte> image)
    {
        var low = BitConverter.ToInt64(image[DataOffset..]);
        return new decimal(unchecked((int)low), unchecked((int)(low >> 32)), BitConverter.ToInt32(image[4..]), (image[3] & 0x80) != 0, image[2]);
    }
}
