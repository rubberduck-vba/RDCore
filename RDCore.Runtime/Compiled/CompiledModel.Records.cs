using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Intrinsic;
using System.Collections.Immutable;

namespace RDCore.Runtime.Compiled;

// a field of a record of the activation: the slot of the record's holder - the cell its frame holds the record in - and the field's
// position in declaration order at each level, a record's field that is a record itself first. Root is the type the holder's record is declared as. The
// holder of a record block whose With the interpreter runs (an element's) is the block's record itself, numbered ~opener (IsBlock). The holder of a record
// that is an element of an array is the element's cell: Holder is then the number of the array (CompiledArray.Slot), and Subscripts the element's. A path to an
// object may end there: an element of an array of objects is one with no field (IsElement), and no Root.
internal sealed record class FieldPath(int Holder, ImmutableArray<int> Indexes, VBUserDefinedType? Root)
{
    // the subscripts of the element the path starts at, each let-coerced to a Long; none for a path from a record a cell holds. None of them runs code
    // (ProcedureAnalysis.ElementPathOf), and a field a call may change is the interpreter's whatever its subscripts are (ReadAndPassed): the walk of what a
    // step is made of (ChildrenOf) leaves them out.
    public IReadOnlyList<PayloadNode>? Subscripts { get; init; }

    // whether the holder is the record of a block the interpreter opened (CompiledActivation.RecordOfBlock), not a slot.
    public bool IsBlock => Subscripts is null && Holder < 0;

    // whether the path is an element of an array of objects itself, and not a field.
    public bool IsElement => Subscripts is not null && Indexes.IsEmpty;

    // whether two paths name the same field: an array field found through one is the array found through the other.
    public bool NamesTheSameAs(FieldPath other) => Holder == other.Holder && Indexes.SequenceEqual(other.Indexes)
        && (Subscripts is { } subscripts ? other.Subscripts is { } others && subscripts.SequenceEqual(others) : other.Subscripts is null);

    // the field's place in the holder's record, which a field of a record it nests is read and written at in the same block, with no view made of the
    // records between (VBUserDefinedTypeValue.TryReadBytesField); -1 for a path that names no field of Root.
    public int Place => RecordShape.Of(Root!).PlaceOf(Indexes.AsSpan());
}

// a field of a record of a scalar type, read where the record holds it (RecordOperations).
internal sealed record class FieldNode(FieldPath Field, ScalarKind Kind) : PayloadNode(Kind);

// a Variant field of a record, read where the record holds it.
internal sealed record class VariantFieldNode(FieldPath Field) : VariantNode;

// a String field of a record of variable length, read where the record holds it (RecordOperations.ReadText).
internal sealed record class FieldTextNode(FieldPath Field) : TextNode;

// an object field of a record, or an element of an array of objects, as an operand of Is, TypeOf or a Set, or as the object of a With: the cell the record or
// the array holds its object in (RecordOperations.ObjectField, ArrayOperations.ElementCell).
internal sealed record class ObjectFieldNode(FieldPath Field) : ObjectOperand;

// a Let of a field of a record of a scalar type: the value, let-coerced to its kind, written where the record holds it.
internal sealed record class FieldLetStep(int Offset, FieldPath Field, PayloadNode Value) : CompiledStep(Offset);

// a Let of a Variant field of a record: the value, of its own subtype, written where the record holds it.
internal sealed record class VariantFieldLetStep(int Offset, FieldPath Field, VariantNode Value) : CompiledStep(Offset);

// a Let of a String field of a record of variable length: the text, as it is, written where the record holds it (RecordOperations.WriteText).
internal sealed record class FieldTextLetStep(int Offset, FieldPath Field, TextNode Value) : CompiledStep(Offset);

// a Let of a whole record (MS-VBAL §5.4.3.8, §5.5.1.2.8): a record variable, or an element of an array of records (IsElement), let a copy of another of its
// type, written where the target's record is (CompiledActivation.TryLetRecord). Counts: whether the type can hold an object, whose references the Let counts.
internal sealed record class RecordLetStep(int Offset, FieldPath Target, FieldPath Source, bool Counts) : CompiledStep(Offset);
