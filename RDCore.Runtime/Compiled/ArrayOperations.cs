using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.Expressions;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Compiled;

/// <summary>
/// What compiled code does of an array parameter or variable: it finds an element in the array held in the cell its frame holds the
/// variable in (<see cref="CompiledActivation.ArrayCellOf"/>), or in the array an array field of a record is (<see cref="RecordOperations.ArrayField"/>),
/// as the interpreter's evaluation on payloads finds it (<c>ElementOf</c>), and reads the bounds of a dimension as <c>LBound</c> and <c>UBound</c> do
/// (<c>ArrayBoundRuntimeSemantics</c>). What it does not find (a subscript outside its dimension, an array of another rank, one with no dimensions, one
/// that is not known, an element not held as bytes of its kind) is the interpreter's: each operation returns <see langword="null"/> or
/// <see langword="false"/>, and the interpreter runs the statement, which raises the error (9) where there is one.
/// </summary>
/// <remarks>
/// A <c>ReDim</c> stores another array in the same cell, and an element is found in the array the variable holds now. Compiled code keeps the array a
/// variable holds, with its shape (<see cref="KeptArray"/>), only while nothing it runs can give the variable another array, and finds an element in it
/// by the operations whose names start with Kept. After a call given an element of it by reference, with no call or <c>New</c> among its arguments, it
/// keeps the array if the variable holds it still (<see cref="KeepHeld"/>). After anything else (the interpreter running an instruction, any other call, a
/// statement that stores an array), it finds the array in the cell again.
/// </remarks>
public static class ArrayOperations
{
    /// <summary>
    /// The array held in <paramref name="holder"/>, when its elements are of <paramref name="kind"/> and held as bytes
    /// (<see cref="VBArrayValue.ElementEncoding"/>), and in <paramref name="index"/> the flat index of the element at <paramref name="first"/>,
    /// <paramref name="second"/> and <paramref name="third"/> (the first <paramref name="rank"/> of them, each a <c>Long</c>): what
    /// <see cref="ReadIntegral"/> and the others read and write.
    /// </summary>
    public static object? ScalarElement(object? holder, ScalarKind kind, int rank, long first, long second, long third, out int index)
    {
        index = -1;
        if (KnownArray(holder) is not { } array || array.Rank != rank || !HoldsBytesOf(array, kind))
        {
            return null;
        }

        Span<int> subscripts = [(int)first, (int)second, (int)third];
        index = array.IndexOf(subscripts[..rank]);
        return index < 0 ? null : array;
    }

    /// <summary>
    /// The payload of the element at <paramref name="index"/> of <paramref name="array"/>, of an integral <paramref name="kind"/>, as
    /// <see cref="ScalarElement"/> found it: none of an element that is not known.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ReadIntegral(object array, int index, ScalarKind kind, out long value)
        => Unsafe.As<VBArrayValue>(array).TryReadElementAt(index, ScalarKinds.EncodingOf(kind), out value, out _);

    /// <summary>
    /// The payload of the element at <paramref name="index"/> of <paramref name="array"/>, of a floating-point <paramref name="kind"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ReadFloating(object array, int index, ScalarKind kind, out double value)
        => Unsafe.As<VBArrayValue>(array).TryReadElementAt(index, ScalarKinds.EncodingOf(kind), out _, out value);

    /// <summary>
    /// Let-assigns a payload of the element's integral <paramref name="kind"/> to the element at <paramref name="index"/> of <paramref name="array"/>
    /// (MS-VBAL §5.4.3.8), where the array holds it: the cell a <c>ByRef</c> parameter given the element is bound to reads it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool WriteIntegral(object array, int index, ScalarKind kind, long value)
        => Unsafe.As<VBArrayValue>(array).TryWriteElementAt(index, ScalarKinds.EncodingOf(kind), value, 0);

    /// <summary>
    /// Let-assigns a payload of the element's floating-point <paramref name="kind"/> to the element at <paramref name="index"/> of <paramref name="array"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool WriteFloating(object array, int index, ScalarKind kind, double value)
        => Unsafe.As<VBArrayValue>(array).TryWriteElementAt(index, ScalarKinds.EncodingOf(kind), 0, value);

