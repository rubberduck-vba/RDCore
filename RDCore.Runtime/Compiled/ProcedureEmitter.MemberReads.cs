using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using System.Reflection.Emit;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a public variable of an object it reads, scalar or String, and of Err.Number.
internal sealed partial class ProcedureEmitter
{
    // Err.Number, where the session holds it (CompiledActivation.TryReadErrNumber).
    private Operand EmitErrNumber(Label failure)
    {
        var number = _il.DeclareLocal(typeof(long));
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldloca, number);
        _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.TryReadErrNumber))!);
        _il.Emit(OpCodes.Brfalse, Fail(failure));
        return new Operand(number, 0, 0);
    }

    // the variable read of the object a variable or an object field of a record refers to, of the object of a With block, or of what a call returned, in
    // the cell compiled code took it into (CompiledActivation.TryReadMemberField); one compiled code cannot read fails the instruction, which the interpreter
    // makes from its start, or from where what was evaluated of it is known.
    private Operand EmitMemberField(MemberFieldNode field, Label failure)
    {
        var integral = _il.DeclareLocal(typeof(long));
        var floating = _il.DeclareLocal(typeof(double));
        var held = field.ReceiverField is { } path ? EmitObjectFieldCell(path, failure)
            : field.ReceiverCall is { } returned ? EmitObjectCall(returned, failure)
            : null;
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, field.Field);
        var ofWith = EmitReceiver(field.WithAt, held, field.Receiver);
        _il.Emit(OpCodes.Ldloca, integral);
        _il.Emit(OpCodes.Ldloca, floating);
        _il.Emit(OpCodes.Call, Activation.GetMethod(ofWith
            ? nameof(CompiledActivation.TryReadMemberFieldOfWith)
            : nameof(CompiledActivation.TryReadMemberField))!);
        _il.Emit(OpCodes.Brfalse, Fail(field.Receiver is { } receiver ? ReceiverFailure(receiver, failure) : failure));
        return new Operand(ScalarKinds.IsIntegral(field.Kind) ? integral : floating, 0, 0);
    }

    // the text of a String public variable of an object, into text, read as EmitMemberField reads a scalar one (CompiledActivation.TryReadMemberText).
    private void EmitMemberText(MemberTextNode member, LocalBuilder text, Label failure)
    {
        var held = member.ReceiverField is { } path ? EmitObjectFieldCell(path, failure) : null;
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, member.Field);
        var ofWith = EmitReceiver(member.WithAt, held, member.Receiver);
        _il.Emit(OpCodes.Ldloca, text);
        _il.Emit(OpCodes.Call, Activation.GetMethod(ofWith
            ? nameof(CompiledActivation.TryReadMemberTextOfWith)
            : nameof(CompiledActivation.TryReadMemberText))!);
        _il.Emit(OpCodes.Brfalse, Fail(member.Receiver is { } receiver ? ReceiverFailure(receiver, failure) : failure));
    }

    // where an instruction goes when compiled code cannot read or call a member of the variable in receiver. For one whose object is made when it is read
    // (IsMadeWhenRead), holding no object yet, or none since a Set of it to Nothing, is not an error: the interpreter runs the instruction alone, which makes
    // the object (MS-VBAL §5.2.3.1.4), and compiled code goes on after it. For any other variable, failure.
    private Label ReceiverFailure(int receiver, Label failure) => IsMadeWhenRead(receiver) ? RecoverAt(_knowingAt) : failure;

    // whether the variable in slot is the default instance of a class, or one declared As New.
    private bool IsMadeWhenRead(int slot)
        => _analysis.SlotSymbols.TryGetValue(slot, out var symbol)
            && (symbol is VBPredeclaredInstanceSymbol || symbol.GetProperty(SymbolProperties.AutoInstantiated));

    // for a member of a class of the standard library, called on the object in instance, read from the variable in slot: where that is one whose object is
    // made when it is read, and instance is null, the interpreter runs the instruction alone (as ReceiverFailure says), before the arguments of the call
    // are evaluated.
    private void EmitMissingReceiver(int? slot, LocalBuilder instance)
    {
        if (slot is { } receiver && IsMadeWhenRead(receiver))
        {
            _il.Emit(OpCodes.Ldloc, instance);
            _il.Emit(OpCodes.Brfalse, Fail(RecoverAt(_knowingAt)));
        }
    }

    // the object a member is read, assigned or called on, as the activation's support method is given it (ProcedureAnalysis.ReceiverOf): the offset of the
    // With statement of the enclosing With block, whose object the activation finds where the interpreter holds it, or else the cell held (the one a
    // record's object field or what a call returned is in, which the caller reads where the interpreter reads it), or else the object variable's or Me's in
    // its slot, or the function result's cell (CompiledActivation.ResultReceiver). Whether it is the With block's, which the support method's OfWith form
    // is given.
    private bool EmitReceiver(int? withAt, LocalBuilder? held, int? receiver)
    {
        if (withAt is { } with)
        {
            _il.Emit(OpCodes.Ldc_I4, with);
            return true;
        }

        if (held is null && receiver == SetStep.Result)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, Activation.GetMethod(nameof(CompiledActivation.ResultReceiver))!);
            return false;
        }

        _il.Emit(OpCodes.Ldloc, held ?? _objects[receiver!.Value]);
        return false;
    }
}
