using System.Reflection;
using System.Reflection.Emit;
using RDCore.SDK.Model.Values.Intrinsic;

namespace RDCore.Runtime.Compiled;

/// <remarks>
/// A record parameter or variable is a local holding its holder, the cell its frame holds it in, found as the activation begins and again
/// wherever the activation goes on after the interpreter ran an instruction, as an object's cell is. A field is read and written in the record the holder holds
/// (<see cref="RecordOperations"/>). The first access of a scalar field keeps that record, and later accesses of scalar fields use it without reading the
/// holder; an access of any other field finds the record in the holder each time. What is kept is the record itself, so nothing is written into the frame or
/// read back of it. A record that is a field of Me or of a module is held by the field's own cell, which is found and found again as any field's is; its record
/// is not kept. The holder of a <c>With</c> block of an element is the element's record itself.
/// </remarks>
internal sealed partial class ProcedureEmitter
{
    private static readonly Type Records = typeof(RecordOperations);

    // the record slots, each by the local its holder is held in.
    private readonly Dictionary<int, LocalBuilder> _records = [];

    // the record each variable or parameter holds, null until a scalar field is found in it. It is never found again: a variable holds one record for as long
    // as an activation that names it runs, and whatever assigns the variable writes in that record (SymbolAddressTable.TryLetRecordInPlace). Anything that
    // stored another record in its cell instead would not be seen here. A record field's is not kept: its holder may be bytes, whose cell is made when
    // something asks for it (RecordBytes).
    private readonly Dictionary<int, LocalBuilder> _keptRecords = [];

    // a record field's holder is its cell, which the field's own (EmitFieldCell) finds and finds again.
    private void DeclareRecords()
    {
        foreach (var slot in _analysis.RecordSlots)
        {
            _records[slot] = _cells.TryGetValue(slot, out var held) ? held : _il.DeclareLocal(typeof(object));
        }

        foreach (var holder in _analysis.BlockHolders)
        {
            _records[holder] = _il.DeclareLocal(typeof(VBUserDefinedTypeValue));
        }

        foreach (var slot in _analysis.RecordSlots.Where(slot => !_analysis.FieldSlots.Contains(slot)))
        {
            _keptRecords[slot] = _il.DeclareLocal(typeof(VBUserDefinedTypeValue));
        }
    }

    // each record's holder, at the entry or found again (EmitSlotCells): a variable's cell, or the record of a block the interpreter opened.
    private void EmitRecordHolders(Label? unread)
    {
        EmitSlotCells(_records.Where(record => record.Key >= 0 && !_analysis.FieldSlots.Contains(record.Key)), nameof(CompiledActivation.RecordCellOf), unread);
        EmitSlotCells(_records.Where(record => record.Key < 0), nameof(CompiledActivation.RecordOfBlock), unread, typeof(VBUserDefinedTypeValue));
    }

