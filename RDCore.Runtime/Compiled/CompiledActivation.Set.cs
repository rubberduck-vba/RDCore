using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a Set statement.
public sealed partial class CompiledActivation
{
    /// <summary>
    /// <c>Set</c> of the object variable in <paramref name="slot"/>, held in <paramref name="target"/>, to the object held in <paramref name="source"/>, or to
    /// <c>Nothing</c> (MS-VBAL §5.4.3.9): as <c>ExecuteSetAssignment</c> assigns it, the value Set-coerced to the variable's declared type, stored, then
    /// counted, and what the variable held before let go of (<c>ObjectReferences.Rebind</c>).
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the interpreter runs the statement: a cell compiled code does not read, a value that does not Set-coerce (the
    /// interpreter raises its error), or an object the variable held that letting go of would destroy, whose <c>Terminate</c> is the interpreter's to run
    /// (MS-VBAL §5.3.1.10).
    /// </returns>
    public bool TrySet(int slot, object? target, object? source, bool nothing)
        // the variable's declared type is read only when it does not hold the object already: a Set of the same object, most of a loop's, never asks for it.
        => !FailsAccessAtRandom() && target is ValueBindingHandle holder
            && (HoldsAlready(holder, source, nothing) || Rebound(holder, ((ITypedSymbol)_body.SlotSymbols[slot]).ResolvedType, source, nothing));

    /// <summary>
    /// <c>Set</c> of the object field at <paramref name="index"/> of <paramref name="record"/> to the object held in <paramref name="source"/>, or to
    /// <c>Nothing</c> (MS-VBAL §5.4.3.9): as <c>LetAssignmentEvaluator.SetField</c> assigns it, the value Set-coerced to the field's declared type, stored in the
    /// field's cell, then counted there, and what the field held before let go of.
    /// </summary>
    /// <returns><see langword="false"/> when the interpreter runs the statement, as for <see cref="TrySet"/>, or when there is no record or no such field.</returns>
    public bool TrySetField(object? record, int index, object? source, bool nothing)
        => !FailsAccessAtRandom() && record is VBUserDefinedTypeValue held && index < held.Fields.Length && held.Fields[index].ResolvedType is { } declared
            && RecordOperations.ObjectField(held, index) is ValueBindingHandle cell && TrySetIn(cell, declared, source, nothing);

    /// <summary>
    /// <c>Set</c> of the element held in <paramref name="cell"/>, of the array of objects held in <paramref name="holder"/>, to the object held in
    /// <paramref name="source"/>, or to <c>Nothing</c> (MS-VBAL §5.4.3.9): as <c>LetAssignmentEvaluator.AssignElementOf</c> assigns it, the value Set-coerced to
    /// the type of the array's elements, stored in the element's cell, then counted there, and what the element held before let go of.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the interpreter runs the statement, as for <see cref="TrySet"/>, or when there is no such element, which raises error 9.
    /// </returns>
    public bool TrySetElement(object? holder, object? cell, object? source, bool nothing)
        => !FailsAccessAtRandom() && cell is ValueBindingHandle element && ArrayOperations.KnownArray(holder) is { ItemType: var declared }
            && TrySetIn(element, declared, source, nothing);

    // the Set of what holder holds, an object's cell, to source's object, or Nothing, Set-coerced to declared.
    private bool TrySetIn(ValueBindingHandle holder, VBType declared, object? source, bool nothing)
        => HoldsAlready(holder, source, nothing) || Rebound(holder, declared, source, nothing);

    // the Set of what holder holds to source's object, or Nothing, Set-coerced to declared, when holder does not hold it already.
    private bool Rebound(ValueBindingHandle holder, VBType declared, object? source, bool nothing)
        => Coerced(source, nothing, declared) is { } reference && Rebind(holder, reference);

    // whether holder holds the object Set to it already, or Nothing when Nothing is: the Set stores what is there, counts it there and lets it go there, which
    // leaves the cell and the object as they were. The object was Set-coerced to the cell's type when it was stored.
    private static bool HoldsAlready(ValueBindingHandle holder, object? source, bool nothing)
        => holder is { IsKnown: true, Value: VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var held } }
            && (nothing ? held.Equals(VBObjectValue.Nothing.Value) : ObjectOperations.TryRead(source, out var instance) && held.Equals(instance));

    // an object's cell, which holds one reference and nothing else, given another, Set-coerced to its type: the object is counted there, and the one the cell
    // held let go of there, as ObjectReferences.Rebind counts them, without walking what the cell holds; false, with nothing stored, when letting go of the
    // one it held would run code, or the cell holds no reference.
    private bool Rebind(ValueBindingHandle holder, IRuntimeValue reference)
    {
        if (holder.Value is not VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var held })
        {
            return false;
        }

