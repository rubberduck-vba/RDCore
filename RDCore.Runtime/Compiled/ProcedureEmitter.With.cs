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
    // (EmitOpenDeferredBlocks) or, for the block of an element, before something that can run the program's code (EmitOpenElementBlocks).
    private readonly Dictionary<int, DeferredBlock> _deferredBlocks = [];

    // For the block of an element, Array is the local with the array the With found the element in, which the block locks once opened; it is null for a
    // variable's block. An element's block can be pending between its With and its End With, or anywhere when a jump leaves it
    // (IsLeft): a jump does not end it.
    private sealed record class DeferredBlock(FieldPath Record, LocalBuilder Pending, LocalBuilder Opened, LocalBuilder? Array = null, int Opener = 0,
        int End = 0, bool IsLeft = false)
    {
        public bool LocksAt(int offset) => Array is not null && (IsLeft || offset > Opener && offset < End);
    }

    // the blocks of elements, known before any instruction is emitted: a jump back out of one reaches instructions above its With.
    private void DeclareElementBlocks()
    {
        foreach (var with in _analysis.Steps.OfType<WithStep>().Where(static with => with.Element is not null))
        {
            var end = _analysis.Steps.OfType<EndWithStep>().FirstOrDefault(step => step.Opener == with.Offset)?.Offset ?? _analysis.Length;
            var isLeft = _analysis.Steps.OfType<JumpStep>().Any(jump => jump.Offset > with.Offset && jump.Offset < end
                && (jump.Target <= with.Offset || jump.Target > end));
            _deferredBlocks[with.Offset] = new DeferredBlock(with.Record!, _il.DeclareLocal(typeof(bool)), _il.DeclareLocal(typeof(bool)),
                _il.DeclareLocal(typeof(object)), with.Offset, end, isLeft);
        }
    }

    // the With of a record compiled code finds: the block is left unopened, and its fields read and written in the subject, while nothing but compiled code
    // runs in it (CompiledActivation.DefersRecordBlock); opened by CompiledActivation.TryWithRecord otherwise, which a With it declines is the interpreter's
    // alone, and compiled code goes on after it.
    private void EmitRecordWith(int offset, FieldPath record, Label failure)
    {
        var (pending, opened) = (_il.DeclareLocal(typeof(bool)), _il.DeclareLocal(typeof(bool)));
        _deferredBlocks[offset] = new DeferredBlock(record, pending, opened);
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
        foreach (var (opener, deferred) in _deferredBlocks)
        {
            EmitOpenDeferred(opener, deferred);
        }
    }

    // each block of an element that can be deferred at offset, opened before the instruction there does what needs the lock (MS-VBAL §5.4.2.21): run the
    // program's code (a call, an event handler, a Class_Initialize or a Class_Terminate) or native code, which can read the lock count. A variable's block
    // locks nothing.
    private void EmitOpenElementBlocks(int offset)
    {
        foreach (var (opener, deferred) in _deferredBlocks)
        {
            if (deferred.LocksAt(offset))
            {
                EmitOpenDeferred(opener, deferred);
            }
        }
    }

    private void EmitOpenDeferred(int opener, DeferredBlock deferred)
    {
        var past = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, deferred.Pending);
        _il.Emit(OpCodes.Brfalse, past);
        _il.Emit(OpCodes.Ldloc, deferred.Opened);
        _il.Emit(OpCodes.Brtrue, past);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, opener);
        if (deferred.Array is { } array)
        {
            _il.Emit(OpCodes.Ldloc, _records[deferred.Record.Holder]);
            _il.Emit(OpCodes.Ldloc, array);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.OpenElementBlock))!);
        }
        else
        {
            LoadBlockRecord(deferred.Record);
            _il.Emit(OpCodes.Ldloc, _records[deferred.Record.Holder]);
            _il.Emit(OpCodes.Call, Records.GetMethod(nameof(RecordOperations.RecordIn))!);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.OpenRecordBlock))!);
        }

        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Stloc, deferred.Opened);
        _il.MarkLabel(past);
    }

    // the With of an element of an array variable, found as `a(i).X` finds it, its subscripts evaluated once, here: the block is left unopened
    // (CompiledActivation.DefersElementBlock), its record and its array kept as the With found them, whatever the block does to the subscripts; or opened now
    // (CompiledActivation.TryWithElement). An element outside its dimension (error 9), and a With that declines, is the interpreter's alone, and compiled
    // code goes on after it. The block's holder is the element's record from here on, as the frame's block holds it (CompiledActivation.RecordOfBlock).
    private void EmitElementWith(int offset, int holder, FieldPath element)
    {
        var failure = RecoverAt(offset);
        var deferred = _deferredBlocks[offset];
        var array = EmitElementOf(element.Holder, element.Subscripts!, nameof(ArrayOperations.HeldElement), null, failure, orNone: false, out var index);
        _il.Emit(OpCodes.Ldloc, array);
        _il.Emit(OpCodes.Stloc, deferred.Array!);
        _il.Emit(OpCodes.Ldloc, array);
        _il.Emit(OpCodes.Ldloc, index!);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.ElementRecord))!);
        _il.Emit(OpCodes.Stloc, _records[holder]);

        // deferred: pending, and not opened since.
        var done = _il.DefineLabel();
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Stloc, deferred.Opened);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, offset);
        _il.Emit(OpCodes.Ldloc, _records[holder]);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.DefersElementBlock))!);
        _il.Emit(OpCodes.Stloc, deferred.Pending);
        _il.Emit(OpCodes.Ldloc, deferred.Pending);
        _il.Emit(OpCodes.Brtrue, done);

        // opened now: its End With is the activation's, as the With of any other block.
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, offset);
        _il.Emit(OpCodes.Ldloc, _records[holder]);
        _il.Emit(OpCodes.Ldloc, array);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryWithElement))!);
        _il.Emit(OpCodes.Brfalse, failure);
        _il.MarkLabel(done);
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