    /// <summary>
    /// Whether the elements <see cref="ScalarElement"/> found, at <paramref name="firstIndex"/> of <paramref name="first"/> and at
    /// <paramref name="secondIndex"/> of <paramref name="second"/>, are one: a call given both by reference gives its parameters one place (MS-VBAL §5.3.1.11).
    /// </summary>
    public static bool IsTheSameElement(object first, int firstIndex, object second, int secondIndex)
        => ReferenceEquals(first, second) && firstIndex == secondIndex;

    /// <summary>
    /// Writes what <paramref name="cell"/>, the cell a callee was given for the element at <paramref name="index"/> of <paramref name="array"/>, holds to that
    /// element, of the cell's own <paramref name="kind"/>. A cell that holds no payload (the interpreter wrote it another way) leaves the element as it is.
    /// </summary>
    public static void WriteBack(object array, int index, ScalarKind kind, object cell)
    {
        if (Unsafe.As<ScalarCell>(cell).TryRead(out var payload))
        {
            _ = ScalarKinds.IsIntegral(kind) ? WriteIntegral(array, index, kind, payload.Integral) : WriteFloating(array, index, kind, payload.Floating);
        }
    }

    // whether the elements of an array are of a kind, held as bytes of its encoding: an element of an enumeration is a Long.
    internal static bool HoldsBytesOf(VBArrayValue array, ScalarKind kind)
        => array.ElementEncoding != RecordFieldEncoding.None && array.ElementEncoding == ScalarKinds.EncodingOf(kind)
            && ScalarKinds.Of(array.ItemType) == kind;

    // the kind an array holds its elements as bytes of; none for elements held in cells.
    internal static ScalarKind? BytesKindOf(VBArrayValue array) => ScalarKinds.Of(array.ItemType) is { } kind && HoldsBytesOf(array, kind) ? kind : null;

    /// <summary>
    /// An element read or written as a <c>Variant</c>: of an array of <c>Variant</c>s, or of the array a <c>Variant</c> holds, whose elements are of a type
    /// known only when it is found. It is the array, with the element's flat index in <paramref name="index"/>: what <see cref="ReadHeld"/> reads and
    /// <see cref="WriteHeld"/> writes. A field of a scalar type of an element of an array of records is found this way too, and read and written by
    /// <see cref="RecordOperations.ReadElementIntegral"/> and the others.
    /// </summary>
    /// <inheritdoc cref="KeptScalarElement" path="/param[@name='holder' or @name='rank' or @name='first' or @name='second' or @name='third' or @name='index']"/>
    public static object? HeldElement(object? holder, int rank, long first, long second, long third, out int index)
    {
        index = -1;
        if (KnownArray(holder) is not { } array || array.Rank != rank)
        {
            return null;
        }

        Span<int> subscripts = [(int)first, (int)second, (int)third];
        index = array.IndexOf(subscripts[..rank]);
        return index < 0 ? null : array;
    }

    /// <summary>
    /// An element read or written as a <c>Variant</c>, in the array compiled code keeps, as <see cref="HeldElement"/> finds it
    /// (<see cref="KeptScalarElement"/>).
    /// </summary>
    /// <inheritdoc cref="HeldElement"/>
    /// <param name="kept">The array compiled code keeps, with its shape; none until an element is found in it.</param>
    public static object? KeptHeldElement(ref KeptArray kept, object? holder, int rank, long first, long second, long third, out int index)
        => kept.ElementAt(holder, rank, first, second, third, out index);

    /// <summary>
    /// Lets go of the array compiled code keeps unless <paramref name="holder"/> still holds it. For use after a call given an element of it: the call
    /// locks the array (MS-VBAL §5.4.3.3) only until the callee is over, so the <c>Class_Terminate</c> of an object the call's result replaces can
    /// <c>ReDim</c> it.
    /// </summary>
    /// <param name="kept">The array compiled code keeps; none is left as none.</param>
    /// <param name="holder">The cell of the array variable it was found in.</param>
    public static void KeepHeld(ref KeptArray kept, object? holder) => kept.KeepHeld(holder);

