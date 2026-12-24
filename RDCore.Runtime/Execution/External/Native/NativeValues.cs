using RDCore.External.Protocol;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.Runtime.Execution.Memory;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using System.Globalization;

namespace RDCore.Runtime.Execution.External.Native;

/// <summary>
/// The values of the language as a native function takes them, and back: how each intrinsic type is passed (<strong>MS-VBAL §5.2.3.5</strong>, the way MS-VBA
/// passes it).
/// </summary>
internal static class NativeValues
{
    /// <summary>
    /// A number as the native type it is passed as: an <c>Integer</c> as 16 bits, a <c>Long</c> as 32, a <c>LongPtr</c> as a pointer, a <c>Boolean</c> as a
    /// <c>VARIANT_BOOL</c>, a <c>Currency</c> as its scaled 64 bits, a <c>Date</c> as its serial number; <c>Nothing</c> as a null pointer.
    /// </summary>
    public static (NativeSlot Slot, object Value)? Scalar(VBTypedValue typed) => typed switch
    {
        VBByteValue value => (NativeSlot.Byte, value.Value),
        VBIntegerValue value => (NativeSlot.Int16, value.Value),
        VBLongValue value => (NativeSlot.Int32, value.Value),
        VBLongLongValue value => (NativeSlot.Int64, value.Value),
        VBLongPtrValue value => (NativeSlot.Pointer, (long)value.Value),
        VBBooleanValue value => (NativeSlot.Int16, (short)((bool)value.Value ? -1 : 0)),
        VBSingleValue value => (NativeSlot.Single, value.Value),
        VBDoubleValue value => (NativeSlot.Double, value.Value),
        VBDateValue value => (NativeSlot.Double, value.SerialValue),
        VBCurrencyValue value => (NativeSlot.Int64, value.Value.StoredValue),
        VBObjectValue value when value.IsNothing() => (NativeSlot.Pointer, 0L),
        _ => null,
    };

    /// <summary>
    /// A value given by value to an <c>As Any</c> parameter as the native type it is passed as: a <c>Single</c>, a <c>Double</c> and a <c>Date</c> as an
    /// integer of the same bits (<see cref="DeclaredProcedureProvider.AsAnyByValue"/>), <c>Empty</c> as a zero as wide as a pointer, and any other as
    /// <see cref="Scalar"/> passes it.
    /// </summary>
    /// <param name="typed">The value; for a <c>Variant</c>, the one it holds.</param>
    /// <param name="pointerWidth">The width of a pointer in the program's profile, in bytes.</param>
    /// <returns><see langword="null"/> for what is no number and no address: <c>Null</c>, a <c>Decimal</c>, an error, an array, a record and an object.</returns>
    public static (NativeSlot Slot, object Value)? ByValueAsAny(VBTypedValue typed, int pointerWidth)
    {
        if (typed is VBEmptyValue)
        {
            return (NativeSlot.Pointer, 0L);
        }

        if (Scalar(typed) is not var (slot, value))
        {
            return null;
        }

        var passed = DeclaredProcedureProvider.AsAnyByValue(slot, pointerWidth);
        return value switch
        {
            float number when passed is NativeSlot.Int32 => (passed, BitConverter.SingleToInt32Bits(number)),
            float number => (passed, (long)BitConverter.SingleToUInt32Bits(number)),
            double number => (passed, BitConverter.DoubleToInt64Bits(number)),
            _ => (passed, value),
        };
    }

    /// <summary>
    /// The typed value an argument of an <c>As Any</c> parameter is, from what it is stored as, when it names no variable whose declared type says.
    /// </summary>
    public static VBTypedValue? TypedOf(IRuntimeValue argument) => argument switch
    {
        VBRuntimeVariantValue variant => variant.WrappedValue,
        VBRuntimeBooleanValue boolean => new VBBooleanValue((bool)boolean),
        VBRuntimeCurrencyValue currency => new VBCurrencyValue(currency.Value),
        VBRuntimeValue<VBRuntimeCurrencyValue> currency => new VBCurrencyValue(currency.Value.Value),
        VBRuntimeEmptyValue or VBRuntimeNullValue => new VBLongValue(0),
        VBRuntimeValue<VBRuntimeObjectId> identity => new VBObjectValue(identity.StoredValue),
        // a String is the runtime value that holds its data, as the standard library's dispatcher reads one: vbNullString's
        // managed value is null, which no case of the managed value takes, and the String bound to it is passed as the null
        // pointer it is.
        IRuntimeValue<string> text => new VBStringValue(new ValueBindingHandle(text)),
        _ => argument.BoxedValue switch
        {
            VBTypedValue typed => typed,
            byte value => new VBByteValue(value),
            short value => new VBIntegerValue(value),
            int value => new VBLongValue(value),
            long value => new VBLongLongValue(value),
            float value => new VBSingleValue(value),
            double value => new VBDoubleValue(value),
            _ => null,
        },
    };

