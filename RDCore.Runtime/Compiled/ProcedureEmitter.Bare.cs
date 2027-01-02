using System.Reflection.Emit;

namespace RDCore.Runtime.Compiled;

// the second form of a small procedure (BareCallees), and the calls made of it. It is the procedure's own steps, emitted by what emits them in the typed
// entry; but whatever leaves compiled code there - a failed operation, an error, a statement the interpreter runs - goes to one label, which says that the
// call gave up. The caller then makes the call as any other, from its start: nothing the form did can be seen, so nothing is done twice.
internal sealed partial class ProcedureEmitter
{
    // whether the method emitted is the bare form: arg_0 is the activation of the caller, never the procedure's, arg_1 the places left on the call stack, and,
    // of a member of a class, arg_2 the cells of the fields of Me it reaches. The parameters come next.
    private readonly bool _isBare;

    private int FirstBareParameter => _analysis.MeSlot is null ? 2 : 3;

    /// <summary>
    /// Writes the bare form of a procedure (<see cref="BareForm.Method"/>): given the activation that makes the call, the places left on the call stack, of a
    /// member of a class the cells of the fields of <c>Me</c> it reaches, the parameters as the typed entry has them, and the address of the answer, a
    /// floating-point one by its bits. It returns <see langword="false"/> when it gives up.
    /// </summary>
    /// <param name="analysis">The procedure, which has such a form (<see cref="BareCallees.IsBare"/>).</param>
    /// <param name="directs">For each callee of the analysis, the compiled procedure the body calls through its typed entry, or none.</param>
    /// <param name="bare">The method.</param>
    public static void EmitBare(ProcedureAnalysis analysis, IReadOnlyList<DirectCall?> directs, MethodBuilder bare)
        => new ProcedureEmitter(analysis, directs, bare.GetILGenerator(), isBare: true).EmitBare();

    private void EmitBare()
    {
        foreach (var (slot, kind) in _analysis.Slots)
        {
            if (_analysis.CellSlots.Contains(slot))
            {
                _cells[slot] = _il.DeclareLocal(typeof(object));
            }
            else
            {
                _slots[slot] = _il.DeclareLocal(ClrTypeOf(kind));
            }
        }

        if (_analysis.ResultKind is { } resultKind)
        {
            _result = _il.DeclareLocal(ClrTypeOf(resultKind));
        }

        for (var offset = 0; offset <= _analysis.Length; offset++)
        {
            _instructions[offset] = _il.DefineLabel();
        }

        for (var i = 0; i < _analysis.Parameters.Count; i++)
        {
            _il.Emit(OpCodes.Ldarg, (short)(i + FirstBareParameter));
            var parameter = _analysis.Parameters[i];
            _il.Emit(OpCodes.Stloc, parameter.ByReference ? _cells[parameter.Slot] : _slots[parameter.Slot]);
        }

        for (var i = 0; i < _analysis.Fields.Count; i++)
        {
            _il.Emit(OpCodes.Ldarg_2);
            _il.Emit(OpCodes.Ldc_I4, i);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Stloc, _cells[_analysis.Fields[i].Slot]);
        }

        foreach (var step in _analysis.Steps)
        {
            _il.MarkLabel(_instructions[step.Offset]);
            if (!BareCallees.Takes(step, _analysis, _directs))
            {
                _il.Emit(OpCodes.Br, _walkBack);
            }
            else if (step is CallStep call)
            {
                var returned = EmitBareCall(call.Callee, call.Arguments);
                EmitStoreReturned(call, returned.Local!, returned.Local!);
            }
            else
            {
                EmitStep(step);
            }
        }

        _il.MarkLabel(_instructions[_analysis.Length]);
        EmitBareReturn();

