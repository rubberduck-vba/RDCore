using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RDCore.Runtime.Compiled;

/// <summary>
/// What compiled code does of a field of a record: it reads and writes the field where the record holds it, as the interpreter does
/// (<c>RuntimeExpressionEvaluator.EvaluateInstanceField</c>, <c>LetAssignmentEvaluator.AssignField</c>).
/// </summary>
/// <remarks>
/// <para>
/// Compiled code holds the cell its frame holds the record in (its <em>holder</em>; for a <c>With</c> block of an element, the record itself) and finds the
/// record in it, then the field. For scalar fields, the record a variable holds is found once and kept. Compiled code still sees what the interpreter does to
/// the record in between, because the interpreter writes into that record: a Let of the whole record writes a copy of another into it
/// (<see cref="VBUserDefinedTypeValue.TryLetFrom"/>), and a Let of one of its fields writes the field's cell.
/// </para>
/// <para>
/// What it does not read or write (a holder that holds no record, a field that holds no payload of its type or no known text, a <c>Variant</c> field
/// over an object) is the interpreter's: each operation returns <see langword="false"/>, and the interpreter runs the statement.
/// </para>
/// </remarks>
public static class RecordOperations
{
    /// <summary>
    /// The record held in <paramref name="holder"/>, the cell its frame holds a record variable in, or the record itself, of a <c>With</c> block of an
    /// element (<c>CompiledActivation.RecordOfBlock</c>); <see langword="null"/> when it holds none.
    /// </summary>
    /// <remarks>
    /// A variable's cell is most often a <see cref="ValueBindingHandle"/>, whose value is read with no interface call; the binding of an element of an
    /// array of records gives its record with no boxed value built (<see cref="IRecordElementBinding.Record"/>); any other is read through its interface.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static object? RecordIn(object? holder)
        => holder is ValueBindingHandle { Value: VBRuntimeValue<VBRuntimeUserDefinedTypeValue> cell } ? cell.StoredValue.UserDefinedType
            : holder is IRecordElementBinding element ? element.Record
            : holder is IBindingHandle { Value: VBRuntimeValue<VBRuntimeUserDefinedTypeValue> boxed } ? boxed.StoredValue.UserDefinedType
            : holder is RecordBytes bytes ? RecordIn(bytes.Cell) : holder as VBUserDefinedTypeValue;

    /// <summary>
    /// What the scalar fields of the record held in <paramref name="holder"/> are read and written in, by their places: the record
    /// (<see cref="RecordIn"/>), or its bytes while nothing asked for the record of an object's field (<see cref="RecordBytes"/>).
    /// </summary>
    /// <param name="holder">The cell of the record, its bytes, or the record itself.</param>
    /// <returns><see langword="null"/> when the holder holds no record.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static object? PlacesIn(object? holder) => holder is RecordBytes ? holder : RecordIn(holder);

    /// <summary>
    /// The record the field at <paramref name="index"/> of <paramref name="record"/> holds, a field declared as a record type: the field itself, whose own
    /// fields are written in place (MS-VBAL §2.1). <see langword="null"/> when it holds none.
    /// </summary>
    public static object? FieldRecord(object? record, int index) => (record as VBUserDefinedTypeValue)?.StoredFieldAt(index) as VBUserDefinedTypeValue;

    /// <summary>
    /// The payload the field at <paramref name="place"/> of <paramref name="record"/>, of an integral kind, holds: a field of the record, or of a record it
    /// nests (<see cref="RecordShape.PlaceOf"/>).
    /// </summary>
    /// <remarks>
    /// A plain field (<see cref="VBUserDefinedTypeValue.TryGetPlainField"/>) is read in its bytes, as a variable is: the kind is a constant of the
    /// compiled code, which the bytes' encoding is folded from.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ReadIntegral(object? record, int place, ScalarKind kind, out long value)
    {
        if (record is VBUserDefinedTypeValue held)
        {
            return ReadIntegral(held, place, kind, out value);
        }

        var read = TryRead(record, place, kind, out var payload);
        value = payload.Integral;
        return read;
    }