    // the HRESULT of an argument that was left out, DISP_E_PARAMNOTFOUND: what a VARIANT holds then, as an error.
    private const int ParameterNotFound = unchecked((int)0x80020004);

    /// <summary>
    /// The bytes of the <c>VARIANT</c> that holds a value, as <see cref="NativeSlot.VariantImage"/> takes them: an error is the HRESULT a server is given for
    /// it, a <c>String</c> its characters beside the bytes, and <c>Nothing</c> a null pointer.
    /// </summary>
    /// <returns><see langword="null"/> for what cannot be passed: an array, an object, and a record.</returns>
    public static ExternalValue? VariantImageOf(VBTypedValue held, int pointerWidth)
    {
        while (held is VBVariantValue { TypedValue: var inner })
        {
            held = inner;
        }

        var image = new byte[VariantImage.UsedSize];
        switch (held)
        {
            case VBArrayValue or VBUserDefinedTypeValue:
                return null;
            case VBObjectValue reference when !reference.IsNothing():
                return null;
            case VBErrorValue error:
                BitConverter.TryWriteBytes(image, (short)VBVarType.VBError);
                BitConverter.TryWriteBytes(image.AsSpan(VariantImage.DataOffset),
                    error is VBMissingValue ? ParameterNotFound : AutomationErrors.HResultOfError(error.Value));
                return new ExternalValue { Bytes = image };
            default:
                VariantImage.Encode(held, pointerWidth, image);
                return new ExternalValue { Bytes = image, Text = held is VBStringValue { IsNullString: false } text ? text.Value : null };
        }
    }

    /// <summary>
    /// The value a <c>VARIANT</c> that a function left holds, from its bytes.
    /// </summary>
    /// <returns><see langword="null"/> for a type the language has no value of, and for an array or an object other than <c>Nothing</c>, which only its memory holds.</returns>
    public static VBTypedValue? VariantOf(ExternalValue written, int pointerWidth)
    {
        var image = written.Bytes!;
        var data = image.AsSpan(VariantImage.DataOffset);
        var type = (VBVarType)BitConverter.ToInt16(image);
        return type switch
        {
            VBVarType.VBString => written.Text is { } text ? new VBStringValue(text) : VBStringValue.VBNullString,
            VBVarType.VBError => BitConverter.ToInt32(data) is var code && code == ParameterNotFound
                ? VBMissingValue.Missing
                : new VBErrorValue(AutomationErrors.ErrorOfHResult(code)),
            VBVarType.VBObject => (pointerWidth == sizeof(long) ? BitConverter.ToInt64(data) : BitConverter.ToInt32(data)) == 0 ? VBObjectValue.Nothing : null,
            _ => VariantImage.Decode(type, image, pointerWidth),
        };
    }

    /// <summary>
    /// The value of a declared type from what a function returned or left, as the native type it was passed as.
    /// </summary>
    public static VBTypedValue Typed(object? value, VBType declared)
    {
        var invariant = CultureInfo.InvariantCulture;
        return declared switch
        {
            VBByteType => new VBByteValue(Convert.ToByte(value, invariant)),
            VBIntegerType => new VBIntegerValue(Convert.ToInt16(value, invariant)),
            VBBooleanType => new VBBooleanValue(Convert.ToInt16(value, invariant) != 0),
            VBLongType or VBEnumType => new VBLongValue(Convert.ToInt32(value, invariant)),
            VBLongLongType => new VBLongLongValue(Convert.ToInt64(value, invariant)),
            VBLongPtrType_x64 => new VBLongPtrValue(Convert.ToInt64(value, invariant)),
            // a LongPtr of a 32-bit environment is a Long (MS-VBAL §2.2): the low 32 bits of the pointer slot, as ObjPtr makes one of an address.
            VBLongPtrType_x86 => new VBLongPtrValue(unchecked((int)Convert.ToInt64(value, invariant))),
            VBSingleType => new VBSingleValue(Convert.ToSingle(value, invariant)),
            VBDoubleType => new VBDoubleValue(Convert.ToDouble(value, invariant)),
            VBDateType => new VBDateValue(Convert.ToDouble(value, invariant)),
            VBCurrencyType => new VBCurrencyValue(new VBRuntimeCurrencyValue(Convert.ToInt64(value, invariant)).Value),
            VBStringType => new VBStringValue(Convert.ToString(value, invariant) ?? string.Empty),
            _ => AutomationMarshaller.FromAutomation(value, declared, (_, _) => VBObjectValue.Nothing),
        };
    }
}
