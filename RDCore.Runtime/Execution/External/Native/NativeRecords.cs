using RDCore.External.Automation;
using RDCore.External.Protocol;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;

namespace RDCore.Runtime.Execution.External.Native;

/// <summary>
/// A user-defined type as MS-VBA passes it to a native function: the address of a copy of it, laid out as the type is in memory - every field on its natural
/// boundary, no stricter than eight bytes, and the whole padded to its strictest field (<see cref="VBUserDefinedTypeLayout"/>'s rule) - with its strings in the
/// ANSI code page, and taken back into the fields when the function returns.
/// </summary>
/// <remarks>
/// <para>
/// A <c>String</c> field is a pointer to a <c>BSTR</c> of ANSI characters, and a fixed-length <c>String * n</c> field is <em>n</em> ANSI bytes, inline - which
/// is why <c>Len</c> of a type that holds one is the size a function declared for its <c>A</c> flavour expects (<c>OSVERSIONINFO</c>, 148 bytes with its 128
/// characters). Everything else is as it is in memory: a pointer as wide as the environment's, a <c>Variant</c> as wide as a <c>VARIANT</c> is there, a nested
/// type and a fixed-size array inline.
/// </para>
/// <para>
/// 🚧 TODO a field that is an object other than <c>Nothing</c>, or a resizable array, is not passed yet: a record that holds one cannot be described.
/// </para>
/// </remarks>
internal static class NativeRecords
{
    // one field of the copy, the value it holds, and what puts back into the type what the function left in it. A run that crosses as its memory
    // (Field.AsBytes: the elements of an array held as bytes, TryLayRun) holds the array whose bytes it is, and is given back what the function left as an
    // ArraySegment<byte>.
    private sealed record class Leaf(NativeField Field, object? Value, Action<object?> TakeBack);

    /// <summary>
    /// Describes the copy of <paramref name="value"/>, and what takes back into it what the function left in the copy.
    /// </summary>
    /// <param name="value">The value of the type - the variable the argument names, whose fields are written to.</param>
    /// <param name="pointerWidth">The width of a pointer in the environment the function runs in.</param>
    /// <param name="record">The copy, as it is passed.</param>
    /// <param name="takeBack">Takes back what the function left in each field, in the order of the copy's fields.</param>
    /// <param name="places">The record and each record and array it holds, at any depth, with how many bytes from the start of the copy each is.</param>
    /// <returns><see langword="false"/> when the type holds a field that cannot be passed yet.</returns>
    public static bool TryDescribe(VBUserDefinedTypeValue value, int pointerWidth, out NativeRecord record, out Action<ExternalValue> takeBack,
        out List<(object Holder, int Offset)> places)
        => TryDescribe(value, pointerWidth, null, [], out record, out takeBack, out places);

    /// <summary>
    /// Describes the copy of a record passed for one of its fields given to an <c>As Any</c> parameter. MS-VBA passes the record where it is in memory,
    /// at the address of the field, so a function that writes past the field (<c>RtlMoveMemory r.A, …, 8</c>) writes the fields after it too. The copy
    /// is laid out as the record is, the function is given the field's address in it, and <paramref name="takeBack"/> writes what it left to the fields.
    /// </summary>
    /// <param name="value">The record whose field is given, whose fields are written to.</param>
    /// <param name="field">The field's position in declaration order.</param>
    /// <param name="pointerWidth">The width of a pointer in the environment the function runs in.</param>
    /// <param name="record">The copy, as it is passed.</param>
    /// <param name="offset">How many bytes from the start of the copy the field is: the address the function is given.</param>
    /// <param name="takeBack">Takes back what the function left in each field, in the order of the copy's fields.</param>
    /// <param name="places">The record and each record and array it holds, at any depth, with how many bytes from the start of the copy each is.</param>
    /// <returns><see langword="false"/> when the type holds a field that cannot be passed, or the field is laid out as nothing.</returns>
    public static bool TryDescribeField(VBUserDefinedTypeValue value, int field, int pointerWidth, out NativeRecord record, out int offset,
        out Action<ExternalValue> takeBack, out List<(object Holder, int Offset)> places)
    {
        var firsts = new List<int>();
        var leaves = new List<Leaf>();
        offset = 0;
        if (!TryDescribe(value, pointerWidth, firsts, leaves, out record, out takeBack, out places) || field >= firsts.Count || firsts[field] >= leaves.Count)
        {
            return false;
        }

        offset = leaves[firsts[field]].Field.Offset;
        return true;
    }

