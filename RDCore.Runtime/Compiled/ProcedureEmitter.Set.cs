using System.Reflection.Emit;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a Set statement.
internal sealed partial class ProcedureEmitter
{
    // CompiledActivation.TrySet of the cells the activation holds the objects in, or TrySetResult, TrySetField or TrySetElement: a Set it declines is the
    // interpreter's alone, and compiled code goes on after it. What the Set is given is evaluated first, then the record or the element it is given to is
    // found, as the interpreter evaluates them. A Set given what a call returns makes the call first (EmitObjectCall), and one given a New makes the object
    // first (EmitNew): one it declines after is the interpreter's with the object known (Fail), which does not make the call, or the object, again.
    private void EmitSet(SetStep set)
    {
        var failure = RecoverAt(set.Offset);
        var source = set.Source is { } given ? EmitObjectOperand(given, given is ObjectCallOperand ? FailureAt(set.Offset) : failure) : null;
        string assign;
        switch (set)
        {
            case { Place: { IsElement: true } element }:
                var cell = HolderOf(element, failure);
                var array = _il.DeclareLocal(typeof(object));
                LoadArrayHolder(element.Holder, failure);
                _il.Emit(OpCodes.Stloc, array);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, array);
                _il.Emit(OpCodes.Ldloc, cell);
                assign = nameof(CompiledActivation.TrySetElement);
                break;

            case { Place: { } field }:
                var holder = HolderOf(field, failure);
                _il.Emit(OpCodes.Ldarg_0);
                LoadRecordOf(field, holder);
                assign = nameof(CompiledActivation.TrySetField);
                break;

            case { Target: SetStep.Result }:
                _il.Emit(OpCodes.Ldarg_0);
                assign = nameof(CompiledActivation.TrySetResult);
                break;

            default:
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldc_I4, set.Target!.Value);
                _il.Emit(OpCodes.Ldloc, _objects[set.Target.Value]);
                assign = nameof(CompiledActivation.TrySet);
                break;
        }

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

        _il.Emit(OpCodes.Call, Activation.GetMethod(assign)!);
        _il.Emit(OpCodes.Brfalse, Fail(failure));
    }

    // the object made as the interpreter makes it, its Initialize run (CompiledActivation.New), and taken into a cell of its own, which the interpreter is
    // given known from then on, as what a call returned is (EmitObjectCall). An error making it raises, or one its Initialize leaves unhandled, is the
    // instruction's, which the interpreter is given at the New as it is given a call's (CallFailedAt).
    private LocalBuilder EmitNew(NewNode made)
    {
        var offset = _knowingAt;
        var returned = _il.DeclareLocal(typeof(object));
        var cell = _il.DeclareLocal(typeof(object));
        EmitOpenElementBlocks(offset);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, offset);
        _il.Emit(OpCodes.Ldc_I4, made.Made);
        _il.Emit(OpCodes.Ldloca, cell);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.New))!);
        _il.Emit(OpCodes.Stloc, returned);
        _il.Emit(OpCodes.Ldloc, returned);
        _il.Emit(OpCodes.Brfalse, Fail(CallFailedAt(offset)));
        _called = true;
        _known.Add(new KnownLocal(made.Syntax, default, returned, IsObject: true));
        EmitAfterNestedCall(offset);
        return cell;
    }
}
