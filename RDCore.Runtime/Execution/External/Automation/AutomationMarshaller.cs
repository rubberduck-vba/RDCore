using RDCore.External.Automation;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;

namespace RDCore.Runtime.Execution.External.Automation;

/// <summary>
/// Turns the values of the language into the values an automation server takes, and what it gives back into the values of the language.
/// </summary>
/// <remarks>
/// <para>
/// The language's types and a server's do not correspond one to one, and the declared type of a member is what settles the ambiguities: a server's
/// <c>VT_CY</c> and <c>VT_DECIMAL</c> both arrive as a <see cref="decimal"/>, and a <c>Date</c> and a <c>Double</c> are both a <see cref="double"/> to the
/// language. A result is made the type the member was declared to return; only a <c>Variant</c> is left to what the server sent.
/// </para>
/// <para>
/// A value that cannot cross - a user-defined type, an object that is not a server's - is reported as the failure VBA reports it as, a type mismatch,
/// rather than sent as something else.
/// </para>
/// </remarks>
internal static class AutomationMarshaller
{
    private const int TypeMismatch = unchecked((int)0x80020005);
    private const int Overflow = unchecked((int)0x8002000A);

    // VBA's own facility: error 5, Invalid procedure call or argument (AutomationErrors).
    private const int InvalidProcedureCall = unchecked((int)0x800A0005);

    // a Currency has four decimal places and a Decimal up to twenty-eight, and both arrive as a decimal: a value with no more than four is
    // what a Currency is, and one that has more cannot have been one.
    private const int CurrencyScale = 4;

    /// <summary>
    /// Makes <paramref name="value"/> what a server is given.
    /// </summary>
    /// <param name="value">The value of the language.</param>
    /// <param name="handleOf">Gets the handle behind an object the server owns, or <see langword="null"/> for an object that is not one.</param>
    /// <param name="omitEmpty">Whether an <c>Empty</c> is an argument that was left out, which the server is told by an absent one (an optional <c>Variant</c>).</param>
    /// <exception cref="AutomationException">The value cannot be given to a server.</exception>
    public static object? ToAutomation(VBTypedValue value, Func<VBRuntimeObjectId, object?> handleOf, bool omitEmpty = false)
    {
        switch (value)
        {
            case VBVariantValue variant:
                return ToAutomation(variant.TypedValue, handleOf, omitEmpty);
            case VBEmptyValue:
                return omitEmpty ? Type.Missing : null;
            case VBMissingValue:
                return Type.Missing;
            case VBNullValue:
                return DBNull.Value;
            case VBBooleanValue boolean:
                return (bool)boolean.Value;
            case VBByteValue @byte:
                return @byte.Value;
            case VBIntegerValue integer:
                return integer.Value;
            case VBLongValue @long:
                return @long.Value;
            case VBLongLongValue longLong:
                return longLong.Value;
            // MS-VBAL §2.2: a LongPtr is a LongLong where a pointer has 64 bits, and a Long where it has 32: a server has no other type of one.
            case VBLongPtrValue pointer:
                return pointer.Is64Bit ? (object)pointer.Value : (int)pointer.Value;
            case VBSingleValue single:
                return single.Value;
            case VBDoubleValue @double:
                return @double.Value;
            case VBCurrencyValue currency:
                // CS0618: the late-bound IDispatch marshaller makes a VT_CY of a CurrencyWrapper and of nothing else; .NET has no other way to ask it for one.
#pragma warning disable CS0618
                return new CurrencyWrapper(currency.Value.Value);
#pragma warning restore CS0618
            case VBDecimalValue @decimal:
                return @decimal.Value;
            // a Date that is no day, which only its bytes can make (ValueConversions.TryMomentOf), is no DateTime: error 5, as reading it as a day is.
            case VBDateValue date:
                return ValueConversions.TryMomentOf(date, out var moment)
                    ? moment
                    : throw new AutomationException(InvalidProcedureCall, "A Date that is no day from January 1, 100 to December 31, 9999 cannot be given to a server.");
            case VBStringValue text:
                return text.Value ?? string.Empty;
            case VBErrorValue error:
                return new ErrorWrapper(AutomationErrors.HResultOfError(error.Value));
            case VBObjectValue { } reference:
                // CA1416: a wrapper of no object asks nothing of COM; it is how Nothing is given to a server, whatever the platform.
#pragma warning disable CA1416
                return reference.IsNothing()
                    ? new DispatchWrapper(null)
#pragma warning restore CA1416
                    : handleOf(reference.Value) ?? throw new AutomationException(TypeMismatch, "An object that is not a server's cannot be given to one.");
            case VBArrayValue array:
                return ToAutomation(array, handleOf);
            default:
                throw new AutomationException(TypeMismatch, $"A value of type '{value.TypeInfo.Name}' cannot be given to a server.");
        }
    }