    // firsts: the index of the first leaf of each field, in declaration order.
    private static bool TryDescribe(VBUserDefinedTypeValue value, int pointerWidth, List<int>? firsts, List<Leaf> leaves, out NativeRecord record,
        out Action<ExternalValue> takeBack, out List<(object Holder, int Offset)> places)
    {
        places = [(value, 0)];
        if (!TryLay(value, 0, pointerWidth, leaves, places, out var size, out _, firsts))
        {
            record = new NativeRecord();
            takeBack = _ => { };
            return false;
        }

        (record, takeBack) = Described(leaves, size);
        return true;
    }

    // the copy its leaves lay out, its values crossing as one array beside the memory of its runs, and what takes back what the function left in each leaf.
    private static (NativeRecord Record, Action<ExternalValue> TakeBack) Described(List<Leaf> leaves, int size)
    {
        List<object?>? held = null;
        var length = 0;
        foreach (var leaf in leaves)
        {
            if (leaf.Field.AsBytes)
            {
                length += BytesOf(leaf.Field);
            }
            else
            {
                (held ??= []).Add(leaf.Value);
            }
        }

        var bytes = length == 0 ? null : new byte[length];
        var to = 0;
        foreach (var leaf in leaves)
        {
            if (leaf.Field.AsBytes)
            {
                _ = ((VBArrayValue)leaf.Value!).TryCopyElementBytesTo(bytes.AsSpan(to, BytesOf(leaf.Field)));
                to += BytesOf(leaf.Field);
            }
        }

        var record = new NativeRecord { Size = size, Fields = Runs(leaves), Values = ExternalValues.FieldsToWire(held?.ToArray() ?? [], bytes, NoHandle) };
        return (record, written =>
        {
            if (ExternalValues.FieldsFromWire(written, NoObject) is not { } values)
            {
                return;
            }

            var left = written.Bytes ?? [];
            var (at, from) = (0, 0);
            foreach (var leaf in leaves)
            {
                if (leaf.Field.AsBytes)
                {
                    var run = BytesOf(leaf.Field);
                    if (from + run > left.Length)
                    {
                        return;
                    }

                    leaf.TakeBack(new ArraySegment<byte>(left, from, run));
                    from += run;
                }
                else
                {
                    if (at == values.Length)
                    {
                        return;
                    }

                    leaf.TakeBack(values[at++]);
                }
            }
        });
    }

    // how many bytes a run that crosses as its memory is: its elements side by side.
    private static int BytesOf(NativeField run) => run.Count * run.Stride;

    // the fields of the copy: leaves of one slot and length, evenly spaced (the elements of an array), are one run, and a leaf that is itself a run is one.
    private static NativeField[] Runs(List<Leaf> leaves)
    {
        var runs = new List<NativeField>();
        var index = 0;
        while (index < leaves.Count)
        {
            var first = leaves[index].Field;
            var stride = index + 1 < leaves.Count && first.Count == 1 ? leaves[index + 1].Field.Offset - first.Offset : 0;
            var count = 1;
            while (stride > 0 && index + count < leaves.Count && leaves[index + count].Field is { Count: 1 } next
                && next.Slot == first.Slot && next.Length == first.Length && next.Offset == first.Offset + (count * stride))
            {
                count++;
            }

            runs.Add(count == 1 ? first : first with { Count = count, Stride = stride });
            index += count;
        }

        return [.. runs];
    }

