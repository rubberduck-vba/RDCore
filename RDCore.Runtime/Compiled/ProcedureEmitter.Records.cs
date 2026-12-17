using System.Reflection.Emit;

namespace RDCore.Runtime.Compiled;

/// <remarks>
/// A record parameter or variable is a local holding its holder, the cell its frame holds it in, found as the activation begins and again
/// wherever the activation goes on after the interpreter ran an instruction, as an object's cell is. Each access of a field finds the record the holder holds
/// then, and the field in it (<see cref="RecordOperations"/>): nothing is held of the record itself, so nothing is written into the frame or read back of it.
/// A record that is a field of Me or of a module is held by the field's own cell, which is found and found again as any field's is.
/// </remarks>
internal sealed partial class ProcedureEmitter
{
    private static readonly Type Records = typeof(RecordOperations);

    // the record slots, each by the local its holder is held in.
    private readonly Dictionary<int, LocalBuilder> _records = [];

    // a record field's holder is its cell, which the field's own (EmitFieldCell) finds and finds again.
    private void DeclareRecords()
    {
        foreach (var slot in _analysis.RecordSlots)
        {
            _records[slot] = _cells.TryGetValue(slot, out var held) ? held : _il.DeclareLocal(typeof(object));
        }

        foreach (var holder in _analysis.BlockHolders)
        {
            _records[holder] = _il.DeclareLocal(typeof(object));
        }
    }

    // each record's holder, at the entry or found again (EmitSlotCells): a variable's cell, or the record of a block the interpreter opened.
    private void EmitRecordHolders(Label? unread)
    {
        EmitSlotCells(_records.Where(record => record.Key >= 0 && !_analysis.FieldSlots.Contains(record.Key)), nameof(CompiledActivation.RecordCellOf), unread);
        EmitSlotCells(_records.Where(record => record.Key < 0), nameof(CompiledActivation.RecordOfBlock), unread);
    }

    // the cell of the record or array variable a call gives by reference, onto the stack: its holder, null when the frame holds it in no cell compiled code
    // reads.
    private void LoadAliasCell(AliasReferenceNode alias) => _il.Emit(OpCodes.Ldloc, alias.IsArray ? _arrays[alias.Slot] : _records[alias.Slot]);

    // the holder of the record a path starts at, in a local: a record slot's or a record block's; or the cell of the element of an array the record is, its
    // subscripts evaluated and the element found now (EmitElementCellOf) - none outside its dimension, which holds no record.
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
    // scalar type, of a record in a record too, is read and written in the holder's record, with no view made of the records between.
    private void LoadPlaceOf(FieldPath field, LocalBuilder holder)
    {
        _il.Emit(OpCodes.Ldloc, holder);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.RecordIn))!);
        _il.Emit(OpCodes.Ldc_I4, field.Place);
    }

    // a field of a scalar type, read into a local of its kind; one that holds no payload of it goes to failure.
    private Operand EmitField(FieldNode field, Label failure)
    {
        var read = _il.DeclareLocal(ClrTypeOf(field.Kind));
        LoadPlaceOf(field.Field, HolderOf(field.Field, failure));
        _il.Emit(OpCodes.Ldc_I4, (int)field.Kind);
        _il.Emit(OpCodes.Ldloca, read);
        _il.Emit(OpCodes.Call, Records.GetMethod(ScalarKinds.IsIntegral(field.Kind) ? nameof(RecordOperations.ReadIntegral) : nameof(RecordOperations.ReadFloating))!);
        _il.Emit(OpCodes.Brfalse, Fail(failure));
        return new Operand(read, 0, 0);
    }

    // a Let of a field of a scalar type: the value evaluated first, as the interpreter evaluates it before the record (AssignField), then written. After a
    // call inside the value, a Let the interpreter runs is given what was evaluated (Fail): the call is not made again.
    private void EmitFieldLet(FieldLetStep let)
    {
        var failure = FailureAt(let.Offset);
        var value = EmitPayload(let.Value, failure);
        LoadPlaceOf(let.Field, HolderOf(let.Field, failure));
        _il.Emit(OpCodes.Ldc_I4, (int)let.Value.Kind);
        Load(value, let.Value.Kind);
        _il.Emit(OpCodes.Call, Records.GetMethod(ScalarKinds.IsIntegral(let.Value.Kind) ? nameof(RecordOperations.WriteIntegral) : nameof(RecordOperations.WriteFloating))!);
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

    // the cell an object field of a record holds its object in, in a local: none when there is no record, which ObjectOperations reads no reference in.
    private LocalBuilder EmitObjectFieldCell(FieldPath field, Label failure)
    {
        var cell = _il.DeclareLocal(typeof(object));
        LoadRecordOf(field, HolderOf(field, failure));
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.ObjectField))!);
        _il.Emit(OpCodes.Stloc, cell);
        return cell;
    }

    // CompiledActivation.TrySetField of the record that holds the field, given the cell of what it is Set to, or Nothing: a Set it declines is the
    // interpreter's alone, and compiled code goes on after it, as after a Set of a variable (EmitSet).
    private void EmitFieldSet(FieldSetStep set)
    {
        var failure = RecoverAt(set.Offset);
        var source = set.Source is { } given ? EmitObjectOperand(given, failure) : null;
        var holder = HolderOf(set.Field, failure);
        _il.Emit(OpCodes.Ldarg_0);
        LoadRecordOf(set.Field, holder);
        if (source is not null)
        {
            _il.Emit(OpCodes.Ldloc, source);
            _il.Emit(OpCodes.Ldc_I4_0);
        }
        else
        {
            _il.Emit(OpCodes.Ldnull);
            _il.Emit(OpCodes.Ldc_I4_1);
        }

        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TrySetField))!);
        _il.Emit(OpCodes.Brfalse, failure);
    }

    // CompiledActivation.TrySet of a variable, or TrySetResult, given the cell an object field of a record holds its object in, as EmitSet gives them a
    // variable's: a Set it declines is the interpreter's alone, and compiled code goes on after it.
    private void EmitSetFromField(FieldSourceSetStep set)
    {
        var source = EmitObjectFieldCell(set.Source, RecoverAt(set.Offset));
        _il.Emit(OpCodes.Ldarg_0);
        if (set.Target != SetStep.Result)
        {
            _il.Emit(OpCodes.Ldc_I4, set.Target);
            _il.Emit(OpCodes.Ldloc, _objects[set.Target]);
        }

        _il.Emit(OpCodes.Ldloc, source);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Call, Activation.GetMethod(set.Target == SetStep.Result ? nameof(CompiledActivation.TrySetResult) : nameof(CompiledActivation.TrySet))!);
        _il.Emit(OpCodes.Brfalse, RecoverAt(set.Offset));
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
        _il.Emit(OpCodes.Brfalse, failure);
    }
}
