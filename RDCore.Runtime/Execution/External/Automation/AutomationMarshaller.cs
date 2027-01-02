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
using RDCore.SDK.Runtime;
using RDCore.Runtime.LanguageCore.Errors;
using System.Reflection;
using System.Runtime.InteropServices;

namespace RDCore.Runtime.Execution.External.Automation;

/// <summary>
/// Turns the values of the language into the values an automation server takes, and what it gives back into the values of the language.
/// </summary>
/// <remarks>
/// <para>
/// A result is made the type the member was declared to return; only a <c>Variant</c> is left to what the server sent. There a <c>Currency</c> is a
/// <see cref="CurrencyWrapper"/> and a <c>Decimal</c> a <see cref="decimal"/>, whatever number either holds (<see cref="IAutomationServer"/>).
/// </para>
/// <para>
/// An array is one of the element type and the bounds the server gave it, whatever the member was declared to return: a <c>Byte()</c> is a <c>Byte()</c> in
/// a <c>Variant</c> too. An array of <c>Variant</c>s, or of a type the language does not have, is a <c>Variant()</c> (RD-VBAL §5.6.12).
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
            // MS-VBAL §2.2: a LongPtr is a LongLong where a pointer has 64 bits, and a Long where it has 32. Automation has no type of its own for it.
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
            // an object declared of a class no referenced library has, which FromAutomation gave it.
            case VBUnknownValue when ObjectIn(value) is { } instance:
                return ToAutomation(new VBObjectValue(instance), handleOf, omitEmpty);
            case VBArrayValue array:
                return ToAutomation(array, handleOf);
            default:
                throw new AutomationException(TypeMismatch, $"A value of type '{value.TypeInfo.Name}' cannot be given to a server.");
        }
    }

    /// <summary>
    /// The server's own objects in <paramref name="value"/>, alone or in an array: not an object of the session's that the server gives back.
    /// </summary>
    public static IEnumerable<object> ObjectsIn(object? value) => value switch
    {
        // CS0618: a CurrencyWrapper is how the automation servers' values tell a Currency from a Decimal.
#pragma warning disable CS0618
        null or Missing or DBNull or string or decimal or DateTime or ErrorWrapper or CurrencyWrapper or ISessionObjectStandIn => [],
#pragma warning restore CS0618
        // CA1416: reading a wrapper's object asks nothing of COM, whatever the platform.
#pragma warning disable CA1416
        DispatchWrapper wrapper => ObjectsIn(wrapper.WrappedObject),
#pragma warning restore CA1416
        UnknownWrapper wrapper => ObjectsIn(wrapper.WrappedObject),
        object?[] elements => elements.SelectMany(ObjectsIn),
        Array array => array.GetType().GetElementType() is { IsValueType: true } ? [] : array.Cast<object?>().SelectMany(ObjectsIn),
        _ => value.GetType().IsPrimitive ? [] : [value],
    };

    /// <summary>
    /// The object <paramref name="value"/> refers to, alone or in a <c>Variant</c>; <see langword="null"/> for a value that is not a reference to one.
    /// </summary>
    public static VBRuntimeObjectId? ObjectIn(VBTypedValue value) => value switch
    {
        VBVariantValue variant => ObjectIn(variant.TypedValue),
        VBObjectValue reference => reference.Value,
        VBUnknownValue { Handle: ValueBindingHandle { IsKnown: true, Value: VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var instance } } } => instance,
        _ => null,
    };

    // a SAFEARRAY has the bounds the array has, and the element type its elements are declared: a Variant array is an array of objects.
    private static Array ToAutomation(VBArrayValue array, Func<VBRuntimeObjectId, object?> handleOf)
    {
        // an array that has no dimensions yet is given as an array of one dimension with no elements.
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
    /// <remarks>
    /// A number, a Boolean, a date or a text of another type than the declared one is let-coerced to it (<strong>MS-VBAL §5.5.1.2</strong>).
    /// </remarks>
    /// <param name="value">What the server returned.</param>
    /// <param name="declared">The declared type of the member.</param>
    /// <param name="regional">The regional settings of the session, which a text is read and written by.</param>
    /// <param name="wrap">Makes the object the language holds for an object the server returned, of the class that it is declared to be.</param>
    /// <exception cref="AutomationException">The value is not one of the declared type.</exception>
    public static VBTypedValue FromAutomation(object? value, VBType declared, RegionalSettings regional, Func<object, VBType, VBTypedValue> wrap)
        => declared switch
        {
            VBVoidType => VBVoidValue.Void,
            VBVariantType => new VBVariantValue(Natural(value, regional, wrap)),
            VBNumericType or VBBooleanType or VBDateType or VBStringType => LetCoerced(value, declared, regional),
            VBEnumType => LetCoerced(value, VBLongType.TypeInfo, regional),
            // MS-VBAL §2.2: a LongPtr is let-coerced to as the LongLong or the Long that it is.
            VBLongPtrType_x64 => new VBLongPtrValue(((VBLongLongValue)LetCoerced(value, VBLongLongType.TypeInfo, regional)).Value),
            VBLongPtrType_x86 => new VBLongPtrValue(((VBLongValue)LetCoerced(value, VBLongType.TypeInfo, regional)).Value),
            VBClassType or VBObjectType or VBUnknownType => value is null or DBNull || IsNothing(value) ? VBObjectValue.Nothing : wrap(value, declared),
            VBArrayType => Natural(value, regional, wrap),
            _ => throw new AutomationException(TypeMismatch, $"A value of type '{declared.Name}' cannot be taken from a server."),
        };

    // a number, a Boolean, a date or a text, as the type it is declared. Where the server said nothing it is the type's own default, which Empty is let-coerced
    // to, as an uninitialized variable is.
    private static VBTypedValue LetCoerced(object? value, VBType declared, RegionalSettings regional)
    {
        var sent = IsAbsent(value) ? VBEmptyValue.Empty : ValueOf(value, regional, NoObject);
        // a server answers with a Variant, whatever the member is declared to return.
        var coerced = ValueConversions.VariantToDeclared(sent, declared, regional);
        return coerced.IsSuccess ? coerced.Value!
            : coerced.Error is VBRuntimeErrorId.Overflow
                ? throw new AutomationException(Overflow, $"A value the server returned does not fit in a '{declared.Name}'.")
                : throw new AutomationException(TypeMismatch, $"A value the server returned is not a '{declared.Name}'.");
    }

    /// <summary>
    /// The value of the language that a value of automation's is, a whole number of a type the language has not as one of a type that holds it.
    /// </summary>
    internal static VBTypedValue ValueOf(object? value, RegionalSettings regional, Func<object, VBType, VBTypedValue> wrap) => Natural(Widened(value), regional, wrap);

    // an object is not asked for its default member here, and is not one the session is to hold.
    private static VBTypedValue NoObject(object value, VBType declared)
        => throw new AutomationException(TypeMismatch, "A value the server returned is an object.");

    // an integer of a type automation has and the language has not (VT_I1, VT_UI2, VT_UI4, VT_UI8), as one the language has that holds all of its values.
    private static object? Widened(object? value) => value switch
    {
        sbyte number => (short)number,
        ushort number => (int)number,
        uint number => (long)number,
        ulong number => (decimal)number,
        _ => value,
    };

    // what a server returns where it says nothing: a null BSTR is one too - Microsoft Forms' Text of an empty TextBox or ComboBox, which MS-VBA reads as ""
    // (observed in Excel) - and a String's own default is "", as a Date's is day 0, not the number 0 a numeric type's is. A reference to no object is one too.
    private static bool IsAbsent(object? value) => value is null or DBNull or Missing || IsNothing(value);

    /// <summary>
    /// Makes what a server returned the value of the type it is, for a member that is declared to return a <c>Variant</c>.
    /// </summary>
    // a reference to no object, as a server gives Nothing: Nothing in a Variant too.
    // CA1416: reading a wrapper's object asks nothing of COM, whatever the platform.
#pragma warning disable CA1416
    private static bool IsNothing(object? value) => value is DispatchWrapper { WrappedObject: null };
#pragma warning restore CA1416

    private static VBTypedValue Natural(object? value, RegionalSettings regional, Func<object, VBType, VBTypedValue> wrap) => value switch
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
        // CS0618: a CurrencyWrapper is how the automation servers' values tell a Currency from a Decimal.
#pragma warning disable CS0618
        CurrencyWrapper currency => new VBCurrencyValue((decimal)currency.WrappedObject),
#pragma warning restore CS0618
        decimal @decimal => new VBDecimalValue(@decimal),
        string text => new VBStringValue(text),
        DateTime date => new VBDateValue(date.ToOADate()),
        ErrorWrapper error => new VBErrorValue(AutomationErrors.ErrorOfHResult(error.ErrorCode)),
        Array array => FromAutomation(array, regional, wrap),
        _ => wrap(value, VBObjectType.TypeInfo),
    };

    // an array of the element type the server's has, and of its bounds, as MS-VBA has it (observed in Excel, 2026-12-23: Byte, Integer, Long, LongLong,
    // Single, Double, Currency, Date, Boolean, String, Object and Variant).
    private static VBArrayValue FromAutomation(Array array, RegionalSettings regional, Func<object, VBType, VBTypedValue> wrap)
    {
        var bounds = Enumerable.Range(0, array.Rank).Select(dimension => (array.GetLowerBound(dimension), array.GetUpperBound(dimension))).ToArray();
        var itemType = ItemTypeOf(array);
        if (itemType is VBVariantType)
        {
            return VariantsFrom(array, bounds, regional, wrap);
        }

        var result = itemType is VBByteType ? new VBResizableByteArrayValue(bounds) : new VBResizableArrayValue(bounds, itemType);

        // numbers of one dimension are laid out in memory as the elements are, and are copied as one block. .NET lays out two dimensions the other way round,
        // and holds a Boolean and a date otherwise.
        if (array.Rank == 1 && itemType is VBByteType or VBIntegerType or VBLongType or VBLongLongType or VBSingleType or VBDoubleType)
        {
            _ = result.TryLetElementBytesFrom(MemoryMarshal.CreateReadOnlySpan(ref MemoryMarshal.GetArrayDataReference(array), Buffer.ByteLength(array)));
            return result;
        }

        var index = 0;
        foreach (var subscripts in Subscripts(result))
        {
            var element = array.GetValue(subscripts);
            var value = FromAutomation(element is UnknownWrapper reference ? reference.WrappedObject : element, itemType, regional, wrap);
            _ = result.TrySetElementAt(index++, BindingKnowledge.NewCell(value));
        }

        return result;
    }

    // the element type of an array a server gave: a Variant for one the language has no type of.
    private static VBType ItemTypeOf(Array array) => array.GetType().GetElementType() switch
    {
        var type when type == typeof(byte) => VBByteType.TypeInfo,
        var type when type == typeof(short) => VBIntegerType.TypeInfo,
        var type when type == typeof(int) => VBLongType.TypeInfo,
        var type when type == typeof(long) => VBLongLongType.TypeInfo,
        var type when type == typeof(float) => VBSingleType.TypeInfo,
        var type when type == typeof(double) => VBDoubleType.TypeInfo,
        var type when type == typeof(bool) => VBBooleanType.TypeInfo,
        var type when type == typeof(string) => VBStringType.TypeInfo,
        var type when type == typeof(DateTime) => VBDateType.TypeInfo,
        var type when type == typeof(decimal) => VBDecimalType.TypeInfo,
        // CS0618: a CurrencyWrapper is how the automation servers' values tell a Currency from a Decimal.
#pragma warning disable CS0618
        var type when type == typeof(CurrencyWrapper) => VBCurrencyType.TypeInfo,
#pragma warning restore CS0618
        var type when type == typeof(UnknownWrapper) => VBObjectType.TypeInfo,
        _ => VBVariantType.TypeInfo,
    };

    // an array of Variants, each element in a Variant's cell, as the elements of an array Array makes are (ElementCells.OfVariant), or, for a number, a
    // Boolean or a date of a block of cells, held in place (VBArrayValue.TryWriteVariantAt): where compiled code reads and writes an element. The elements
    // are read in the order the array numbers them, the first subscript varying fastest.
    private static VBResizableArrayValue VariantsFrom(Array array, (int, int)[] bounds, RegionalSettings regional, Func<object, VBType, VBTypedValue> wrap)
    {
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
                        || result.TrySetElementAt(index, ElementCellOf(element, regional, wrap));
                    index++;
                }
            }

            return result;
        }

        foreach (var subscripts in Subscripts(result))
        {
            _ = result.TrySetElement(ElementCellOf(array.GetValue(subscripts), regional, wrap), subscripts);
        }

        return result;
    }

    // the cell of an element: a number, a Boolean or a date held as the payload the Variant holds it as, which is the value Natural makes of it.
    private static IBindingHandle ElementCellOf(object? element, RegionalSettings regional, Func<object, VBType, VBTypedValue> wrap)
        => UnboxedEvaluation.IsEnabled && PayloadOf(element) is { Type: not null } payload
            ? VariantCell.Of(payload)
            : ElementCells.OfVariant(new VBVariantValue(Natural(element, regional, wrap)));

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