    // a SAFEARRAY has the bounds the array has, and the element type its elements are declared: a Variant array is an array of objects.
    private static Array ToAutomation(VBArrayValue array, Func<VBRuntimeObjectId, object?> handleOf)
    {
        // an array that has no dimensions yet is one of no elements.
        if (!array.IsInitialized)
        {
            return Array.CreateInstance(ElementType(array.ItemType), 0);
        }

        var lengths = array.Dimensions.Select(dimension => dimension.Length).ToArray();
        var lowerBounds = array.Dimensions.Select(dimension => dimension.LowerBound).ToArray();
        var result = Array.CreateInstance(ElementType(array.ItemType), lengths, lowerBounds);

        foreach (var subscripts in Subscripts(array))
        {
            result.SetValue(
                ToAutomation(array[subscripts] ?? throw new AutomationException(TypeMismatch, "An element of an array cannot be read."), handleOf),
                subscripts);
        }

        return result;
    }

    private static Type ElementType(VBType itemType) => itemType switch
    {
        VBByteType => typeof(byte),
        VBIntegerType => typeof(short),
        VBLongType => typeof(int),
        VBLongLongType or VBLongPtrType_x64 => typeof(long),
        VBLongPtrType_x86 => typeof(int),
        VBSingleType => typeof(float),
        VBDoubleType => typeof(double),
        VBBooleanType => typeof(bool),
        VBStringType => typeof(string),
        VBDateType => typeof(DateTime),
        _ => typeof(object),
    };