    /// <summary>
    /// Describes the data of an array as MS-VBA passes it when one of its elements is the argument of a <c>ByRef</c> parameter: every element where it is in
    /// memory, and the address of the one given - so a function that fills a buffer (<c>RtlMoveMemory buf(0), …</c>) writes the elements after it too.
    /// </summary>
    /// <param name="element">The array, and the element given.</param>
    /// <param name="pointerWidth">The width of a pointer in the environment the function runs in.</param>
    /// <param name="write">Writes what the function left in an element into it, by its subscripts.</param>
    /// <param name="record">The array's data, as it is passed.</param>
    /// <param name="offset">How many bytes from the start of the data the element given is: the address the function is given.</param>
    /// <param name="takeBack">Takes back what the function left in every element.</param>
    /// <param name="places">The array and each record and array its elements hold, at any depth, with how many bytes into the data each is.</param>
    /// <returns>
    /// <see langword="false"/> for an array of strings, <c>Variant</c> values or objects, whose element is passed as a variable of its own (MS-VBA converts
    /// each to what the function takes); and for one whose elements cannot be passed yet.
    /// </returns>
    public static bool TryDescribeElements(VBArrayElementLocation element, int pointerWidth, Action<int[], VBTypedValue> write,
        out NativeRecord record, out int offset, out Action<ExternalValue> takeBack, out List<(object Holder, int Offset)> places)
    {
        record = new NativeRecord();
        offset = 0;
        takeBack = _ => { };

        var array = element.Array;
        places = [(array, 0)];
        var itemType = array.ItemType;
        if (itemType is VBStringType or VBVariantType or VBObjectType or VBClassType or VBArrayType)
        {
            return false;
        }

        var target = FlatIndexOf(array, element.Subscripts);
        var leaves = new List<Leaf>();
        if (TryLayRun(array, itemType, 0, 0, leaves, out var end, out var alignment))
        {
            offset = leaves[0].Field.Offset + (target * leaves[0].Field.Stride);
            (record, takeBack) = Described(leaves, AlignedTo(end, alignment));
            return true;
        }

        for (var index = 0; index < array.Length; index++)
        {
            var subscripts = SubscriptsOf(array, index);
            var first = leaves.Count;
            if (!TryLayField(array.ElementAt(index), itemType, 0, end, pointerWidth, leaves, places,
                written => write(subscripts, NativeValues.Typed(written, itemType)), out end, out var elementAlignment))
            {
                return false;
            }

            if (index == target && leaves.Count > first)
            {
                offset = leaves[first].Field.Offset;
            }

            alignment = Math.Max(alignment, elementAlignment);
        }

        (record, takeBack) = Described(leaves, AlignedTo(end, alignment));
        return true;
    }

    // the flat index of the element its subscripts select: the first dimension varies fastest, as the array's own store does (SubscriptsOf, the other way).
    private static int FlatIndexOf(VBArrayValue array, int[] subscripts)
    {
        var flat = 0;
        var stride = 1;
        for (var dimension = 0; dimension < array.Rank && dimension < subscripts.Length; dimension++)
        {
            flat += (subscripts[dimension] - array.Dimensions[dimension].LowerBound) * stride;
            stride *= array.Dimensions[dimension].Length;
        }

        return flat;
    }

    // lays a type out from the offset it starts at: its size, and the boundary it is aligned to, are what a field of it takes. `places` takes where each
    // record and array it holds starts.
    private static bool TryLay(VBUserDefinedTypeValue value, int start, int pointerWidth, List<Leaf> leaves, List<(object Holder, int Offset)> places,
        out int size, out int alignment, List<int>? firsts = null)
    {
        var offset = 0;
        alignment = 1;
        for (var index = 0; index < value.Fields.Length; index++)
        {
            firsts?.Add(leaves.Count);
            var field = index;
            var type = value.Fields[index].ResolvedType;
            if (type is null || !TryLayField(value.FieldAt(index), type, start, offset, pointerWidth, leaves, places,
                written => value.TrySetFieldAt(field, NativeValues.Typed(written, type)), out var next, out var fieldAlignment))
            {
                size = 0;
                return false;
            }

            offset = next;
            alignment = Math.Max(alignment, fieldAlignment);
        }

        size = AlignedTo(offset, alignment);
        return true;
    }