    /// <inheritdoc cref="ReadIntegral(object?, int, ScalarKind, out long)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ReadIntegral(VBUserDefinedTypeValue? record, int place, ScalarKind kind, out long value)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        if (record is not null && record.TryGetPlainField(place, encoding, out var bytes))
        {
            BlockBytesCell.Read(bytes, encoding, out value, out _);
            return true;
        }

        var read = TryRead(record, place, kind, out var payload);
        value = payload.Integral;
        return read;
    }

    /// <summary>
    /// The payload the field at <paramref name="place"/> of <paramref name="record"/>, of a floating-point kind, holds.
    /// </summary>
    /// <remarks>
    /// A plain field is read in its bytes, as <see cref="ReadIntegral(object?, int, ScalarKind, out long)"/> reads one.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ReadFloating(object? record, int place, ScalarKind kind, out double value)
    {
        if (record is VBUserDefinedTypeValue held)
        {
            return ReadFloating(held, place, kind, out value);
        }

        var read = TryRead(record, place, kind, out var payload);
        value = payload.Floating;
        return read;
    }

    /// <inheritdoc cref="ReadFloating(object?, int, ScalarKind, out double)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ReadFloating(VBUserDefinedTypeValue? record, int place, ScalarKind kind, out double value)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        if (record is not null && record.TryGetPlainField(place, encoding, out var bytes))
        {
            BlockBytesCell.Read(bytes, encoding, out _, out value);
            return true;
        }

        var read = TryRead(record, place, kind, out var payload);
        value = payload.Floating;
        return read;
    }

    /// <summary>
    /// Let-assigns a payload of the field's integral kind to the field at <paramref name="place"/> of <paramref name="record"/> (MS-VBAL §5.4.3.8): a field
    /// of the record, or of a record it nests (<see cref="RecordShape.PlaceOf"/>). The payload is written where the record holds the field, which the cell
    /// a <c>ByRef</c> parameter given the field is bound to reads, as <c>AssignField</c> writes it (<see cref="VBUserDefinedTypeValue.TryLetFieldAt"/>).
    /// </summary>
    /// <remarks>
    /// A plain field (<see cref="VBUserDefinedTypeValue.TryGetPlainField"/>), which no cell reads, is written in its bytes and nothing else, as a variable
    /// is (MS-VBAL §2.1).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool WriteIntegral(object? record, int place, ScalarKind kind, long value)
        => record is VBUserDefinedTypeValue held
            ? WriteIntegral(held, place, kind, value)
            : TryWrite(record, place, kind, new ScalarPayload(ScalarKinds.TypeOf(kind), value, 0));

    /// <inheritdoc cref="WriteIntegral(object?, int, ScalarKind, long)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool WriteIntegral(VBUserDefinedTypeValue? record, int place, ScalarKind kind, long value)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        if (record is not null && record.TryGetPlainField(place, encoding, out var bytes))
        {
            BlockBytesCell.Write(bytes, encoding, value, 0);
            return true;
        }

        return TryWrite(record, place, kind, new ScalarPayload(ScalarKinds.TypeOf(kind), value, 0));
    }

    /// <summary>
    /// Let-assigns a payload of the field's floating-point kind to the field at <paramref name="place"/> of <paramref name="record"/>.
    /// </summary>
    /// <remarks>
    /// A plain field is written in its bytes, as <see cref="WriteIntegral(object?, int, ScalarKind, long)"/> writes one.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool WriteFloating(object? record, int place, ScalarKind kind, double value)
        => record is VBUserDefinedTypeValue held
            ? WriteFloating(held, place, kind, value)
            : TryWrite(record, place, kind, new ScalarPayload(ScalarKinds.TypeOf(kind), 0, value));

    /// <inheritdoc cref="WriteFloating(object?, int, ScalarKind, double)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool WriteFloating(VBUserDefinedTypeValue? record, int place, ScalarKind kind, double value)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        if (record is not null && record.TryGetPlainField(place, encoding, out var bytes))
        {
            BlockBytesCell.Write(bytes, encoding, 0, value);
            return true;
        }

        return TryWrite(record, place, kind, new ScalarPayload(ScalarKinds.TypeOf(kind), 0, value));
    }

    /// <summary>
    /// The payload the field at <paramref name="place"/> of the record at <paramref name="index"/> of <paramref name="array"/>, of an integral kind, holds:
    /// the element <see cref="ArrayOperations.HeldElement"/> found, none when it found none.
    /// </summary>
    /// <remarks>
    /// A plain field of an element with no cell (<see cref="VBArrayValue.TryGetRecordField"/>) is read in the array's block, and no cell is made of the
    /// element: an array of records costs its block, as an array of a scalar type does. Any other is read in the record the element's cell holds, as
    /// <see cref="ReadIntegral(object?, int, ScalarKind, out long)"/> reads it.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ReadElementIntegral(object? array, int index, int place, ScalarKind kind, out long value)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        if (array is VBArrayValue held && held.TryGetRecordField(index, place, encoding, out var bytes))
        {
            BlockBytesCell.Read(bytes, encoding, out value, out _);
            return true;
        }

        return ReadIntegral(RecordOfElement(array, index), place, kind, out value);
    }

    /// <summary>
    /// The payload the field at <paramref name="place"/> of the record at <paramref name="index"/> of <paramref name="array"/>, of a floating-point kind,
    /// holds, as <see cref="ReadElementIntegral"/> reads one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ReadElementFloating(object? array, int index, int place, ScalarKind kind, out double value)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        if (array is VBArrayValue held && held.TryGetRecordField(index, place, encoding, out var bytes))
        {
            BlockBytesCell.Read(bytes, encoding, out _, out value);
            return true;
        }

        return ReadFloating(RecordOfElement(array, index), place, kind, out value);
    }

    /// <summary>
    /// Let-assigns a payload of the field's integral kind to the field at <paramref name="place"/> of the record at <paramref name="index"/> of
    /// <paramref name="array"/> (MS-VBAL §5.4.3.8): in the array's block when the field is plain and the element has no cell, as
    /// <see cref="ReadElementIntegral"/> reads it; in the record the element's cell holds otherwise.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool WriteElementIntegral(object? array, int index, int place, ScalarKind kind, long value)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        if (array is VBArrayValue held && held.TryGetRecordField(index, place, encoding, out var bytes))
        {
            BlockBytesCell.Write(bytes, encoding, value, 0);
            return true;
        }

        return WriteIntegral(RecordOfElement(array, index), place, kind, value);
    }

    /// <summary>
    /// Let-assigns a payload of the field's floating-point kind to the field at <paramref name="place"/> of the record at <paramref name="index"/> of
    /// <paramref name="array"/>, as <see cref="WriteElementIntegral"/> writes one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool WriteElementFloating(object? array, int index, int place, ScalarKind kind, double value)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        if (array is VBArrayValue held && held.TryGetRecordField(index, place, encoding, out var bytes))
        {
            BlockBytesCell.Write(bytes, encoding, 0, value);
            return true;
        }

        return WriteFloating(RecordOfElement(array, index), place, kind, value);
    }

    /// <summary>
    /// The bytes of the field at <paramref name="place"/>, of <paramref name="kind"/>, of a record a call made with no activation is given
    /// (<see cref="BareForm"/>), where it is read and written as a variable is for as long as the call runs, which makes no cell and resizes no array.
    /// </summary>
    /// <param name="record">The array the record is an element of, or the record itself.</param>
    /// <param name="index">The element's flat index in the array; -1 for a record that is given itself.</param>
    /// <param name="place">The field's place in the record (<see cref="RecordShape.PlaceOf"/>).</param>
    /// <param name="kind">The field's kind.</param>
    /// <returns>A null reference when the field is not held as bytes alone, known and with no cell made of it.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref byte FieldIn(object? record, int index, int place, ScalarKind kind)
    {
        if (index >= 0)
        {
            return ref record is VBArrayValue array && array.TryGetRecordField(index, place, ScalarKinds.EncodingOf(kind), out var bytes)
                ? ref MemoryMarshal.GetReference(bytes)
                : ref FieldInCell(record, index, place, kind);
        }

        return ref record is VBUserDefinedTypeValue held && held.TryGetPlainField(place, ScalarKinds.EncodingOf(kind), out var own)
            ? ref MemoryMarshal.GetReference(own)
            : ref Unsafe.NullRef<byte>();
    }

    // of an element that has a cell, as one of a type with a String field has once it was given to a call: the record the cell holds.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ref byte FieldInCell(object? array, int index, int place, ScalarKind kind) => ref FieldIn(RecordOfElement(array, index), -1, place, kind);

    /// <summary>
    /// The payload, of an integral kind, of the field whose bytes are at <paramref name="field"/> (<see cref="FieldIn"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long LoadIntegral(ref byte field, ScalarKind kind)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        BlockBytesCell.Read(MemoryMarshal.CreateReadOnlySpan(ref field, RecordShape.WidthOf(encoding)), encoding, out var value, out _);
        return value;
    }

    /// <summary>
    /// The payload, of a floating-point kind, of the field whose bytes are at <paramref name="field"/> (<see cref="FieldIn"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double LoadFloating(ref byte field, ScalarKind kind)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        BlockBytesCell.Read(MemoryMarshal.CreateReadOnlySpan(ref field, RecordShape.WidthOf(encoding)), encoding, out _, out var value);
        return value;
    }

    /// <summary>
    /// Writes a payload of an integral kind to the field whose bytes are at <paramref name="field"/> (<see cref="FieldIn"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreIntegral(ref byte field, ScalarKind kind, long value)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        BlockBytesCell.Write(MemoryMarshal.CreateSpan(ref field, RecordShape.WidthOf(encoding)), encoding, value, 0);
    }

    /// <summary>
    /// Writes a payload of a floating-point kind to the field whose bytes are at <paramref name="field"/> (<see cref="FieldIn"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreFloating(ref byte field, ScalarKind kind, double value)
    {
        var encoding = ScalarKinds.EncodingOf(kind);
        BlockBytesCell.Write(MemoryMarshal.CreateSpan(ref field, RecordShape.WidthOf(encoding)), encoding, 0, value);
    }

    // the record the cell of an element holds, the cell made where it is not yet, as ArrayOperations.ElementCell finds it; none of no element.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object? RecordOfElement(object? array, int index) => RecordIn((array as VBArrayValue)?.CellAt(index));

    /// <summary>
    /// The payload the <c>Variant</c> field at <paramref name="index"/> of <paramref name="record"/> holds, when it holds a known value of a scalar type.
    /// </summary>
    public static bool ReadVariant(object? record, int index, out VariantPayload value)
    {
        value = default;
        if ((record as VBUserDefinedTypeValue)?.StoredFieldAt(index) is not { RuntimeValue: VBRuntimeVariantValue { WrappedValue: { IsIndeterminate: false } held } }
            || !ScalarPayload.IsScalar(held.TypeInfo) || !ScalarPayload.TryOf(held.TypeInfo, held.RuntimeValue, out var payload))
        {
            return false;
        }

        value = new VariantPayload(payload);
        return true;
    }

    /// <summary>
    /// Let-assigns <paramref name="value"/> to the <c>Variant</c> field at <paramref name="index"/> of <paramref name="record"/>, of its own subtype
    /// (MS-VBAL §5.5.1.2.12): not over an object, an array or a record, which the interpreter's assignment lets go of (<c>ObjectReferences.RebindField</c>).
    /// </summary>
    public static bool WriteVariant(object? record, int index, VariantPayload value)
    {
        if (record is not VBUserDefinedTypeValue held || held.StoredFieldAt(index) is not { RuntimeValue: VBRuntimeVariantValue { WrappedValue: var before } }
            || ObjectReferences.CanHoldAnObject(before?.TypeInfo))
        {
            return false;
        }

        return held.TrySetFieldAt(index, VBVariantType.TypeInfo.CreateValue(new ValueBindingHandle(VariantCell.Holding(value.Value.Type, value.Value.Box()))));
    }

    /// <summary>
    /// The cell the object field at <paramref name="index"/> of <paramref name="record"/> holds its object in: the cell the object is counted as held by, which
    /// a <c>Set</c> of the field stores in (<c>LetAssignmentEvaluator.SetField</c>), and which <see cref="ObjectOperations"/> reads the reference in.
    /// <see langword="null"/> when there is no such record.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static object? ObjectField(object? record, int index) => (record as VBUserDefinedTypeValue)?.StoredFieldAt(index)?.Handle;

    /// <summary>
    /// The text the <c>String</c> field of variable length at <paramref name="index"/> of <paramref name="record"/> holds, as the interpreter reads it
    /// (<c>RuntimeExpressionEvaluator.EvaluateInstanceField</c>).
    /// </summary>
    /// <param name="record">The record, as its cell holds it.</param>
    /// <param name="index">The field's place among the record's fields.</param>
    /// <param name="text">The text read; <see langword="null"/> for <c>vbNullString</c>, which reads as the zero-length string.</param>
    /// <returns>
    /// <see langword="false"/> when there is no such record, or the field holds no known text: the interpreter runs the statement.
    /// </returns>
    public static bool ReadText(object? record, int index, out string? text)
    {
        if ((record as VBUserDefinedTypeValue)?.StoredFieldAt(index) is VBStringValue { IsIndeterminate: false, RuntimeValue: VBRuntimeValue<string> held } field
            && field is not VBFixedStringValue)
        {
            text = held.StoredValue;
            return true;
        }

        text = null;
        return false;
    }

    /// <summary>
    /// Let-assigns <paramref name="text"/> to the <c>String</c> field of variable length at <paramref name="index"/> of <paramref name="record"/>
    /// (MS-VBAL §5.4.3.8): the field holds the String it is assigned, as it is, written in the field's cell, which a <c>ByRef</c> parameter given the field
    /// is bound to, as <c>AssignField</c> writes it (<see cref="VBUserDefinedTypeValue.TryLetFieldAt"/>).
    /// </summary>
    /// <param name="record">The record, as its cell holds it.</param>
    /// <param name="index">The field's place among the record's fields.</param>
    /// <param name="text">The text assigned; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <returns>
    /// <see langword="false"/> when there is no such record, or the field holds no String of variable length: the interpreter runs the statement.
    /// </returns>
    public static bool WriteText(object? record, int index, string? text)
        => record is VBUserDefinedTypeValue held && held.StoredFieldAt(index) is VBStringValue and not VBFixedStringValue
            && held.TryLetFieldAt(index, new VBStringValue(new ValueBindingHandle(new VBRuntimeValue<string>(text!))));

    /// <summary>
    /// The array the array field at <paramref name="index"/> of <paramref name="record"/> is: the record stores the array itself, in no cell of its own,
    /// and <see cref="ArrayOperations"/> finds an element and the bounds in it, as it does in the array an array variable's cell holds. <see langword="null"/>
    /// when there is no such record.
    /// </summary>
    /// <param name="record">The record, as its cell holds it.</param>
    /// <param name="index">The field's place among the record's fields.</param>
    /// <returns>The array, or <see langword="null"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static object? ArrayField(object? record, int index) => (record as VBUserDefinedTypeValue)?.StoredFieldAt(index) as VBArrayValue;

    // a field held as bytes of the kind's encoding, or as a payload (DeclaredVariableDefaults), is read where it is, with no value boxed; any other, of
    // the value it holds. A field of the record itself is at the place of its position (StoredFieldAt); a field of a record it nests that is not held as
    // bytes is the interpreter's.
    private static bool TryRead(object? record, int place, ScalarKind kind, out ScalarPayload payload)
    {
        payload = default;
        if (record is RecordBytes fresh)
        {
            if (fresh.TryGetBytes(out var bytes, out var shape) && shape.TryReadBytes(bytes, place, ScalarKinds.EncodingOf(kind), out var read, out var fraction))
            {
                payload = new ScalarPayload(ScalarKinds.TypeOf(kind), read, fraction);
                return true;
            }

            record = RecordIn(fresh);
        }

        if (record is not VBUserDefinedTypeValue held)
        {
            return false;
        }

        if (held.TryReadBytesField(place, ScalarKinds.EncodingOf(kind), out var integral, out var floating))
        {
            payload = new ScalarPayload(ScalarKinds.TypeOf(kind), integral, floating);
            return true;
        }

        if (held.StoredFieldAt(place) is not { } field)
        {
            return false;
        }

        return field.Handle is ScalarCell cell && ScalarKinds.Of(cell.Type) == kind
            ? cell.TryRead(out payload)
            : ScalarPayload.TryOf(ScalarKinds.TypeOf(kind), field.RuntimeValue, out payload);
    }

    // the field holds a value of its declared type, as the interpreter's Let makes it: a LongPtr field a value of the type it is an alias of.
    // A field held as bytes of the kind's encoding is written in them, which is what letting it a value of its type writes, with no cell made of it. Any
    // other is a field of the record itself, at the place of its position, as TryRead reads it.
    private static bool TryWrite(object? record, int place, ScalarKind kind, ScalarPayload payload)
    {
        if (record is RecordBytes fresh)
        {
            if (fresh.TryGetBytes(out var bytes, out var shape)
                && shape.TryWriteBytes(bytes, place, ScalarKinds.EncodingOf(kind), payload.Integral, payload.Floating))
            {
                return true;
            }

            record = RecordIn(fresh);
        }

        if (record is not VBUserDefinedTypeValue held)
        {
            return false;
        }

        if (held.TryWriteBytesField(place, ScalarKinds.EncodingOf(kind), payload.Integral, payload.Floating))
        {
            return true;
        }

        if (held.StoredFieldAt(place) is not { } before)
        {
            return false;
        }

        // a field held as a payload of the payload's type is written where it is: the value is boxed only when something reads it as one.
        if (before.Handle is ScalarCell scalar && scalar.Type.Equals(payload.Type))
        {
            scalar.Write(payload);
            return true;
        }

        if (!ScalarPayload.TryOf(payload.Type, before.RuntimeValue, out _))
        {
            return false;
        }

        // a field of the payload's own type is written in its cell, as TryLetFieldAt writes a value of the field's type: the value stored there, with no value
        // of the type made around it.
        if (before.Handle is IKnowledgeBinding cell && before.GetType() == ValueClassOf(payload.Type) && Equals(before.TypeInfo, payload.Type))
        {
            cell.Store(payload.Box(), isKnown: true);
            return true;
        }

        return held.TryLetFieldAt(place, payload.Typed());
    }

    // the class of the value of a scalar type, as the type makes one (ScalarPayload.Typed): what a field of the type holds.
    private static Type? ValueClassOf(VBType type) => type switch
    {
        VBByteType => typeof(VBByteValue),
        VBIntegerType => typeof(VBIntegerValue),
        VBLongType => typeof(VBLongValue),
        VBLongLongType => typeof(VBLongLongValue),
        VBSingleType => typeof(VBSingleValue),
        VBDoubleType => typeof(VBDoubleValue),
        VBBooleanType => typeof(VBBooleanValue),
        VBCurrencyType => typeof(VBCurrencyValue),
        VBDateType => typeof(VBDateValue),
        _ => null,
    };
}