        var heldHere = !held.Equals(VBObjectValue.Nothing.Value) && _session.Objects.IsHeldBy(held, holder);
        if (heldHere && _session.Objects.RefCount(held) <= 1 && !DestroysWithoutCode(held))
        {
            return false;
        }

        holder.Store(reference, isKnown: true);
        ObjectReferences.HoldIn(_session, holder, ((VBRuntimeValue<VBRuntimeObjectId>)reference).StoredValue);
        if (heldHere)
        {
            _session.ReleaseReference(held, holder);
        }

        return true;
    }

    /// <summary>
    /// <c>Set</c> of the function result variable to the object held in <paramref name="source"/>, or to <c>Nothing</c> (MS-VBAL §5.3.1, §5.4.3.9): as
    /// <c>ExecuteSetAssignment</c> assigns it, in the frame's result cell (<c>ObjectReferences.AssignResult</c>), which holds it for as long as the activation
    /// runs.
    /// </summary>
    /// <returns><see langword="false"/> when the interpreter runs the statement, as <see cref="TrySet"/>.</returns>
    public bool TrySetResult(object? source, bool nothing)
    {
        // an activation without a frame holds its result in a cell of its own, which its frame is given once it has one (GiveResult).
        if (_frame is null && _body.ResultIsObject)
        {
            return !FailsAccessAtRandom() && TrySetOwnResult(source, nothing);
        }

        if (FailsAccessAtRandom() || Frame is not { Procedure: ITypedSymbol function } frame
            || Coerced(source, nothing, function.ResolvedType) is not { } reference
            || Destroys(ObjectReferences.HeldIn(_session, frame.ResultCell)))
        {
            return false;
        }

        frame.ReturnValue = ObjectReferences.AssignResult(_session, frame.ResultCell, ObjectOperations.ValueOf(reference));
        return true;
    }

    // the reference held in source, or Nothing, as it is, when it Set-coerces to declared (MS-VBAL §5.5.2.2), an object type, which leaves it the reference it
    // is; none when it does not, or the cell holds no reference compiled code reads.
    private IRuntimeValue? Coerced(object? source, bool nothing, VBType declared)
        => nothing ? VBObjectValue.Nothing.RuntimeValue
            : ObjectOperations.ReferenceIn(source) is { } reference && _executor.Expressions.SetCoercion is { } coercion
                && coercion.SetCoerces(_session, ((VBRuntimeValue<VBRuntimeObjectId>)reference).StoredValue, declared)
                    ? reference
                    : null;

    // whether letting go of what a cell held destroys an object that runs code as it goes: the cell is the last that holds it.
    private bool Destroys(ObjectReferences.Held held)
    {
        foreach (var (cell, instance) in held)
        {
            if (_session.Objects.IsHeldBy(instance, cell) && _session.Objects.RefCount(instance) <= 1 && !DestroysWithoutCode(instance))
            {
                return true;
            }
        }

        return false;
    }

    // whether an object that loses its last reference goes without running any code, so that compiled code lets go of it, and the session counts and
    // destroys it as it does for the interpreter (RuntimeSession.ReleaseReference). Its class is VBA code, of the workspace or of a source project it
    // references (a library project's, such as a Collection, lets go of what it holds), is not a form, and has no Terminate handler. Nothing outside the
    // workspace holds it, and the objects it holds, if any, are held by something else too (LetsOthersLive).
    private bool DestroysWithoutCode(VBRuntimeObjectId instance)
        => _session.Symbols.TryGetInstance(instance, out var live) && live is ObjectInstance { Traits: { IsVbaCode: true, IsForm: false, Terminate: null } } held
            && _session.Lifecycle is null or ClassLifecycle && !_session.ExternalObjects.TryGet(instance, out _, out _)
            && (held.HoldsNoObject || LetsOthersLive(held));

    // whether each object the variables and Static locals of an object hold is held by something else too, and so lives on when they let go of it: by more
    // than all of them together.
    private bool LetsOthersLive(ObjectInstance instance)
    {
        var fields = instance.Fields;
        var (holding, fewest) = (0, int.MaxValue);
        for (var i = 0; i < fields.Count; i++)
        {
            Count(fields[i]);
        }

        foreach (var local in instance.StaticLocals)
        {
            Count(local);
        }

        return fewest > holding;

        void Count(Symbol variable)
        {
            if (instance.TryGetBinding(variable, out var cell))
            {
                foreach (var (_, other) in ObjectReferences.HeldIn(_session, cell))
                {
                    holding++;
                    fewest = Math.Min(fewest, _session.Objects.RefCount(other));
                }
            }
        }
    }
}
