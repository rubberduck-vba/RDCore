using System.Reflection.Emit;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a call inside an expression: the call made as a call statement makes one, and, where the instruction is the interpreter's
// after it, the activation handed to the interpreter in the middle of the instruction with what was evaluated of it known (CompiledActivation.Know): a
// call made is not made again, and a variable read before it is what it was.
internal sealed partial class ProcedureEmitter
{
    // the instruction emitted: whether a call inside it is made where the IL is, and what it read and called until there, each in a local of its own.
    private int _knowingAt;
    private bool _called;
    private readonly List<KnownLocal> _known = [];
    private readonly List<(Label Label, KnownLocal[] Known, Label Failure)> _knownFailures = [];

    // a payload of its kind, or the object a call returned (IsObject: CompiledActivation.KnowObject); or what a call returned of the Variant type or the
    // String type, with the payload or the text taken of it (Taken: CompiledActivation.KnowReturned, KnowReturnedText), or the payload of a Variant alone
    // (IsVariant).
    private sealed record class KnownLocal(int Syntax, ScalarKind Kind, LocalBuilder Local, bool IsObject = false, LocalBuilder? Taken = null,
        bool? Typed = null, bool IsText = false, bool IsVariant = false);

    private void BeginKnowing(int offset)
    {
        (_knowingAt, _called) = (offset, false);
        _known.Clear();
    }

    // the label a failure goes to from where the IL is: before a call inside the instruction is made, failure - the interpreter makes the instruction from
    // its start; after one, a label that gives the activation what was evaluated until there, and goes to failure.
    private Label Fail(Label failure)
    {
        if (!_called || _isBare)
        {
            return failure;
        }

        var label = _il.DefineLabel();
        _knownFailures.Add((label, [.. _known], failure));
        return label;
    }

    private void EmitKnownFailures()
    {
        foreach (var (label, known, failure) in _knownFailures)
        {
            _il.MarkLabel(label);
            EmitKnow(known);
            _il.Emit(OpCodes.Br, failure);
        }
    }

    private void EmitKnow(IEnumerable<KnownLocal> known)
    {
        foreach (var each in known)
        {
            // what the standard library returned, its payload in Local (KeepLibraryResult).
            if (each.Typed is { } typed)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldc_I4, each.Syntax);
                if (!typed)
                {
                    _il.Emit(OpCodes.Ldnull);
                }

                _il.Emit(OpCodes.Ldloc, each.Local);
                _il.Emit(OpCodes.Call, Activation.GetMethod(typed ? nameof(CompiledActivation.KnowPayload) : nameof(CompiledActivation.KnowReturned))!);
                continue;
            }