        _il.MarkLabel(_walkBack);
        _il.Emit(OpCodes.Ldc_I4_0);
        _il.Emit(OpCodes.Ret);
    }

    private void EmitBareReturn()
    {
        _il.Emit(OpCodes.Ldarg, (short)(_analysis.Parameters.Count + FirstBareParameter));
        if (_result is { } result)
        {
            _il.Emit(OpCodes.Ldloc, result);
            if (!ScalarKinds.IsIntegral(_analysis.ResultKind!.Value))
            {
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.BitsOf))!);
            }
        }
        else
        {
            _il.Emit(OpCodes.Ldc_I8, 0L);
        }

        _il.Emit(OpCodes.Stind_I8);
        _il.Emit(OpCodes.Ldc_I4_1);
        _il.Emit(OpCodes.Ret);
    }

    // a call a bare form makes, of another or of itself, one place further on the call stack. What it returned is in a local of its own, whatever its kind.
    private Operand EmitBareCall(int callee, IReadOnlyList<PayloadNode> given)
    {
        var arguments = new Operand[given.Count];
        for (var i = 0; i < arguments.Length; i++)
        {
            arguments[i] = EmitArgument(given[i], _walkBack);
        }

        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldarg_1);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.MayCallBare))!);
        _il.Emit(OpCodes.Brfalse, _walkBack);
        EmitArgumentsOfBare(given, arguments, () =>
        {
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
        });
        _il.Emit(OpCodes.Call, _directs[callee]!.Bare!.Method!);
        _il.Emit(OpCodes.Brfalse, _walkBack);
        var kind = _analysis.Callees[callee].Result ?? ScalarKind.Long;
        var returned = _il.DeclareLocal(ClrTypeOf(kind));
        EmitTakeAnswer(kind, returned);
        return new Operand(returned, 0, 0);
    }

    // the call made with no activation, when the callee has a form for it and the activation may (CompiledActivation.TryBare): what it returned is in
    // integral or floating, by its kind, and the program goes on at the label returned. Falls through to the call made as any other when it is not made this
    // way, or gave up. None when this call never is. A call of a member of an object is tried before its member is looked up (CompiledActivation.TryBareMember),
    // on the object held when it is in no variable: the call made as any other looks it up again.
    private Label? EmitBareAttempt(CallStep call, Operand[] arguments, LocalBuilder integral, LocalBuilder floating, LocalBuilder? held = null)
    {
        var callee = _analysis.Callees[call.Callee];
        if (call.IsOfAMember ? !BareCallees.IsAttemptedOnAnObject(call, callee) : !BareCallees.IsAttempted(call, callee, _directs[call.Callee]))
        {
            return null;
        }

        var made = _il.DefineLabel();
        var gaveUp = _il.DefineLabel();
        var otherwise = _il.DefineLabel();
        var left = _bareLeft ??= _il.DeclareLocal(typeof(int));
        var entry = _bareEntry ??= _il.DeclareLocal(typeof(nint));
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, call.Callee);
        if (call.IsOfAMember)
        {
            var ofWith = EmitReceiver(call.WithAt, held, call.Receiver);
            _il.Emit(OpCodes.Ldloca, entry);
            _il.Emit(OpCodes.Ldloca, _bareCells ??= _il.DeclareLocal(typeof(object[])));
            _il.Emit(OpCodes.Call, Activation.GetMethod(ofWith ? nameof(CompiledActivation.TryBareMemberOfWith) : nameof(CompiledActivation.TryBareMember))!);
        }
        else
        {
            _il.Emit(OpCodes.Ldloca, entry);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryBare))!);
        }

        _il.Emit(OpCodes.Stloc, left);
        _il.Emit(OpCodes.Ldloc, left);
        _il.Emit(OpCodes.Brfalse, otherwise);
        EmitArgumentsOfBare(call.Arguments, arguments, () =>
        {
            _il.Emit(OpCodes.Ldloc, left);
            if (call.IsOfAMember)
            {
                _il.Emit(OpCodes.Ldloc, _bareCells!);
            }
        });

        // by its address: the form is compiled when a call is first made of it, after the body that makes the call.
        _il.Emit(OpCodes.Ldloc, entry);
        var takes = EntryTakes(callee);
        _il.EmitCalli(OpCodes.Calli, System.Reflection.CallingConventions.Standard, typeof(bool),
            [takes[0], typeof(int), .. call.IsOfAMember ? [typeof(object[])] : Type.EmptyTypes, .. takes[1..], typeof(long).MakeByRefType()], null);
        _il.Emit(OpCodes.Brfalse, gaveUp);
        if (callee.Result is { } kind)
        {
            EmitTakeAnswer(kind, ScalarKinds.IsIntegral(kind) ? integral : floating);
        }

        _il.Emit(OpCodes.Br, made);
        _il.MarkLabel(gaveUp);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, call.Callee);
        _il.Emit(OpCodes.Call, Activation.GetMethod(call.IsOfAMember ? nameof(CompiledActivation.MemberGaveUp) : nameof(CompiledActivation.GaveUp))!);
        _il.MarkLabel(otherwise);
        return made;
    }

    private LocalBuilder? _bareLeft;
    private LocalBuilder? _bareEntry;
    private LocalBuilder? _bareCells;

    // what a form is called with, on the stack.
    private void EmitArgumentsOfBare(IReadOnlyList<PayloadNode> given, Operand[] arguments, Action loadPlacesLeftAndCells)
    {
        arguments = EmitTemporaries(given, arguments);
        _il.Emit(OpCodes.Ldarg_0);
        loadPlacesLeftAndCells();
        for (var i = 0; i < arguments.Length; i++)
        {
            Load(arguments[i], given[i].Kind);
        }

        _il.Emit(OpCodes.Ldloca, _returnedAnswer ??= _il.DeclareLocal(typeof(long)));
    }

    private void EmitTakeAnswer(ScalarKind kind, LocalBuilder into)
    {
        _il.Emit(OpCodes.Ldloc, _returnedAnswer!);
        if (!ScalarKinds.IsIntegral(kind))
        {
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.FromBits))!);
        }

        _il.Emit(OpCodes.Stloc, into);
    }
}