    // lays one field out after `offset`: where it ends is where the next one may start.
    private static bool TryLayField(VBTypedValue? value, VBType type, int start, int offset, int pointerWidth, List<Leaf> leaves,
        List<(object Holder, int Offset)> places, Action<object?> takeBack, out int end, out int alignment)
    {
        end = offset;
        alignment = 1;

        // a nested type is laid out on its own first, for the boundary it asks for, then placed on that boundary, and the places it holds with it.
        if (type is VBUserDefinedType && value is VBUserDefinedTypeValue nested)
        {
            var inner = new List<Leaf>();
            var before = places.Count;
            if (!TryLay(nested, 0, pointerWidth, inner, places, out var size, out alignment))
            {
                return false;
            }

            var at = AlignedTo(offset, alignment);
            leaves.AddRange(inner.Select(leaf => leaf with { Field = leaf.Field with { Offset = start + at + leaf.Field.Offset } }));
            for (var index = before; index < places.Count; index++)
            {
                places[index] = (places[index].Holder, start + at + places[index].Offset);
            }

            places.Add((nested, start + at));
            end = at + size;
            return true;
        }

        // a fixed-size array is its elements, inline, each where the one before it ends.
        if (type is VBFixedSizeArrayType array && value is VBArrayValue elements)
        {
            if (!TryLayRun(elements, array.ItemType, start, offset, leaves, out end, out alignment))
            {
                var at = offset;
                for (var index = 0; index < elements.Length; index++)
                {
                    var subscripts = SubscriptsOf(elements, index);
                    if (!TryLayField(elements.ElementAt(index), array.ItemType, start, at, pointerWidth, leaves, places,
                        written => elements.TrySetElement(new ValueBindingHandle(NativeValues.Typed(written, array.ItemType).RuntimeValue), subscripts),
                        out at, out var elementAlignment))
                    {
                        return false;
                    }

                    alignment = Math.Max(alignment, elementAlignment);
                }

                end = at;
            }

            places.Add((elements, start + AlignedTo(offset, alignment)));
            return true;
        }

        if (MeasureOf(type, value, pointerWidth) is not var (slot, width, boundary, length, held))
        {
            return false;
        }

        alignment = boundary;
        var placed = AlignedTo(offset, boundary);
        leaves.Add(new Leaf(new NativeField { Offset = start + placed, Slot = slot, Length = length }, held, takeBack));
        end = placed + width;
        return true;
    }

    // what one field of a type that is neither nested nor an array is in the copy: its slot, its width and boundary, its length if it is a run of bytes, and its value.
    private static (NativeSlot Slot, int Width, int Alignment, int Length, object? Value)? MeasureOf(VBType type, VBTypedValue? value, int pointerWidth)
    {
        switch (type)
        {
            case VBFixedStringType fixedString:
                return (NativeSlot.AnsiFixed, fixedString.Length, 1, fixedString.Length, (value as VBStringValue)?.Value ?? string.Empty);
            case VBStringType:
                return (NativeSlot.AnsiBstr, pointerWidth, pointerWidth, 0, (value as VBStringValue)?.Value ?? string.Empty);
            case VBVariantType:
                try
                {
                    return (NativeSlot.Variant, pointerWidth == 8 ? 24 : 16, 8, 0, AutomationMarshaller.ToAutomation(value ?? VBEmptyValue.Empty, _ => null));
                }
                catch (AutomationException)
                {
                    return null;
                }
        }

        if (value is null || NativeValues.Scalar(value) is not var (slot, number))
        {
            return null;
        }

        var width = slot switch
        {
            NativeSlot.Byte => 1,
            NativeSlot.Int16 => 2,
            NativeSlot.Int32 or NativeSlot.Single => 4,
            NativeSlot.Pointer => pointerWidth,
            _ => 8,
        };
        return (slot, width, width, 0, number);
    }

