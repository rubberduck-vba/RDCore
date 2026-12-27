using System.Reflection.Emit;

namespace RDCore.Runtime.Compiled;

// a call of a procedure declared with Declare, made by compiled code in the process that runs the program (CompiledActivation.CallNative).
internal sealed partial class ProcedureEmitter
{
    // the call readied first (CompiledActivation.BindNative): one compiled code does not make, the interpreter runs the instruction of, alone, and the
    // activation goes on compiled after it. Then the arguments evaluated, one that fails raising its error, or giving the interpreter the instruction, before
    // anything is called; then each given to the call, a String compiled code reads nothing of, or an array it finds no bytes of, giving the interpreter the
    // instruction too; then the call, which does not fail. What the function left in a variable passed by reference is the variable's, and what it
    // returned, the variable's the statement assigns.
    private void EmitNativeCall(NativeCallStep step)
    {
        var declined = RecoverAt(step.Offset);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, step.Native);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.BindNative))!);
        _il.Emit(OpCodes.Brfalse, declined);

        // right to left, as MS-VBA evaluates arguments that call nothing (ArgumentOrder.InPlace): the error raised is the one the interpreter would raise.
        var failure = FailureAt(step.Offset);
        var operands = new Operand[step.Arguments.Count];
        var elements = new (LocalBuilder Array, LocalBuilder Index)?[step.Arguments.Count];
        for (var i = operands.Length - 1; i >= 0; i--)
        {
            switch (step.Arguments[i])
            {
                case NativeReferenceNode reference:
                    operands[i] = EmitPayload(new SlotNode(reference.Slot, reference.Kind), failure);
                    break;
                case TemporaryNode temporary:
                    operands[i] = EmitPayload(temporary.Value, failure);
                    break;

                // a String appended to is given what its appender holds, which is written into its cell first.
                case NativeTextNode text:
                    EmitWriteAppended(text.Slot);
                    break;
                case NativeElementNode element:
                    elements[i] = EmitElement(element.Element, failure);
                    break;
                case var value:
                    operands[i] = EmitPayload(value, failure);
                    break;
            }
        }

        for (var i = 0; i < operands.Length; i++)
        {
            var argument = step.Arguments[i];
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldc_I4, step.Native);
            _il.Emit(OpCodes.Ldc_I4, i);
            switch (argument)
            {
                case NativeTextNode text:
                    _il.Emit(OpCodes.Ldloc, _texts[text.Slot]);
                    _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.SetNativeText))!);
                    _il.Emit(OpCodes.Brfalse, declined);
                    break;
                case NativeElementNode:
                    _il.Emit(OpCodes.Ldloc, elements[i]!.Value.Array);
                    _il.Emit(OpCodes.Ldloc, elements[i]!.Value.Index);
                    _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.SetNativeElement))!);
                    _il.Emit(OpCodes.Brfalse, declined);
                    break;
                default:
                    _il.Emit(OpCodes.Ldc_I4, (int)argument.Kind);
                    LoadAsBoth(operands[i], argument.Kind);
                    _il.Emit(OpCodes.Call, Activation.GetMethod(argument is NativeReferenceNode or TemporaryNode
                        ? nameof(CompiledActivation.SetNativeCell)
                        : nameof(CompiledActivation.SetNativeArgument))!);
                    break;
            }
        }

        // native code given the address of the array can read how many times it is locked, in its descriptor.
        EmitOpenElementBlocks(step.Offset);
        var integral = _il.DeclareLocal(typeof(long));
        var floating = _il.DeclareLocal(typeof(double));
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, step.Native);
        _il.Emit(OpCodes.Ldloca, integral);
        _il.Emit(OpCodes.Ldloca, floating);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.CallNative))!);

        for (var i = 0; i < operands.Length; i++)
        {
            if (step.Arguments[i] is not NativeReferenceNode reference)
            {
                continue;
            }

            var leftIntegral = _il.DeclareLocal(typeof(long));
            var leftFloating = _il.DeclareLocal(typeof(double));
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldc_I4, step.Native);
            _il.Emit(OpCodes.Ldc_I4, i);
            _il.Emit(OpCodes.Ldc_I4, (int)reference.Kind);
            _il.Emit(OpCodes.Ldloca, leftIntegral);
            _il.Emit(OpCodes.Ldloca, leftFloating);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.NativeWritten))!);
            StoreSlot(new Operand(ScalarKinds.IsIntegral(reference.Kind) ? leftIntegral : leftFloating, 0, 0), reference.Kind, reference.Slot);
        }

        if (step.Result == CallStep.NoResult || _analysis.Natives[step.Native].Result is not { } kind)
        {
            return;
        }

        var returned = new Operand(ScalarKinds.IsIntegral(kind) ? integral : floating, 0, 0);
        if (step.Result < 0)
        {
            Store(returned, kind, _result!);
        }
        else
        {
            StoreSlot(returned, kind, step.Result);
        }
    }
}
