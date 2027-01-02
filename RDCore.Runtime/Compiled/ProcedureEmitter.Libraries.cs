using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Reflection.Emit;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a call of a function of the standard library inside an expression: the call made as the interpreter makes it
// (CompiledActivation.CallLibrary), and known once it is made, as a call of the workspace is (EmitNestedCall).
internal sealed partial class ProcedureEmitter
{
    // the arguments evaluated into locals before anything is called (EmitLibraryArguments); then the call, of which an error, or what is no payload of the
    // kind it returns, gives the interpreter the call (CallFailedAt). Inside an instruction that calls inside an expression, the call is known once it is
    // made: when something after it fails, the interpreter is given what it returned, as it is given what a call of the workspace returned.
    private Operand EmitLibraryCall(LibraryCallNode node, Label failure)
    {
        var offset = _knowingAt;
        var (payloads, values) = EmitLibraryArguments(node.Library, node.Arguments, failure);
        var integral = _il.DeclareLocal(typeof(long));
        var floating = _il.DeclareLocal(typeof(double));
        LoadLibraryArguments(offset, node.Library, payloads, values);
        _il.Emit(OpCodes.Ldc_I4, (int)node.Kind);
        _il.Emit(OpCodes.Ldloca, integral);
        _il.Emit(OpCodes.Ldloca, floating);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.CallLibrary))!);
        _il.Emit(OpCodes.Brfalse, Fail(CallFailedAt(offset)));

        var returned = ScalarKinds.IsIntegral(node.Kind) ? integral : floating;
        if (node.Syntax < 0)
        {
            return new Operand(returned, 0, 0);
        }

        _called = true;
        _known.Add(new KnownLocal(node.Syntax, node.Kind, returned));

        // a function of an extension's library runs outside the program, for as long as it takes: after it, what follows a call of the workspace.
        if (_analysis.Libraries[node.Library].IsExtension)
        {
            EmitAfterNestedCall(offset);
            return new Operand(returned, 0, 0);
        }

        // under the random walk-back, after the call too: the instruction is the interpreter's from the middle of it, given what the call returned.
        if (CompiledExecution.WalksBackAtRandom)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, Activation.GetProperty(nameof(CompiledActivation.ShouldWalkBack))!.GetMethod!);
            _il.Emit(OpCodes.Brtrue, Fail(WalkBackAt(offset)));
        }

        return new Operand(returned, 0, 0);
    }

    // a call statement of a procedure of an extension's library: its arguments evaluated as EmitLibraryCall evaluates them, one that fails giving the
    // interpreter the statement before anything is called; then the call (CompiledActivation.CallLibraryStatement), whose error goes to the handler and which
    // is never made again. A pause or an end asked for while it ran is answered before the next instruction, as the interpreter answers it.
    private void EmitLibraryStatement(LibraryCallStep step)
    {
        var (payloads, values) = EmitLibraryArguments(step.Library, step.Arguments, FailureAt(step.Offset));
        LoadLibraryArguments(step.Offset, step.Library, payloads, values);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.CallLibraryStatement))!);
        _il.Emit(OpCodes.Brfalse, CallFailedAt(step.Offset));
        EmitReadBack(step.Offset + 1, spilled: false);
    }

    // the object and the arguments evaluated, then the call (CompiledActivation.AddToCollection, RemoveFromCollection). Nothing is changed by an argument, nor by
    // a call that is not made: the interpreter then runs the statement alone, which raises its error if it has one, and compiled code goes on after it. A call
    // that is made runs no code of the program, so nothing is read back after it.
    private void EmitCollectionCall(CollectionCallStep step)
    {
        var failure = RecoverAt(step.Offset);
        var receiver = _il.DeclareLocal(typeof(IObjectInstance));
        var held = step.ReceiverField is { } path ? EmitObjectFieldCell(path, failure) : null;
        _il.Emit(OpCodes.Ldarg_0);
        var ofWith = EmitReceiver(step.WithAt, held, step.Receiver);
        _il.Emit(OpCodes.Call, Activation.GetMethod(ofWith ? nameof(CompiledActivation.LibraryReceiverOfWith) : nameof(CompiledActivation.LibraryReceiverIn))!);
        _il.Emit(OpCodes.Stloc, receiver);

        var given = step.Arguments.Select((argument, i) => argument is null ? null : EmitGivenValue(step.Library, i, argument, failure)).ToArray();
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, step.Library);
        _il.Emit(OpCodes.Ldloc, receiver);
        foreach (var value in given)
        {
            if (value is null)
            {
                _il.Emit(OpCodes.Ldnull);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, value);
            }
        }

        var adds = _analysis.Libraries[step.Library].Function.GetProperty(SymbolProperties.ExternalTarget) == StdCollection.AddKey;
        _il.Emit(OpCodes.Call, Activation.GetMethod(adds ? nameof(CompiledActivation.AddToCollection) : nameof(CompiledActivation.RemoveFromCollection))!);
        _il.Emit(OpCodes.Brfalse, failure);
    }

    // the value an argument gives a Variant parameter, in a local: what the Variant holds.
    private LocalBuilder EmitGivenValue(int library, int i, VariantNode argument, Label failure)
    {
        var value = _il.DeclareLocal(typeof(VBTypedValue));
        switch (argument)
        {
            case VariantObjectNode { Object: var held }:
                if (held is null)
                {
                    _il.Emit(OpCodes.Call, typeof(VBObjectValue).GetProperty(nameof(VBObjectValue.Nothing))!.GetMethod!);
                    _il.Emit(OpCodes.Stloc, value);
                    return value;
                }

                _il.Emit(OpCodes.Ldloc, EmitObjectOperand(held, failure));
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.GivenObject))!);
                break;

            case VariantTextNode { Text: var text }:
                _il.Emit(OpCodes.Ldloc, EmitTextInto(text, failure));
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.GivenText))!);
                _il.Emit(OpCodes.Stloc, value);
                return value;

            default:
                var payloads = new LocalBuilder[i + 1];
                var values = new LocalBuilder?[i + 1];
                EmitLibraryArgument(library, i, argument, payloads, values, failure);
                if (values[i] is { } variant)
                {
                    _il.Emit(OpCodes.Ldloc, variant);
                    _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.GivenVariant))!);
                    break;
                }

                _il.Emit(OpCodes.Ldloc, payloads[i]);
                _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.GivenPayload))!);
                _il.Emit(OpCodes.Stloc, value);
                return value;
        }

        _il.Emit(OpCodes.Stloc, value);
        _il.Emit(OpCodes.Ldloc, value);
        _il.Emit(OpCodes.Brfalse, failure);
        return value;
    }

    // the arguments evaluated as EmitLibraryCall evaluates them, then the call, into result: what is no payload of a scalar subtype (Null, a String) gives
    // the interpreter the call, as an error does, in that instruction alone, given what was known of its arguments. What it returned is known from there
    // (KeepLibraryResult).
    private void EmitLibraryVariantCall(LibraryVariantNode node, LocalBuilder result, Label failure)
    {
        var offset = _knowingAt;
        var (payloads, values) = EmitLibraryArguments(node.Library, node.Arguments, failure);
        LoadLibraryArguments(offset, node.Library, payloads, values);
        _il.Emit(OpCodes.Ldloca, result);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.CallLibraryVariant))!);
        _il.Emit(OpCodes.Brfalse, Fail(RecoverAt(offset)));
        KeepLibraryResult(node.Syntax, node.Library, result);
    }

    // what a function or a member of the standard library returned into result, known by where it is in its statement: a call the instruction makes after
    // may change what it read (a Collection, the clock), and the interpreter handed the instruction after that call does not read it again. One that returns
    // a scalar type is known as a payload of that type, not as a Variant, so what the interpreter computes of it overflows as that type does.
    private void KeepLibraryResult(int syntax, int library, LocalBuilder result)
    {
        if (syntax >= 0)
        {
            var typed = ScalarKinds.Of(ProcedureAnalysis.ReturnedType(_analysis.Libraries[library].Function)) is not null;
            _known.Add(new KnownLocal(syntax, default, result, Typed: typed));
        }
    }

    // the object a member of a class of the standard library is called on, read before the arguments are evaluated, as the interpreter reads it
    // (MS-VBAL §5.6.13.1); then the arguments and the call into result, as EmitLibraryVariantCall makes a function's call. An object compiled code does
    // not call the member on gives the interpreter the call, as an error does; a variable that holds none yet, and is given one when it is read, gives it the
    // instruction alone (EmitMissingReceiver).
    // For the Let of a Variant the call is the whole value of (assigned), the call is CompiledActivation.CallLibraryMemberForLet: what is no value of a
    // scalar type it assigns itself, and compiled code goes on at assigned.
    // That of a function of the standard library, called on no object, is made so too (ProcedureAnalysis.LibraryWholeOf).
    // Elsewhere, the Item of a Collection given an expression of Strings is given the text, not a Variant holding it (CallLibraryMemberByKey).
    private void EmitLibraryMemberCall(LibraryMemberNode node, LocalBuilder result, Label failure, Label? assigned = null)
    {
        var offset = _knowingAt;
        var receiver = _il.DeclareLocal(typeof(IObjectInstance));
        if (_analysis.Libraries[node.Library].OnAnObject)
        {
            var held = node.ReceiverField is { } path ? EmitObjectFieldCell(path, failure) : null;
            _il.Emit(OpCodes.Ldarg_0);
            var ofWith = EmitReceiver(node.WithAt, held, node.Receiver);
            _il.Emit(OpCodes.Call,
                Activation.GetMethod(ofWith ? nameof(CompiledActivation.LibraryReceiverOfWith) : nameof(CompiledActivation.LibraryReceiverIn))!);
            _il.Emit(OpCodes.Stloc, receiver);
            EmitMissingReceiver(node.Receiver, receiver);
        }

        if (assigned is null && node.Arguments is [VariantTextNode { Text: var key }]
            && _analysis.Libraries[node.Library].Function.GetProperty(SymbolProperties.ExternalTarget) == StdCollection.ItemKey)
        {
            var text = EmitTextInto(key, failure);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldc_I4, offset);
            _il.Emit(OpCodes.Ldc_I4, node.Library);
            _il.Emit(OpCodes.Ldloc, receiver);
            _il.Emit(OpCodes.Ldloc, text);
            _il.Emit(OpCodes.Ldloca, result);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.CallLibraryMemberByKey))!);
            _il.Emit(OpCodes.Brfalse, Fail(CallFailedAt(offset)));
            KeepLibraryResult(node.Syntax, node.Library, result);
            return;
        }

        var (payloads, values) = EmitLibraryArguments(node.Library, node.Arguments, failure);

        // the Let the call does (CallLibraryMemberForLet) can let go of the last reference to an object the Variant held.
        if (assigned is not null)
        {
            EmitOpenElementBlocks(offset);
        }

        LoadLibraryArguments(offset, node.Library, payloads, values, receiver);
        _il.Emit(OpCodes.Ldloca, result);
        if (assigned is not { } done)
        {
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.CallLibraryMember))!);
            _il.Emit(OpCodes.Brfalse, Fail(CallFailedAt(offset)));
            KeepLibraryResult(node.Syntax, node.Library, result);
            return;
        }

        var outcome = _il.DeclareLocal(typeof(int));
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.CallLibraryMemberForLet))!);
        _il.Emit(OpCodes.Stloc, outcome);
        _il.Emit(OpCodes.Ldloc, outcome);
        _il.Emit(OpCodes.Brfalse, Fail(CallFailedAt(offset)));
        _il.Emit(OpCodes.Ldloc, outcome);
        _il.Emit(OpCodes.Ldc_I4_2);
        _il.Emit(OpCodes.Beq, done);
    }

    // the arguments of a call, in order (CompiledLibraryCall.Order), each into a local: a payload, held in a Variant of its own subtype; or, of a Variant
    // variable (VariantValueNode), what it holds when it is read, which is read once, where it is in the order; of an expression of Strings (VariantTextNode), a
    // Variant holding its text; of a call of the workspace (CallValueNode), what it returned, given to the parameter (EmitValueCall).
    private (LocalBuilder[] Payloads, LocalBuilder?[] Values) EmitLibraryArguments(int library, IReadOnlyList<VariantNode> arguments, Label failure)
    {
        var payloads = new LocalBuilder[arguments.Count];
        var values = new LocalBuilder?[arguments.Count];
        var order = _analysis.Libraries[library].Order;
        for (var i = 0; !order.AnyCall && i < arguments.Count; i++)
        {
            EmitLibraryArgument(library, i, arguments[i], payloads, values, failure);
        }

        List<object>? kept = null;
        foreach (var step in order)
        {
            if (!step.CallsOnly)
            {
                EmitLibraryArgument(library, step.Index, arguments[step.Index], payloads, values, failure);
            }
            else if (EmitAhead(_analysis.Libraries[library].CallsAhead[step.Index]!, failure) is { } made)
            {
                (kept ??= []).AddRange(made);
            }
        }

        ForgetAhead(kept);
        return (payloads, values);
    }

    private void EmitLibraryArgument(
        int library, int i, VariantNode argument, LocalBuilder[] payloads, LocalBuilder?[] values, Label failure)
    {
        if (argument is CallValueNode valued)
        {
            payloads[i] = _il.DeclareLocal(typeof(VariantPayload));
            values[i] = _ahead.TryGetValue(valued, out var made) ? (LocalBuilder)made : EmitValueCall(valued, library, i, failure);
            EmitDeclineObject(library, values[i]!, failure);
            return;
        }

        if (argument is VariantValueNode held)
        {
            payloads[i] = _il.DeclareLocal(typeof(VariantPayload));
            values[i] = _il.DeclareLocal(typeof(IRuntimeValue));
            _il.Emit(OpCodes.Ldloc, _variants[held.Slot]);
            _il.Emit(OpCodes.Call, Variants.GetMethod(nameof(VariantOperations.ValueOf))!);

            // a Variant the frame holds in no Variant's cell (a parameter passed an object, an array or a record by value) is read from the frame.
            var read = _il.DefineLabel();
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Brtrue, read);
            _il.Emit(OpCodes.Pop);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldc_I4, held.Slot);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.VariantValueOf))!);
            _il.MarkLabel(read);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, values[i]!);
            _il.Emit(OpCodes.Brfalse, failure);
            EmitDeclineObject(library, values[i]!, failure);
            return;
        }

        // an element of an array of Variants: what it holds when it is read, in its cell, found where it is in the order. One outside its dimension,
        // or that holds an array or a record, is the interpreter's.
        if (argument is VariantElementValueNode element)
        {
            payloads[i] = _il.DeclareLocal(typeof(VariantPayload));
            values[i] = _il.DeclareLocal(typeof(IRuntimeValue));
            var cell = EmitElementCellOf(element.Element.Array, element.Element.Subscripts, nameof(ArrayOperations.VariantElement), null, failure);
            _il.Emit(OpCodes.Ldloc, cell);
            _il.Emit(OpCodes.Call, Variants.GetMethod(nameof(VariantOperations.ValueOf))!);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, values[i]!);
            _il.Emit(OpCodes.Brfalse, failure);
            EmitDeclineObject(library, values[i]!, failure);
            return;
        }

        // an expression of Strings: a Variant holding its text, or for a String parameter its text, where it is in the order.
        if (argument is VariantTextNode or StringArgumentNode)
        {
            var (given, toValue) = argument is VariantTextNode variant
                ? (variant.Text, nameof(CompiledActivation.TextArgument))
                : (((StringArgumentNode)argument).Text, nameof(CompiledActivation.StringArgument));
            payloads[i] = _il.DeclareLocal(typeof(VariantPayload));
            values[i] = _il.DeclareLocal(typeof(IRuntimeValue));
            _il.Emit(OpCodes.Ldloc, EmitTextInto(given, failure));
            _il.Emit(OpCodes.Call, Activation.GetMethod(toValue)!);
            _il.Emit(OpCodes.Stloc, values[i]!);
            return;
        }

        payloads[i] = EmitVariant(argument, failure);
    }

    // a function that reads the default member of an object is not given one: the instruction is the interpreter's from its start, or, after a call inside it,
    // from where what was evaluated is known (CompiledLibraryCall.ReadsDefaultMembers).
    private void EmitDeclineObject(int library, LocalBuilder value, Label failure)
    {
        if (_analysis.Libraries[library].ReadsDefaultMembers)
        {
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Call, Variants.GetMethod(nameof(VariantOperations.IsAnObject))!);
            _il.Emit(OpCodes.Brtrue, Fail(failure));
        }
    }

    // the call made as a nested call is (EmitNestedCall), then what it returned taken and given to the parameter (CompiledActivation.TakeReturnedValue),
    // which the interpreter is given known from then on, as what a call that returns an object returned is (EmitObjectCall): the call is not made again. An
    // error giving it is the interpreter's, at the call.
    private LocalBuilder EmitValueCall(CallValueNode node, int library, int index, Label failure)
    {
        var offset = _knowingAt;
        _ = EmitCallOf(new CallStep(offset, node.Callee, node.Arguments, CallStep.NoResult, node.Receiver)
        {
            WithAt = node.WithAt, ReceiverField = node.ReceiverField, ReceiverCall = node.ReceiverCall,
        }, failure);

        var returned = _il.DeclareLocal(typeof(object));
        var value = _il.DeclareLocal(typeof(IRuntimeValue));
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, offset);
        _il.Emit(OpCodes.Ldc_I4, library);
        _il.Emit(OpCodes.Ldc_I4, index);
        _il.Emit(OpCodes.Ldc_I4, node.Syntax);
        _il.Emit(OpCodes.Ldloca, value);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TakeReturnedValue))!);
        _il.Emit(OpCodes.Stloc, returned);
        _called = true;
        _known.Add(new KnownLocal(node.Syntax, default, returned, IsObject: true));
        _il.Emit(OpCodes.Ldloc, value);
        _il.Emit(OpCodes.Brfalse, Fail(CallFailedAt(offset)));
        EmitAfterNestedCall(offset);
        return value;
    }

    // what CallLibrary and CallLibraryVariant are given before what they return: the call, the payloads of the arguments, and the values of those that are
    // given what a Variant variable holds; CallLibraryMember, the object it is called on too.
    private void LoadLibraryArguments(int offset, int library, LocalBuilder[] payloads, LocalBuilder?[] values, LocalBuilder? receiver = null)
    {
        // an extension's procedure can call the program back. A standard library function that compiled code calls runs none of the program's code.
        if (_analysis.Libraries[library].IsExtension)
        {
            EmitOpenElementBlocks(offset);
        }

        for (var i = 3; i < payloads.Length; i++)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldc_I4, library);
            _il.Emit(OpCodes.Ldc_I4, i);
            _il.Emit(OpCodes.Ldloc, payloads[i]);
            LoadValue(i);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.GiveLibraryArgument))!);
        }

        var none = payloads.Length < 3 ? _il.DeclareLocal(typeof(VariantPayload)) : null;
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, offset);
        _il.Emit(OpCodes.Ldc_I4, library);
        if (receiver is not null)
        {
            _il.Emit(OpCodes.Ldloc, receiver);
        }

        _il.Emit(OpCodes.Ldc_I4, payloads.Length);
        for (var i = 0; i < 3; i++)
        {
            _il.Emit(OpCodes.Ldloc, i < payloads.Length ? payloads[i] : none!);
        }

        for (var i = 0; i < 3; i++)
        {
            LoadValue(i);
        }

        void LoadValue(int i)
        {
            if (i < values.Length && values[i] is { } value)
            {
                _il.Emit(OpCodes.Ldloc, value);
            }
            else
            {
                _il.Emit(OpCodes.Ldnull);
            }
        }
    }
}