    /// <summary>
    /// The value of the element <see cref="HeldElement"/> found, as a <c>Variant</c> holds it: the one the array holds in place
    /// (<see cref="VBArrayValue.TryReadVariantAt"/>); of an element held as bytes, the payload of the array's kind, of the subtype a Variant holds it as
    /// (<see cref="ScalarPayload.HeldByAVariant"/>); of one held in a cell, the payload its <c>Variant</c> holds, or the value of the variable of a scalar
    /// type an element of a <c>ParamArray</c> refers to (MS-VBAL §5.3.1.5).
    /// </summary>
    /// <param name="found">The array <see cref="HeldElement"/> found.</param>
    /// <param name="index">The flat index it found.</param>
    /// <param name="value">The payload read.</param>
    /// <returns>Whether the element holds a payload compiled code reads.</returns>
    public static bool ReadHeld(object found, int index, out VariantPayload value)
    {
        // what HeldElement gives is the array, by construction (and in WriteHeld): the cast is not checked.
        var array = Unsafe.As<VBArrayValue>(found);
        if (array.TryReadVariantAt(index, out var type, out var bits))
        {
            value = new VariantPayload(ScalarPayload.OfBits(type, bits));
            return true;
        }

        return ReadHeldElsewhere(array, index, out value);
    }

    // apart from the read in place, which most are: so is the write.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReadHeldElsewhere(VBArrayValue array, int index, out VariantPayload value)
    {
        if (BytesKindOf(array) is { } kind)
        {
            var read = array.TryReadElementAt(index, array.ElementEncoding, out var integral, out var floating);
            value = new VariantPayload(new ScalarPayload(ScalarKinds.TypeOf(kind), integral, floating).HeldByAVariant());
            return read;
        }

        var element = array.CellAt(index);
        if (element is VariantReferenceBindingHandle { Variable: ScalarCell variable })
        {
            var known = variable.TryRead(out var payload);
            value = new VariantPayload(payload.HeldByAVariant());
            return known;
        }

        return VariantOperations.Read(VariantCellOf(element), out value);
    }

