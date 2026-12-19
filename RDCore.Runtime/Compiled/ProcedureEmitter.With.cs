using System.Reflection.Emit;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a With block.
internal sealed partial class ProcedureEmitter
{
    // CompiledActivation.TryWith of the cell the object is held in: a With it declines is the interpreter's alone, and compiled code goes on after it. A With
    // of what a call returns makes the call first (EmitObjectCall), and one of a New makes the object first (EmitNew): one it declines after is the
    // interpreter's with the object known (Fail), which does not make the call, or the object, again. A With of a variable declared As New that holds Nothing
    // is the interpreter's alone too, which makes the object (WithStep.MakesObject).
    private void EmitWith(WithStep with)
    {
        // the With of an element compiled code does not find is the interpreter's, run as a support call, which opens the block in the frame; its record,
        // the block's holder, is found there as each holder is found again after it (CompiledActivation.RecordOfBlock).
        if (with.Record is { IsBlock: true } block)
        {
            if (with.Element is { } element)
            {
                EmitElementWith(with.Offset, block.Holder, element);
                return;
            }

            EmitSupportCall(new SupportCallStep(with.Offset));
            return;
        }

        var failure = RecoverAt(with.Offset);
        if (with.Record is { } record)
        {
            EmitRecordWith(with.Offset, record, failure);
            return;
        }

        var source = with.SourceCall is { } call ? EmitObjectCall(call, FailureAt(with.Offset))
            : with.SourceNew is { } made ? EmitNew(made)
            : EmitObjectOperand(with.Source!, failure);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, with.Offset);
        _il.Emit(OpCodes.Ldloc, source);
        _il.Emit(with.MakesObject ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryWith))!);
        _il.Emit(OpCodes.Brfalse, Fail(failure));
    }

    // CompiledActivation.TryWithRecord of the record the path names (the holder's record, or a field of it that is a record) in the block of the holder's
    // record: a With it declines is the interpreter's alone, and compiled code goes on after it.
    private void EmitRecordWith(int offset, FieldPath record, Label failure)
    {
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, offset);
        _il.Emit(OpCodes.Ldloc, _records[record.Holder]);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.RecordIn))!);
        foreach (var index in record.Indexes)
        {
            _il.Emit(OpCodes.Ldc_I4, index);
            _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.FieldRecord))!);
        }

        _il.Emit(OpCodes.Ldloc, _records[record.Holder]);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.RecordIn))!);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryWithRecord))!);
        _il.Emit(OpCodes.Brfalse, failure);
    }

    // CompiledActivation.TryWithElement of the element of an array variable a record block is of, found as `a(i).X` finds it (HolderOf): its subscripts
    // evaluated once, here. One outside its dimension (error 9), and a With it declines, is the interpreter's alone, and compiled code goes on after it. The
    // block's holder is the element's record from here on, as the frame's block holds it (CompiledActivation.RecordOfBlock).
    private void EmitElementWith(int offset, int holder, FieldPath element)
    {
        var failure = RecoverAt(offset);
        var cell = EmitElementCellOf(element.Holder, element.Subscripts!, nameof(ArrayOperations.ElementCell), null, failure);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, offset);
        _il.Emit(OpCodes.Ldloc, cell);
        LoadArrayHolder(element.Holder, failure);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryWithElement))!);
        _il.Emit(OpCodes.Brfalse, failure);
        _il.Emit(OpCodes.Ldloc, cell);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.RecordIn))!);
        _il.Emit(OpCodes.Stloc, _records[holder]);
    }

    // CompiledActivation.TryEndWith: an End With it declines is the interpreter's alone, and compiled code goes on after it.
    private void EmitEndWith(EndWithStep endWith)
    {
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, endWith.Opener);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryEndWith))!);
        _il.Emit(OpCodes.Brfalse, RecoverAt(endWith.Offset));
    }
}