    // the cell of the record or array variable a call gives by reference, onto the stack: its holder, null when it is held in no cell compiled code reads.
    // A record field of Me can be held as its bytes: its cell is made of them (CompiledActivation.AliasCellOf).
    private void LoadAliasCell(AliasReferenceNode alias)
    {
        _il.Emit(OpCodes.Ldloc, alias.IsArray ? _arrays[alias.Slot] : _records[alias.Slot]);
        if (!alias.IsArray && _analysis.FieldSlots.Contains(alias.Slot))
        {
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.AliasCellOf))!);
        }
    }

    // the record of the variable a call gives by reference, onto the stack, null when there is none: the one compiled code keeps, or the one its cell holds.
    private void LoadRecordGiven(AliasReferenceNode alias)
    {
        if (_keptRecords.TryGetValue(alias.Slot, out var kept))
        {
            LoadKeptRecord(kept, _records[alias.Slot]);
            return;
        }

        LoadAliasCell(alias);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.RecordIn))!);
    }

    // the record kept for a variable, onto the stack, found in its holder when none is kept yet.
    private void LoadKeptRecord(LocalBuilder kept, LocalBuilder holder)
    {
        var found = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, kept);
        _il.Emit(OpCodes.Brtrue, found);
        _il.Emit(OpCodes.Ldloc, holder);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.RecordIn))!);
        _il.Emit(OpCodes.Isinst, typeof(VBUserDefinedTypeValue));
        _il.Emit(OpCodes.Stloc, kept);
        _il.MarkLabel(found);
        _il.Emit(OpCodes.Ldloc, kept);
    }

    // the holder a path starts at, in a local: a record slot's or a record block's; or the cell of the element of an array the record, or the object, is in,
    // its subscripts evaluated and the element found now (EmitElementCellOf) - none outside its dimension, which holds no record.
    private LocalBuilder HolderOf(FieldPath field, Label failure) => field.Subscripts is { } subscripts
        ? EmitElementCellOf(field.Holder, subscripts, nameof(ArrayOperations.ElementCell), null, failure, orNone: true)
        : _records[field.Holder];

    // the record whose field a path names, onto the stack: the one its holder (HolderOf) holds, then each field of it that is a record, in turn. Null when
    // there is none, which each operation of a field declines.
    private void LoadRecordOf(FieldPath field, LocalBuilder holder)
    {
        _il.Emit(OpCodes.Ldloc, holder);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.RecordIn))!);
        for (var level = 0; level < field.Indexes.Length - 1; level++)
        {
            _il.Emit(OpCodes.Ldc_I4, field.Indexes[level]);
            _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.FieldRecord))!);
        }

        _il.Emit(OpCodes.Ldc_I4, field.Indexes[^1]);
    }

    // the record its holder holds, onto the stack, then the place of the field the path names in it, folded as the procedure is compiled: a field of a
    // scalar type, of a record in a record too, is read and written in the holder's record, with no view made of the records between. A block's holder is
    // the record itself. A variable's record is the one compiled code keeps, found in the holder when none is kept yet. A record field's is found in its
    // holder at each access, as the record or its bytes (PlacesIn). The type the record is loaded as is returned: each operation of a scalar field has an
    // overload for it (FieldOperation).
    private Type LoadPlaceOf(FieldPath field, LocalBuilder holder)
    {
        var record = typeof(VBUserDefinedTypeValue);
        if (_keptRecords.TryGetValue(field.Holder, out var kept))
        {
            LoadKeptRecord(kept, holder);
        }
        else
        {
            _il.Emit(OpCodes.Ldloc, holder);
            if (holder.LocalType != record)
            {
                _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.PlacesIn))!);
                record = typeof(object);
            }
        }

        _il.Emit(OpCodes.Ldc_I4, field.Place);
        return record;
    }

    // the operation of RecordOperations of a scalar field of a record loaded as the type given (LoadPlaceOf), and of a payload of the type given.
    private static MethodInfo FieldOperation(string name, Type record, Type payload)
        => Records.GetMethod(name, [record, typeof(int), typeof(ScalarKind), payload])!;

    // what a scalar field of a path is read and written in, onto the stack, then the field's place: for a field of an element of an array, the array and the
    // element's flat index, found as ArrayOperations.HeldElement finds them, with no cell made of the element (RecordOperations.ReadElementIntegral and the
    // others); for any other field, the record its holder holds (LoadPlaceOf). The type the record is loaded as is returned; none for a field of an element.
    private Type? LoadScalarFieldOf(FieldPath field, Label failure)
    {
        if (field.Subscripts is not { } subscripts)
        {
            return LoadPlaceOf(field, HolderOf(field, failure));
        }

        var array = EmitElementOf(field.Holder, subscripts, nameof(ArrayOperations.HeldElement), null, failure, orNone: true, out var index);
        _il.Emit(OpCodes.Ldloc, array);
        _il.Emit(OpCodes.Ldloc, index!);
        _il.Emit(OpCodes.Ldc_I4, field.Place);
        return null;
    }

    // a field of a scalar type, read into a local of its kind; one that holds no payload of it goes to failure.
    // The bare form of a procedure read it as it began (EmitRecordFields).
    private Operand EmitField(FieldNode field, Label failure)
    {
        if (_isBare)
        {
            return new Operand(_bareFields[(field.Field.Holder, field.Field.Place)].Value, 0, 0);
        }

        var read = _il.DeclareLocal(ClrTypeOf(field.Kind));
        var record = LoadScalarFieldOf(field.Field, failure);
        _il.Emit(OpCodes.Ldc_I4, (int)field.Kind);
        _il.Emit(OpCodes.Ldloca, read);
        var integral = ScalarKinds.IsIntegral(field.Kind);
        _il.Emit(OpCodes.Call, record is null
            ? Records.GetMethod(integral ? nameof(RecordOperations.ReadElementIntegral) : nameof(RecordOperations.ReadElementFloating))!
            : FieldOperation(integral ? nameof(RecordOperations.ReadIntegral) : nameof(RecordOperations.ReadFloating), record, read.LocalType.MakeByRefType()));
        _il.Emit(OpCodes.Brfalse, Fail(failure));
        return new Operand(read, 0, 0);
    }

    // a Let of a field of a scalar type: the value evaluated first, as the interpreter evaluates it before the record (AssignField), then written. After a
    // call inside the value, a Let the interpreter runs is given what was evaluated (Fail): the call is not made again.
    private void EmitFieldLet(FieldLetStep let)
    {
        if (_isBare)
        {
            EmitBareFieldLet(let);
            return;
        }

        var failure = FailureAt(let.Offset);
        var value = EmitPayload(let.Value, FailureOf(let.Value, let.Offset));
        var record = LoadScalarFieldOf(let.Field, failure);
        _il.Emit(OpCodes.Ldc_I4, (int)let.Value.Kind);
        Load(value, let.Value.Kind);
        var integral = ScalarKinds.IsIntegral(let.Value.Kind);
        _il.Emit(OpCodes.Call, record is null
            ? Records.GetMethod(integral ? nameof(RecordOperations.WriteElementIntegral) : nameof(RecordOperations.WriteElementFloating))!
            : FieldOperation(integral ? nameof(RecordOperations.WriteIntegral) : nameof(RecordOperations.WriteFloating), record, ClrTypeOf(let.Value.Kind)));
        _il.Emit(OpCodes.Brfalse, Fail(failure));
    }

    // a Variant field, read into result; one that holds no payload goes to failure.
    private void EmitVariantField(VariantFieldNode field, LocalBuilder result, Label failure)
    {
        LoadRecordOf(field.Field, HolderOf(field.Field, failure));
        _il.Emit(OpCodes.Ldloca, result);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.ReadVariant))!);
        _il.Emit(OpCodes.Brfalse, failure);
    }

    // the cell an object field of a record, or an element of an array of objects, holds its object in, in a local: none when there is no record, or no such
    // element, which ObjectOperations reads no reference in.
    private LocalBuilder EmitObjectFieldCell(FieldPath place, Label failure)
    {
        var holder = HolderOf(place, failure);
        if (place.IsElement)
        {
            return holder;
        }

        var cell = _il.DeclareLocal(typeof(object));
        LoadRecordOf(place, holder);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.ObjectField))!);
        _il.Emit(OpCodes.Stloc, cell);
        return cell;
    }

    // a Let of a Variant field: what the Variant held decides it, as a Variant variable's (VariantLetStep) - over an object, the interpreter runs it alone.
    private void EmitVariantFieldLet(VariantFieldLetStep let)
    {
        var failure = RecoverAt(let.Offset);
        var value = _il.DeclareLocal(typeof(VariantPayload));
        EmitVariantInto(let.Value, value, failure);
        LoadRecordOf(let.Field, HolderOf(let.Field, failure));
        _il.Emit(OpCodes.Ldloc, value);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.WriteVariant))!);
        _il.Emit(OpCodes.Brfalse, Fail(failure));
    }

    // a Let of a whole record: the source found first, as the interpreter evaluates the value before the target, then the target, then the copy
    // (CompiledActivation.TryLetRecord). An element outside its array (error 9), and a record it declines, is the interpreter's alone, and compiled code
    // goes on after it.
    private void EmitRecordLet(RecordLetStep let)
    {
        var failure = RecoverAt(let.Offset);
        if (!let.Counts && (let.Source.Subscripts is not null || let.Target.Subscripts is not null))
        {
            EmitRecordElementLet(let, failure);
            return;
        }

        var source = HolderOf(let.Source, failure);
        var target = HolderOf(let.Target, failure);

        // the objects the target held are let go of.
        if (let.Counts)
        {
            EmitOpenElementBlocks(let.Offset);
        }

        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldloc, target);
        _il.Emit(OpCodes.Ldloc, source);
        _il.Emit(let.Counts ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryLetRecord))!);
        _il.Emit(OpCodes.Brfalse, failure);
    }

    // a Let of a whole record into or out of an element, of a type whose records hold no object, which no reference count asks for: an element end is its
    // array and flat index (ArrayOperations.HeldElement), with no cell made of the element (CompiledActivation.TryLetRecordElement). The source end is found
    // before the target end, as HolderOf finds them, so error 9 comes from the same end.
    private void EmitRecordElementLet(RecordLetStep let, Label failure)
    {
        var (source, sourceIndex) = RecordEndOf(let.Source, failure);
        var (target, targetIndex) = RecordEndOf(let.Target, failure);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldloc, target);
        if (targetIndex is not null)
        {
            _il.Emit(OpCodes.Ldloc, targetIndex);
        }

        _il.Emit(OpCodes.Ldloc, source);
        if (sourceIndex is not null)
        {
            _il.Emit(OpCodes.Ldloc, sourceIndex);
        }

        Type[] parameters = (targetIndex, sourceIndex) switch
        {
            (null, _) => [typeof(object), typeof(object), typeof(int)],
            (_, null) => [typeof(object), typeof(int), typeof(object)],
            _ => [typeof(object), typeof(int), typeof(object), typeof(int)],
        };
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryLetRecordElement), parameters)!);
        _il.Emit(OpCodes.Brfalse, failure);
    }

    // one end of a record let in locals: an element's array and its flat index, none outside its dimension, which TryLetRecordElement declines; or a record
    // slot's holder.
    private (LocalBuilder Holder, LocalBuilder? Index) RecordEndOf(FieldPath end, Label failure)
    {
        if (end.Subscripts is not { } subscripts)
        {
            return (_records[end.Holder], null);
        }

        var array = EmitElementOf(end.Holder, subscripts, nameof(ArrayOperations.HeldElement), null, failure, orNone: true, out var index);
        return (array, index);
    }

    // a String field, read into text; one that holds no known text goes to failure.
    private void EmitFieldText(FieldTextNode field, LocalBuilder text, Label failure)
    {
        LoadRecordOf(field.Field, HolderOf(field.Field, failure));
        _il.Emit(OpCodes.Ldloca, text);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.ReadText))!);
        _il.Emit(OpCodes.Brfalse, failure);
    }

    // a Let of a String field: the text evaluated first, as the interpreter evaluates it before the record (AssignField), then written as it is, as a String
    // variable's (TextLetStep). A field compiled code neither reads nor writes is the interpreter's.
    private void EmitFieldTextLet(FieldTextLetStep let)
    {
        var failure = RecoverAt(let.Offset);
        var text = EmitTextInto(let.Value, failure);
        LoadRecordOf(let.Field, HolderOf(let.Field, failure));
        _il.Emit(OpCodes.Ldloc, text);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.WriteText))!);
        _il.Emit(OpCodes.Brfalse, Fail(failure));
    }
}
