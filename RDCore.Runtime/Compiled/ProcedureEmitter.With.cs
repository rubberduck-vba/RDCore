using System.Reflection.Emit;
using RDCore.SDK.Model.Values.Intrinsic;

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

    // the record blocks whose With compiled code ran without opening them (CompiledActivation.DefersRecordBlock), by the offset of their With: the subject,
    // whether the With deferred it (Pending, until the End With), and whether it was opened since (Opened) - before the interpreter was given the activation
    // (EmitOpenDeferredBlocks), or by the With itself, under a debugger.
    private readonly Dictionary<int, (FieldPath Record, LocalBuilder Pending, LocalBuilder Opened)> _deferredBlocks = [];

    // the With of a record compiled code finds: the block is left unopened, and its fields read and written in the subject, while nothing but compiled code
    // runs in it (CompiledActivation.DefersRecordBlock); opened by CompiledActivation.TryWithRecord otherwise, which a With it declines is the interpreter's
    // alone, and compiled code goes on after it.
    private void EmitRecordWith(int offset, FieldPath record, Label failure)
    {
        var (pending, opened) = (_il.DeclareLocal(typeof(bool)), _il.DeclareLocal(typeof(bool)));
        _deferredBlocks[offset] = (record, pending, opened);
        var opens = _il.DefineLabel();
        var done = _il.DefineLabel();
        _il.Emit(OpCodes.Ldarg_0);
        LoadBlockRecord(record);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.DefersRecordBlock))!);
        _il.Emit(OpCodes.Brfalse, opens);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Stloc, pending);
        _il.Emit(OpCodes.Br, done);

        // opened now: its End With is the activation's, as the With of any other block. One the interpreter runs alone opens it too.
        _il.MarkLabel(opens);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Stloc, pending);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, offset);
        LoadBlockRecord(record);
        _il.Emit(OpCodes.Ldloc, _records[record.Holder]);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.RecordIn))!);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryWithRecord))!);
        _il.Emit(OpCodes.Brfalse, failure);
        _il.MarkLabel(done);
    }

    // the record a record block is of, onto the stack: the one its holder holds, or the field of it the path names.
    private void LoadBlockRecord(FieldPath record)
    {
        _il.Emit(OpCodes.Ldloc, _records[record.Holder]);
        _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.RecordIn))!);
        foreach (var index in record.Indexes)
        {
            _il.Emit(OpCodes.Ldc_I4, index);
            _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.FieldRecord))!);
        }
    }

    // each record block deferred and not opened since, opened (CompiledActivation.OpenRecordBlock): the interpreter is given the activation next, or a
    // debugger may show the frame while the activation waits in a call, wherever the activation is. Where it is not inside the block (one left by a jump,
    // whose End With did not run), the block holds what the frame's would: a record block opened and not ended holds nothing to let go of.
    private void EmitOpenDeferredBlocks()
    {
        foreach (var (opener, (record, pending, opened)) in _deferredBlocks)
        {
            var past = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, pending);
            _il.Emit(OpCodes.Brfalse, past);
            _il.Emit(OpCodes.Ldloc, opened);
            _il.Emit(OpCodes.Brtrue, past);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldc_I4, opener);
            LoadBlockRecord(record);
            _il.Emit(OpCodes.Ldloc, _records[record.Holder]);
            _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.RecordIn))!);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.OpenRecordBlock))!);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Stloc, opened);
            _il.MarkLabel(past);
        }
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
        _il.Emit(OpCodes.Isinst, typeof(VBUserDefinedTypeValue));
        _il.Emit(OpCodes.Stloc, _records[holder]);
    }

    // CompiledActivation.TryEndWith: an End With it declines is the interpreter's alone, and compiled code goes on after it. The End With of a record block
    // the With deferred, and nothing opened since, has nothing to end.
    private void EmitEndWith(EndWithStep endWith)
    {
        if (_deferredBlocks.TryGetValue(endWith.Opener, out var deferred))
        {
            var ends = _il.DefineLabel();
            var unopened = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, deferred.Pending);
            _il.Emit(OpCodes.Brfalse, ends);
            _il.Emit(OpCodes.Ldloc, deferred.Opened);
            _il.Emit(OpCodes.Brfalse, unopened);
            _il.MarkLabel(ends);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, deferred.Pending);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, deferred.Opened);
            EmitTryEndWith(endWith);
            var past = _il.DefineLabel();
            _il.Emit(OpCodes.Br, past);
            _il.MarkLabel(unopened);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, deferred.Pending);
            _il.MarkLabel(past);
            return;
        }

        EmitTryEndWith(endWith);
    }

    private void EmitTryEndWith(EndWithStep endWith)
    {
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, endWith.Opener);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryEndWith))!);
        _il.Emit(OpCodes.Brfalse, RecoverAt(endWith.Offset));
    }
}