    // the subscripts of every element of an array, the first varying fastest: the order a SAFEARRAY is laid out in.
    private static IEnumerable<int[]> Subscripts(VBArrayValue array)
    {
        if (!array.IsInitialized || array.Length == 0)
        {
            yield break;
        }

        var current = array.Dimensions.Select(dimension => dimension.LowerBound).ToArray();
        while (true)
        {
            yield return [.. current];

            var dimension = 0;
            while (dimension < current.Length && ++current[dimension] > array.Dimensions[dimension].UpperBound)
            {
                current[dimension] = array.Dimensions[dimension].LowerBound;
                dimension++;
            }

            if (dimension == current.Length)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// Makes what a server returned the value of the type the member was declared to return.
    /// </summary>
    /// <param name="value">What the server returned.</param>
    /// <param name="declared">The declared type of the member.</param>
    /// <param name="wrap">Makes the object the language holds for an object the server returned, of the class that it is declared to be.</param>
    /// <exception cref="AutomationException">The value is not one of the declared type.</exception>
    public static VBTypedValue FromAutomation(object? value, VBType declared, Func<object, VBType, VBTypedValue> wrap)
    {
        try
        {
            return declared switch
            {
                VBVoidType => VBVoidValue.Void,
                VBVariantType => new VBVariantValue(Natural(value, wrap)),
                VBBooleanType => new VBBooleanValue(Convert.ToBoolean(Present(value), CultureInfo.InvariantCulture)),
                VBByteType => new VBByteValue(Convert.ToByte(Present(value), CultureInfo.InvariantCulture)),
                VBIntegerType => new VBIntegerValue(Convert.ToInt16(Present(value), CultureInfo.InvariantCulture)),
                VBLongType or VBEnumType => new VBLongValue(Convert.ToInt32(Present(value), CultureInfo.InvariantCulture)),
                VBLongLongType => new VBLongLongValue(Convert.ToInt64(Present(value), CultureInfo.InvariantCulture)),
                VBLongPtrType_x64 => new VBLongPtrValue(Convert.ToInt64(Present(value), CultureInfo.InvariantCulture)),
                VBLongPtrType_x86 => new VBLongPtrValue(Convert.ToInt32(Present(value), CultureInfo.InvariantCulture)),
                VBSingleType => new VBSingleValue(Convert.ToSingle(Present(value), CultureInfo.InvariantCulture)),
                VBDoubleType => new VBDoubleValue(Convert.ToDouble(Present(value), CultureInfo.InvariantCulture)),
                VBCurrencyType => CurrencyOf(Present(value)),
                VBDecimalType => new VBDecimalValue(DecimalOf(Present(value))),
                VBDateType => new VBDateValue(IsAbsent(value) ? 0 : Convert.ToDateTime(value, CultureInfo.InvariantCulture).ToOADate()),
                VBStringType => new VBStringValue(IsAbsent(value) ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty),
                VBClassType or VBObjectType or VBUnknownType => value is null or DBNull || IsNothing(value) ? VBObjectValue.Nothing : wrap(value, declared),
                VBArrayType => Natural(value, wrap),
                _ => throw new AutomationException(TypeMismatch, $"A value of type '{declared.Name}' cannot be taken from a server."),
            };
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException)
        {
            throw new AutomationException(TypeMismatch, $"A value the server returned is not a '{declared.Name}'.");
        }
        catch (OverflowException)
        {
            throw new AutomationException(Overflow, $"A value the server returned does not fit in a '{declared.Name}'.");
        }
    }

    // a number or a string where the server said nothing is the type's own default, as an uninitialized variable is.
    private static object Present(object? value) => IsAbsent(value) ? 0 : value!;

    // a floating-point number converts as a Let does: a Currency of its exact value in ten-thousandths, a Decimal of the 7 or 15 significant digits its type
    // holds. Anything else converts exactly.
    private static VBCurrencyValue CurrencyOf(object value) => value switch
    {
        float or double when Convert.ToDouble(value, CultureInfo.InvariantCulture) is var number
            => VBCurrencyType.TypeInfo.Holds(number) ? (VBCurrencyValue)VBCurrencyType.TypeInfo.CreateValue(number) : throw new OverflowException(),
        _ => new VBCurrencyValue(Convert.ToDecimal(value, CultureInfo.InvariantCulture)),
    };

    private static decimal DecimalOf(object value) => value switch
    {
        float single => VBDecimalType.FromSingle(single),
        double number => VBDecimalType.FromDouble(number),
        _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
    };

    // what a server returns where it says nothing: a null BSTR is one too - Microsoft Forms' Text of an empty TextBox or ComboBox, which MS-VBA reads as ""
    // (observed in Excel) - and a String's own default is "", as a Date's is day 0, not the number 0 a numeric type's is.
    private static bool IsAbsent(object? value) => value is null or DBNull or Missing;

    /// <summary>
    /// Makes what a server returned the value of the type it is, for a member that is declared to return a <c>Variant</c>.
    /// </summary>
    // a reference to no object, as a server gives Nothing: Nothing in a Variant too.
    // CA1416: reading a wrapper's object asks nothing of COM, whatever the platform.
#pragma warning disable CA1416
    private static bool IsNothing(object? value) => value is DispatchWrapper { WrappedObject: null };
#pragma warning restore CA1416

    private static VBTypedValue Natural(object? value, Func<object, VBType, VBTypedValue> wrap) => value switch
    {
        null or Missing => VBEmptyValue.Empty,
        _ when IsNothing(value) => VBObjectValue.Nothing,
        DBNull => VBNullValue.Null,
        bool boolean => new VBBooleanValue(boolean),
        byte @byte => new VBByteValue(@byte),
        short integer => new VBIntegerValue(integer),
        int @long => new VBLongValue(@long),
        long longLong => new VBLongLongValue(longLong),
        float single => new VBSingleValue(single),
        double @double => new VBDoubleValue(@double),
        decimal @decimal => @decimal == decimal.Round(@decimal, CurrencyScale) ? new VBCurrencyValue(@decimal) : new VBDecimalValue(@decimal),
        string text => new VBStringValue(text),
        DateTime date => new VBDateValue(date.ToOADate()),
        ErrorWrapper error => new VBErrorValue(AutomationErrors.ErrorOfHResult(error.ErrorCode)),
        Array array => FromAutomation(array, wrap),
        _ => wrap(value, VBObjectType.TypeInfo),
    };

    // an array of Variants, each element in a Variant's cell, as the elements of an array Array makes are (ElementCells.OfVariant), or, for a number, a
    // Boolean or a date of a block of cells, held in place (VBArrayValue.TryWriteVariantAt): where compiled code reads and writes an element. The elements
    // are read in the order the array numbers them, the first subscript varying fastest.
    private static VBArrayValue FromAutomation(Array array, Func<object, VBType, VBTypedValue> wrap)
    {
        var bounds = Enumerable.Range(0, array.Rank).Select(dimension => (array.GetLowerBound(dimension), array.GetUpperBound(dimension))).ToArray();
        var result = new VBResizableArrayValue(bounds, VBVariantType.TypeInfo, elementCell: ElementCells.Of(VBVariantType.TypeInfo));

        // the values of a block of cells (Range.Value), read without the subscripts of each element.
        if (array is object?[,] block)
        {
            var index = 0;
            for (var column = block.GetLowerBound(1); column <= block.GetUpperBound(1); column++)
            {
                for (var row = block.GetLowerBound(0); row <= block.GetUpperBound(0); row++)
                {
                    var element = block[row, column];
                    _ = PayloadOf(element) is { Type: { } type } payload && result.TryWriteVariantAt(index, type, payload.Bits)
                        || result.TrySetElementAt(index, ElementCellOf(element, wrap));
                    index++;
                }
            }

            return result;
        }

        foreach (var subscripts in Subscripts(result))
        {
            _ = result.TrySetElement(ElementCellOf(array.GetValue(subscripts), wrap), subscripts);
        }

        return result;
    }

    // the cell of an element: a number, a Boolean or a date held as the payload the Variant holds it as, which is the value Natural makes of it.
    private static IBindingHandle ElementCellOf(object? element, Func<object, VBType, VBTypedValue> wrap)
        => UnboxedEvaluation.IsEnabled && PayloadOf(element) is { Type: not null } payload
            ? VariantCell.Of(payload)
            : ElementCells.OfVariant(new VBVariantValue(Natural(element, wrap)));

    private static ScalarPayload PayloadOf(object? element) => element switch
    {
        double @double => new(VBDoubleType.TypeInfo, 0, @double),
        bool boolean => ScalarPayload.OfBoolean(boolean),
        int @long => new(VBLongType.TypeInfo, @long, 0),
        short integer => new(VBIntegerType.TypeInfo, integer, 0),
        byte @byte => new(VBByteType.TypeInfo, @byte, 0),
        long longLong => new(VBLongLongType.TypeInfo, longLong, 0),
        float single => new(VBSingleType.TypeInfo, 0, single),
        DateTime date => new(VBDateType.TypeInfo, 0, date.ToOADate()),
        _ => default,
    };
}