            // a String given to a call by value, its text in Local.
            if (each.IsText)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldc_I4, each.Syntax);
                _il.Emit(OpCodes.Ldloc, each.Local);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.KnowText))!);
                continue;
            }

            if (each.Taken is { } taken)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldc_I4, each.Syntax);
                _il.Emit(OpCodes.Ldloc, each.Local);
                _il.Emit(OpCodes.Ldloc, taken);
                _il.Emit(OpCodes.Call, Activation.GetMethod(taken.LocalType == typeof(string)
                    ? nameof(CompiledActivation.KnowReturnedText) : nameof(CompiledActivation.KnowReturned))!);
                continue;
            }

            if (each.IsObject)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldc_I4, each.Syntax);
                _il.Emit(OpCodes.Ldloc, each.Local);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.KnowObject))!);
                continue;
            }

            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldc_I4, each.Syntax);

            // the interpreter computes what a Variant is computed as of it: a Long that overflows is a Double.
            if (each.IsVariant)
            {
                _il.Emit(OpCodes.Ldnull);
            }

            _il.Emit(OpCodes.Ldc_I4, (int)each.Kind);
            LoadAsBoth(each.Local, each.Kind);
            if (each.IsVariant)
            {
                _il.Emit(OpCodes.Call, typeof(VariantPayload).GetMethod(nameof(VariantPayload.Of))!);
            }

            _il.Emit(OpCodes.Call, Activation.GetMethod(each.IsVariant ? nameof(CompiledActivation.KnowReturned) : nameof(CompiledActivation.Know))!);
        }
    }

    // a variable read into a local of its own, as it is when it is read: a call the instruction makes after may change it, or a debugger while the program
    // waits in the callee.
    private Operand EmitKnown(KnownNode known, Label failure)
    {
        var read = EmitPayload(known.Value, failure);
        var local = _il.DeclareLocal(ClrTypeOf(known.Kind));
        Store(read, known.Kind, local);
        _known.Add(new KnownLocal(known.Syntax, known.Kind, local, IsVariant: known.IsVariant));
        return new Operand(local, 0, 0);
    }

    // the call, then what it returned the operand's value. After a wait, a variable compiled code cannot read back leaves the activation to the interpreter in
    // the middle of the instruction, the frame as it is; and so does a call after which the interpreter is wanted, the procedure was edited, or the symbols
    // were defined again - the activation written into its frame (CompiledActivation.WantsInterpreterAfterCall).
    private Operand EmitNestedCall(CallNode node, Label failure)
    {
        if (_isBare)
        {
            return EmitBareCall(node.Callee, node.Arguments);
        }

        var offset = _knowingAt;
        var (integral, floating, bare) = EmitCallOf(new CallStep(offset, node.Callee, node.Arguments, CallStep.NoResult, node.Receiver)
        {
            WithAt = node.WithAt, ReceiverField = node.ReceiverField, ReceiverCall = node.ReceiverCall,
        }, failure);
        var returned = ScalarKinds.IsIntegral(node.Kind) ? integral : floating;
        _called = true;
        _known.Add(new KnownLocal(node.Syntax, node.Kind, returned));
        EmitAfterNestedCall(offset);
        if (bare is { } made)
        {
            _il.MarkLabel(made);
        }

        return new Operand(returned, 0, 0);
    }

    // the call, then the text of the String it returned into text (CompiledActivation.TakeReturnedText). The String is known as an object a call returned is,
    // and so is given to the interpreter as it is: one whose text compiled code does not read is the interpreter's to go on with.
    private void EmitTextCall(TextCallNode node, LocalBuilder text, Label failure)
    {
        var offset = _knowingAt;
        _ = EmitCallOf(new CallStep(offset, node.Callee, node.Arguments, CallStep.NoResult, node.Receiver)
        {
            WithAt = node.WithAt, ReceiverField = node.ReceiverField, ReceiverCall = node.ReceiverCall,
        }, failure);
        var returned = _il.DeclareLocal(typeof(object));
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldloca, returned);
        _il.Emit(OpCodes.Ldloca, text);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TakeReturnedText))!);
        _called = true;
        _known.Add(new KnownLocal(node.Syntax, default, returned, IsObject: true, Taken: text));
        _il.Emit(OpCodes.Brfalse, Fail(failure));
        EmitAfterNestedCall(offset);
    }

    // the call, then the payload of what it returned of the Variant type into result (CompiledActivation.TakeReturnedPayload). The value is known as an
    // object a call returned is, and so is given to the interpreter as it is: one of no scalar type is the interpreter's to go on with.
    private void EmitVariantCall(CallValueNode node, LocalBuilder result, Label failure)
    {
        var offset = _knowingAt;
        _ = EmitCallOf(new CallStep(offset, node.Callee, node.Arguments, CallStep.NoResult, node.Receiver)
        {
            WithAt = node.WithAt, ReceiverField = node.ReceiverField, ReceiverCall = node.ReceiverCall,
        }, failure);
        var returned = _il.DeclareLocal(typeof(object));
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldloca, returned);
        _il.Emit(OpCodes.Ldloca, result);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TakeReturnedPayload))!);
        _called = true;
        _known.Add(new KnownLocal(node.Syntax, default, returned, IsObject: true, Taken: result));
        _il.Emit(OpCodes.Brfalse, Fail(failure));
        EmitAfterNestedCall(offset);
    }

    // where each call made ahead of the rest of its argument left what it returned (EmitCallAhead), by the node it was translated to: an Operand of a payload,
    // or a local. It is kept while the arguments of the call that made it ahead are evaluated (EmitCallOf), so an instruction emitted again makes it again.
    private readonly Dictionary<object, object> _ahead = new(ReferenceEqualityComparer.Instance);

    // a call inside an argument, made ahead of the rest of it: the rest, evaluated in its turn, takes what the call returned where the call is written. What the
    // call read and returned is known from here, and what the rest reads, once it reads it (Fail).
    private void EmitCallAhead(CallAhead call, Label failure)
    {
        _ahead[call.Node] = call.Node switch
        {
            CallValueNode value when call.Library >= 0 => EmitValueCall(value, call.Library, call.At, failure),
            PayloadNode payload => EmitPayload(payload, failure),
            VariantNode variant => EmitVariant(variant, failure),
            TextNode text => EmitTextInto(text, failure),
            _ => EmitObjectCall((ObjectCallNode)call.Node, failure),
        };
    }

    // the calls made ahead, but those something around what makes them made, itself or a call they are written in: it is the only place that makes one. What
    // is to be forgotten of them once what takes their results is evaluated (ForgetAhead), null when it is nothing.
    private List<object>? EmitAhead(IReadOnlyList<CallAhead> calls, Label failure)
    {
        List<object>? kept = null;
        foreach (var call in calls)
        {
            if (!_ahead.ContainsKey(call.Node) && !call.Within.Any(_ahead.ContainsKey))
            {
                EmitCallAhead(call, failure);
                (kept ??= []).Add(call.Node);
            }
        }

        return kept;
    }

    private void ForgetAhead(List<object>? kept) => kept?.ForEach(node => _ahead.Remove(node));

    // after a call inside an expression: the activation handed to the interpreter in the middle of the instruction, what was evaluated of it known, when
    // compiled code cannot go on with it.
    private void EmitAfterNestedCall(int offset)
    {
        var current = _il.DefineLabel();
        var unread = _il.DefineLabel();
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Call, Activation.GetProperty(nameof(CompiledActivation.ReadsBackAfterCall))!.GetMethod!);
        _il.Emit(OpCodes.Brfalse, current);
        EmitReload(unread);
        _il.Emit(OpCodes.Br, current);
        _il.MarkLabel(unread);
        EmitKnow(_known);
        _il.Emit(OpCodes.Ldc_I4, offset);
        _il.Emit(OpCodes.Stloc, _pc);
        _il.Emit(OpCodes.Br, _unread);
        _il.MarkLabel(current);

        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Call, Activation.GetProperty(nameof(CompiledActivation.WantsInterpreterAfterCall))!.GetMethod!);
        _il.Emit(OpCodes.Brtrue, Fail(WalkBackAt(offset)));

        // under the random walk-back, after the call too: the instruction is the interpreter's from the middle of it.
        if (CompiledExecution.WalksBackAtRandom)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, Activation.GetProperty(nameof(CompiledActivation.ShouldWalkBack))!.GetMethod!);
            _il.Emit(OpCodes.Brtrue, Fail(WalkBackAt(offset)));
        }
    }
}