    /// <summary>
    /// Let-assigns <paramref name="value"/> to the element <see cref="HeldElement"/> found (MS-VBAL §5.4.3.8): to one of an array of <c>Variant</c>s, the
    /// value as it is, in place (<see cref="VBArrayValue.TryWriteVariantAt"/>) or in the cell the element has (<see cref="VariantOperations.Write"/>); to
    /// one held as bytes, the value let-coerced to the array's kind, when the conversion is exact (<see cref="VariantOperations.Convert"/>).
    /// </summary>
    /// <param name="found">The array <see cref="HeldElement"/> found.</param>
    /// <param name="index">The flat index it found.</param>
    /// <param name="value">The payload assigned.</param>
    /// <returns>Whether the payload was assigned: when not, the interpreter runs the assignment.</returns>
    public static bool WriteHeld(object found, int index, in VariantPayload value)
    {
        var array = Unsafe.As<VBArrayValue>(found);
        return array.TryWriteVariantAt(index, value.Payload.Type, value.Payload.Bits) || WriteHeldElsewhere(array, index, value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool WriteHeldElsewhere(VBArrayValue array, int index, VariantPayload value)
    {
        if (array.ElementEncoding == RecordFieldEncoding.None)
        {
            return VariantOperations.Write(VariantCellOf(array.CellAt(index)), value);
        }

        return BytesKindOf(array) is { } kind && VariantOperations.Convert(value, kind, out var integral, out var floating)
            && array.TryWriteElementAt(index, array.ElementEncoding, integral, floating);
    }

    /// <summary>
    /// The subtype of the element <see cref="HeldElement"/> found, when the array holds it in place (<see cref="VBArrayValue.TryReadVariantAt"/>): what
    /// <c>VarType</c> says of it (MS-VBAL §6.1.2.7.1.13), from which <c>IsEmpty</c>, <c>IsNull</c> and <c>TypeName</c> answer too. No cell is made of the
    /// element, which a cell would then hold for as long as the array lives.
    /// </summary>
    /// <param name="found">The array <see cref="HeldElement"/> found.</param>
    /// <param name="index">The flat index it found.</param>
    /// <param name="varType">The subtype, as <c>VarType</c> returns it.</param>
    /// <returns><see langword="false"/> when the element is not held in place: it is read in its cell (<see cref="HeldVariantCell"/>).</returns>
    public static bool HeldSubtype(object found, int index, out long varType)
    {
        if (Unsafe.As<VBArrayValue>(found).TryReadVariantAt(index, out var type, out _))
        {
            varType = (long)type.VarType();
            return true;
        }

        varType = 0;
        return false;
    }

    /// <summary>
    /// The cell of the element <see cref="HeldElement"/> found, as <see cref="VariantElement"/> finds it: of an element <see cref="HeldSubtype"/> does not
    /// read in place.
    /// </summary>
    /// <param name="found">The array <see cref="HeldElement"/> found.</param>
    /// <param name="index">The flat index it found.</param>
    public static object? HeldVariantCell(object found, int index) => VariantCellOf(Unsafe.As<VBArrayValue>(found).CellAt(index));

    /// <summary>
    /// The text of the element <see cref="HeldElement"/> found, of which <see cref="ReadHeld"/> read no payload: what its <c>Variant</c> holds
    /// (<see cref="VariantOperations.ReadText"/>), or the text of an element of an array of <c>String</c>s a <c>Variant</c> holds
    /// (<see cref="StringOperations.TryRead(object?, out string?)"/>).
    /// </summary>
    /// <param name="found">The array <see cref="HeldElement"/> found.</param>
    /// <param name="index">The flat index it found.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <returns><see langword="false"/> when the interpreter let-coerces the element.</returns>
    public static bool ElementText(object found, int index, out string? text)
    {
        var element = Unsafe.As<VBArrayValue>(found).CellAt(index);
        return VariantCellOf(element) is { } cell ? VariantOperations.ReadText(cell, out text) : StringOperations.TryRead(element, out text);
    }

    /// <summary>
    /// <c>TypeName</c> of a Variant of the subtype <see cref="HeldSubtype"/> read (MS-VBAL §6.1.2.7.1.12), as <see cref="VariantOperations.TypeName"/>
    /// names it.
    /// </summary>
    /// <param name="varType">The subtype.</param>
    public static string HeldTypeName(long varType) => StdInformation.NameOf((VBVarType)varType);

    /// <summary>
    /// The cell of an element of an array of <c>Variant</c>s (<see cref="ScalarElement"/>), when it is a Variant's cell, or refers to a <c>Variant</c>
    /// variable's: what <see cref="VariantOperations.Read"/> and the others read and write.
    /// </summary>
    public static object? VariantElement(object? holder, int rank, long first, long second, long third)
        => VariantCellOf(ElementOf(holder, rank, first, second, third));

    /// <summary>
    /// The cell of an element of an array of <c>String</c>s of variable length or of objects (<see cref="ScalarElement"/>). <see cref="StringOperations"/>
    /// reads and writes the text of a <c>String</c>'s. <see cref="ObjectOperations"/> reads the reference of an object's: <c>Nothing</c>, of an element no
    /// object was ever <c>Set</c> to. One that holds neither declines there.
    /// </summary>
    public static object? ElementCell(object? holder, int rank, long first, long second, long third)
        => ElementOf(holder, rank, first, second, third);

    /// <summary>
    /// The array compiled code keeps (<see cref="KeptArray"/>) and the flat index of an element of it, as <see cref="ScalarElement"/> finds them in the
    /// array held in <paramref name="holder"/>: the array is found in the holder the first time, and kept with its shape until compiled code lets go of it.
    /// </summary>
    /// <param name="kept">The array compiled code keeps, with its shape; none until an element is found in it.</param>
    /// <param name="holder">What holds the array, as <see cref="ScalarElement"/> is given it.</param>
    /// <param name="kind">The kind of the payload the element holds.</param>
    /// <param name="rank">How many of the subscripts there are.</param>
    /// <param name="first">The first subscript.</param>
    /// <param name="second">The second subscript, when there is one.</param>
    /// <param name="third">The third subscript, when there is one.</param>
    /// <param name="index">The element's flat index; -1 when there is none.</param>
    public static object? KeptScalarElement(ref KeptArray kept, object? holder, ScalarKind kind, int rank, long first, long second, long third, out int index)
        => kept.BytesAt(holder, kind, rank, first, second, third, out index);

    /// <summary>
    /// The cell of an element of an array of <c>Variant</c>s compiled code keeps, as <see cref="VariantElement"/> finds it (<see cref="KeptScalarElement"/>).
    /// </summary>
    /// <inheritdoc cref="KeptScalarElement" path="/param"/>
    public static object? KeptVariantElement(ref KeptArray kept, object? holder, int rank, long first, long second, long third)
        => VariantCellOf(kept.CellAt(holder, rank, first, second, third));

    /// <summary>
    /// The cell of an element of an array of <c>String</c>s or of objects compiled code keeps, as <see cref="ElementCell"/> finds it
    /// (<see cref="KeptScalarElement"/>).
    /// </summary>
    /// <inheritdoc cref="KeptScalarElement" path="/param"/>
    public static object? KeptElementCell(ref KeptArray kept, object? holder, int rank, long first, long second, long third)
        => kept.CellAt(holder, rank, first, second, third);

    /// <summary>
    /// <c>LBound</c> or <c>UBound</c> of a dimension of an array compiled code keeps, as <see cref="Bound"/> reads it (<see cref="KeptScalarElement"/>).
    /// </summary>
    /// <param name="kept">The array compiled code keeps, with its shape.</param>
    /// <param name="holder">What holds the array.</param>
    /// <param name="upper">Whether it is the upper bound.</param>
    /// <param name="dimension">The dimension, counted from 1.</param>
    /// <param name="bound">The bound.</param>
    /// <returns><see langword="false"/> when it is the interpreter's, as <see cref="Bound"/> says.</returns>
    public static bool KeptBound(ref KeptArray kept, object? holder, bool upper, long dimension, out long bound)
        => kept.TryBound(holder, upper, dimension, out bound);

    // an element of an array of Variants, in the cell compiled code reads a Variant in: its own, or the variable's a param array element refers to, which is
    // read and written as the variable is.
    private static object? VariantCellOf(IBindingHandle? element) => element switch
    {
        VariantCell cell => cell,
        VariantReferenceBindingHandle { DeclaredType: VBVariantType, Variable: VariantCell variable } => variable,
        _ => null,
    };

    /// <summary>
    /// <c>LBound</c> (<paramref name="upper"/> <see langword="false"/>) or <c>UBound</c> of the dimension <paramref name="dimension"/>, counted from 1, of the
    /// array held in <paramref name="holder"/> (MS-VBAL §3.3.5.2), as <c>ArrayBoundRuntimeSemantics</c> reads it.
    /// </summary>
    /// <returns><see langword="false"/> when it is the interpreter's: the array is not known, or has no such dimension (error 9).</returns>
    public static bool Bound(object? holder, bool upper, long dimension, out long bound)
    {
        bound = 0;
        if (KnownArray(holder) is not { } array
            || dimension is < int.MinValue or > int.MaxValue
            || !ArrayBoundRuntimeSemantics.TryBoundOf(array, upper ? ArrayBoundKind.Upper : ArrayBoundKind.Lower, (int)dimension, out var found))
        {
            return false;
        }

        bound = found;
        return true;
    }

    // the array a holder holds, known: the cell of an array variable, the array an array field of a record is (RecordOperations.ArrayField), or the array
    // the cell of a Variant holds. Each operation given a holder that holds none declines; compiled code keeps what it finds, with its shape (KeptArray).
    internal static VBArrayValue? KnownArray(object? holder)
        => RuntimeExpressionEvaluator.KnownArrayOf(holder as IBindingHandle)
            ?? (holder is VBArrayValue { IsIndeterminate: false } field ? field
                : holder is VariantCell { IsKnown: true, Value: VBRuntimeVariantValue { WrappedValue: VBArrayValue { IsIndeterminate: false } held } } ? held : null);

    // the cell at the subscripts (MS-VBAL §5.6.13), in the order VBArrayValue.IndexOf numbers them: none outside a dimension, or of an array of another rank.
    private static IBindingHandle? ElementOf(object? holder, int rank, long first, long second, long third)
    {
        if (KnownArray(holder) is not { } array || array.Rank != rank)
        {
            return null;
        }

        // a subscript is a Long, which an int holds.
        Span<int> subscripts = [(int)first, (int)second, (int)third];
        return array.CellAt(array.IndexOf(subscripts[..rank]));
    }
}
