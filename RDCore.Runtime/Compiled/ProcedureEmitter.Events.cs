using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a RaiseEvent.
internal sealed partial class ProcedureEmitter
{
    // MS-VBAL §5.4.2.20: the arguments evaluated once, each into a local of its own - one that fails fails the instruction before anything is called, which
    // the interpreter makes from its start - then the raise begun (CompiledActivation.BeginRaise): one compiled code does not make is the interpreter's
    // statement, run as a support call, which evaluates the arguments again (they call nothing). Each subscriber, in order, is called as a member of an
    // object is (EmitCallOf): through the handler's typed entry, with the arguments as compiled code holds them, which the handler's activation has its own
    // copy of; or through its binding. A handler that does not return ends the raise, no later handler called: the interpreter is given its error at the
    // RaiseEvent, as a call's (CallFailedAt), and ends the program with it (ISessionErrorState.Untrappable). Once every handler returned, what follows a call
    // follows (EmitAfterCall).
    private void EmitRaise(EventRaiseStep raise)
    {
        // a String one compiled code reads nothing of is the interpreter's: the instruction is run by it alone, as a call's argument is (EmitCallOf).
        var called = _analysis.Callees[raise.Callee];
        var values = new LocalBuilder[raise.Arguments.Count];
        for (var i = 0; i < values.Length; i++)
        {
            if (raise.Arguments[i] is TextArgumentNode text)
            {
                values[i] = EmitTextInto(text.Value, RecoverAt(raise.Offset));
                continue;
            }

            var kind = raise.Arguments[i].Kind;
            Debug.Assert(kind == called.Parameters[i], "the argument is of the kind of the event's parameter");
            values[i] = _il.DeclareLocal(ClrTypeOf(kind));
            Store(EmitPayload(raise.Arguments[i], FailureOf(raise.Arguments[i], raise.Offset)), kind, values[i]);
        }

        var scalars = Enumerable.Range(0, values.Length).Where(i => raise.Arguments[i] is not TextArgumentNode).ToArray();
        var texts = Enumerable.Range(0, values.Length).Where(i => raise.Arguments[i] is TextArgumentNode).ToArray();

        var count = _il.DeclareLocal(typeof(int));
        var index = _il.DeclareLocal(typeof(int));
        var how = _il.DeclareLocal(typeof(int));
        var entered = _il.DeclareLocal(typeof(CompiledActivation));
        var answer = _returnedAnswer ??= _il.DeclareLocal(typeof(long));
        var integral = _returnedIntegral ??= _il.DeclareLocal(typeof(long));
        var floating = _returnedFloating ??= _il.DeclareLocal(typeof(double));
        var interpreted = _il.DefineLabel();
        var next = _il.DefineLabel();
        var test = _il.DefineLabel();
        var throughBinding = _il.DefineLabel();
        var failed = _il.DefineLabel();
        var raised = _il.DefineLabel();
        var over = _il.DefineLabel();

        EmitOpenElementBlocks(raise.Offset);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, raise.Callee);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.BeginRaise))!);
        _il.Emit(OpCodes.Stloc, count);
        _il.Emit(OpCodes.Ldloc, count);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Blt, interpreted);

        // the scalars a handler called through its binding is given (CompiledActivation.CallMember), the same for each.
        foreach (var i in scalars)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldc_I4, i);
            LoadAsBoth(values[i], raise.Arguments[i].Kind);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.SetArgument))!);
        }

        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Stloc, index);
        _il.Emit(OpCodes.Br, test);

        // a subscriber: none of its handler called, called through its typed entry, or through its binding (CompiledActivation.CanCallHandler).
        var subscriber = _il.DefineLabel();
        _il.MarkLabel(subscriber);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, raise.Callee);
        _il.Emit(OpCodes.Ldloc, index);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.CanCallHandler))!);
        _il.Emit(OpCodes.Stloc, how);
        _il.Emit(OpCodes.Ldloc, how);
        _il.Emit(OpCodes.Brfalse, next);
        _il.Emit(OpCodes.Ldloc, how);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Beq, throughBinding);

        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, raise.Offset);
        _il.Emit(OpCodes.Ldc_I4, raise.Callee);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.EnterMemberDirectly))!);
        _il.Emit(OpCodes.Stloc, entered);
        _il.Emit(OpCodes.Ldloc, entered);
        _il.Emit(OpCodes.Brfalse, throughBinding);

        // the typed entry takes no String: the handler's activation is given each text in the slot of its parameter.
        foreach (var i in texts)
        {
            _il.Emit(OpCodes.Ldloc, entered);
            _il.Emit(OpCodes.Ldc_I4, called.TextSlots[i]);
            _il.Emit(OpCodes.Ldloc, values[i]);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TakeText))!);
        }

        _il.Emit(OpCodes.Ldloc, entered);
        foreach (var i in scalars)
        {
            _il.Emit(OpCodes.Ldloc, values[i]);
        }

        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Call, Activation.GetProperty(nameof(CompiledActivation.MemberEntry))!.GetMethod!);
        _il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, typeof(long),
            [typeof(CompiledActivation), .. scalars.Select(i => ClrTypeOf(raise.Arguments[i].Kind))], null);
        _il.Emit(OpCodes.Stloc, answer);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, raise.Callee);
        _il.Emit(OpCodes.Ldloc, entered);
        _il.Emit(OpCodes.Ldloca, answer);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.ReturnedDirectly))!);
        _il.Emit(OpCodes.Brfalse, failed);
        _il.Emit(OpCodes.Br, next);

        // a String is given again for each handler: a call lets go of what it was given (CompiledActivation.ForgetReferences).
        _il.MarkLabel(throughBinding);
        foreach (var i in texts)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldc_I4, i);
            _il.Emit(OpCodes.Ldloc, values[i]);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.SetText))!);
        }

        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, raise.Offset);
        _il.Emit(OpCodes.Ldc_I4, raise.Callee);
        _il.Emit(OpCodes.Ldloca, integral);
        _il.Emit(OpCodes.Ldloca, floating);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.CallMember))!);
        _il.Emit(OpCodes.Brfalse, failed);

        _il.MarkLabel(next);
        _il.Emit(OpCodes.Ldloc, index);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Add);
        _il.Emit(OpCodes.Stloc, index);
        _il.MarkLabel(test);
        _il.Emit(OpCodes.Ldloc, index);
        _il.Emit(OpCodes.Ldloc, count);
        _il.Emit(OpCodes.Blt, subscriber);
        _il.Emit(OpCodes.Br, raised);

        _il.MarkLabel(failed);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.EndRaise))!);
        _il.Emit(OpCodes.Br, Fail(CallFailedAt(raise.Offset)));

        _il.MarkLabel(interpreted);
        EmitSupportCall(new SupportCallStep(raise.Offset));
        _il.Emit(OpCodes.Br, over);

        _il.MarkLabel(raised);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.EndRaise))!);
        EmitAfterCall(new CallStep(raise.Offset, raise.Callee, [], CallStep.NoResult), integral, floating);
        _il.MarkLabel(over);
    }
}