    // the elements of an array of two or more, held as bytes (VBArrayValue.ElementEncoding), laid out after `offset` as one run that crosses as its memory
    // (NativeField.AsBytes): copied out of the array and let back into it with one copy each, so nothing is made for an element and no cell of one. False,
    // with nothing laid out, for an array of fewer, one held otherwise, or one whose elements cross another way (a LongPtr is as wide as the environment's
    // pointer): each element is then a field.
    private static bool TryLayRun(VBArrayValue elements, VBType itemType, int start, int offset, List<Leaf> leaves, out int end, out int alignment)
    {
        end = offset;
        alignment = 1;
        if (elements.Length < 2 || RunOf(itemType) is not var (encoding, slot) || elements.ElementEncoding != encoding)
        {
            return false;
        }

        var width = RecordShape.WidthOf(encoding);
        var at = AlignedTo(offset, width);
        var run = new NativeField { Offset = start + at, Slot = slot, Count = elements.Length, Stride = width, AsBytes = true };
        leaves.Add(new Leaf(run, elements, written =>
        {
            var left = (ArraySegment<byte>)written!;
            if (encoding == RecordFieldEncoding.Boolean)
            {
                TrueAsMinusOne(left);
            }

            _ = elements.TryLetElementBytesFrom(left);
        }));
        end = at + (elements.Length * width);
        alignment = width;
        return true;
    }

    // what the function left in a Boolean, taken as NativeValues.Typed takes it: True, -1, for anything but 0. Booleans the function was given where they
    // are in an array are taken so too (PinnedElement).
    internal static void TrueAsMinusOne(Span<byte> booleans)
    {
        for (var index = 0; index + 1 < booleans.Length; index += 2)
        {
            if (booleans[index] != 0 || booleans[index + 1] != 0)
            {
                booleans[index] = booleans[index + 1] = 0xFF;
            }
        }
    }

    // how an element of the type crosses when its array holds it as bytes, as MeasureOf passes a value of it: the encoding the array holds it in, as wide as
    // RecordShape.WidthOf gives it, and its slot in the copy (a Boolean as the Integer of its -1 or 0, a Currency as the LongLong of its ten-thousandths, a
    // Date as its serial).
    private static (RecordFieldEncoding Encoding, NativeSlot Slot)? RunOf(VBType itemType) => itemType switch
    {
        VBByteType => (RecordFieldEncoding.Byte, NativeSlot.Byte),
        VBIntegerType => (RecordFieldEncoding.Int16, NativeSlot.Int16),
        VBBooleanType => (RecordFieldEncoding.Boolean, NativeSlot.Int16),
        VBLongType or VBEnumType => (RecordFieldEncoding.Int32, NativeSlot.Int32),
        VBLongLongType => (RecordFieldEncoding.Int64, NativeSlot.Int64),
        VBCurrencyType => (RecordFieldEncoding.Currency, NativeSlot.Int64),
        VBSingleType => (RecordFieldEncoding.Single, NativeSlot.Single),
        VBDoubleType or VBDateType => (RecordFieldEncoding.Double, NativeSlot.Double),
        _ => null,
    };

    // the subscripts of the element at a flat index: the first dimension varies fastest, as the array's own store does.
    internal static int[] SubscriptsOf(VBArrayValue array, int flatIndex)
    {
        var subscripts = new int[array.Rank];
        for (var dimension = 0; dimension < array.Rank; dimension++)
        {
            var length = array.Dimensions[dimension].Length;
            subscripts[dimension] = array.Dimensions[dimension].LowerBound + (flatIndex % length);
            flatIndex /= length;
        }

        return subscripts;
    }

    private static int AlignedTo(int offset, int alignment)
    {
        var boundary = Math.Min(Math.Max(alignment, 1), VBUserDefinedTypeLayout.MaxAlignment);
        var overshoot = offset % boundary;
        return overshoot == 0 ? offset : offset + boundary - overshoot;
    }

    // a record passes values, never objects: there is no handle for one, either way.
    private static long NoHandle(object value) => throw new AutomationException(unchecked((int)0x80020005), Exceptions.VBDeclare_ObjectNotPassed_Verbose);

    private static object NoObject(long handle) => throw new AutomationException(unchecked((int)0x80020005), Exceptions.VBDeclare_ObjectNotPassed_Verbose);
}
