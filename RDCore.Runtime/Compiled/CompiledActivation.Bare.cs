using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Values.Runtime;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Compiled;

// the calls the activation makes with no activation of the callee (BareCallees).
public sealed partial class CompiledActivation
{
    // how many calls bare forms make before the next looks whether the program is to stop.
    private const int BareCallsUntilLook = 10_000;

    private int _bareUntilLook = BareCallsUntilLook;

    /// <summary>
    /// Whether the call numbered <paramref name="callee"/> of the body is tried with no activation (<see cref="BareForm"/>), which compiled code asks before
    /// it makes one of a procedure that has such a form: when it could enter the procedure directly (<see cref="EnterDirectly"/>), no debugger is attached,
    /// the call was made before, every procedure the form reaches is what the program has now, and the form has not given up too often.
    /// </summary>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="entry">The form's address, when it is tried.</param>
    /// <returns>
    /// How many activations the call stack has room for, the call's included, which the form counts down: it gives up where an activation would find no room,
    /// so error 28 is raised at the depth it always is. <c>0</c> when the call is made as any other is.
    /// </returns>
    public int TryBare(int callee, out nint entry)
    {
        var direct = _body.Directs[callee]!;
        entry = 0;
        if (direct.Bare is not { } form)
        {
            return 0;
        }

        entry = form.Entry;
        if (!form.IsTried || !MayEnterDirectly() || IsDebugged || _stack is not { PlacesLeft: > 0 and var left }
            || (entry == 0 || direct.BareImage is not { } image || !ReferenceEquals(image, _invoker.Image)) && !ReachesWhatTheProgramHas(direct, ref entry))
        {
            return 0;
        }

        _body.CountBareCall();
        return left;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ReachesWhatTheProgramHas(DirectCall direct, ref nint entry)
    {
        if (!direct.WasMade || _invoker.Image is not { } image)
        {
            direct.WasMade = true;
            return false;
        }

        var form = direct.Bare!;
        if (!IsWhatTheProgramHas(form))
        {
            return false;
        }

        direct.BareImage = image;
        entry = form.Entry;
        return true;
    }

    // whether the form, written and compiled now if it wasn't, and every other it reaches are of the bodies the program has; no call is made of it again if not.
    private bool IsWhatTheProgramHas(BareForm form)
    {
        if (_invoker.PreparesBare(form) && form.Reached.All(reached => ReferenceEquals(_invoker.BodyOf(reached.Procedure), reached.List)))
        {
            return true;
        }

        form.Drop();
        return false;
    }

    /// <summary>
    /// The call numbered <paramref name="callee"/> of the body, tried with no activation, gave up: it is about to be made as any other is.
    /// </summary>
    /// <param name="callee">The number of the call among the body's callees.</param>
    public void GaveUp(int callee)
    {
        _body.Directs[callee]!.Bare!.GiveUp();
        _body.CountGivenUp();
    }

    /// <summary>
    /// Whether the call numbered <paramref name="callee"/> of the body, of a member of the object the variable whose cell is <paramref name="cell"/> refers
    /// to, is tried with no activation, as <see cref="TryBare"/> says of a procedure: when the member the object's class invokes for it
    /// (<see cref="CanCallMember"/>) has such a form, and each field of the object that form reaches is held in a cell of its type. Not on <c>Nothing</c>, whose
    /// error 91 is the call's made as any other.
    /// </summary>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="cell">The cell of the object variable the member is called on.</param>
    /// <param name="entry">The form's address, when it is tried.</param>
    /// <param name="cells">The cells of the object's fields the form reaches, when it is tried.</param>
    /// <returns>How many activations the call stack has room for, as <see cref="TryBare"/> returns it; <c>0</c> when the call is made as any other is.</returns>
    public int TryBareMember(int callee, object? cell, out nint entry, out object?[]? cells)
    {
        if (_body.Callees[callee].BareRefusals < MostBareRefusals && ObjectOperations.TryRead(cell, out var target))
        {
            return TryBareOn(callee, target, out entry, out cells);
        }

        (entry, cells) = (0, null);
        return 0;
    }

    /// <summary>
    /// Whether the call numbered <paramref name="callee"/> of the body, of a member of the object of the <c>With</c> block opened at <paramref name="opener"/>
    /// (MS-VBAL §5.4.2.21), is tried with no activation, as <see cref="TryBareMember"/> says of one of the object a variable refers to.
    /// </summary>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="opener">The offset of the <c>With</c> statement of the block.</param>
    /// <param name="entry">The form's address, when it is tried.</param>
    /// <param name="cells">The cells of the object's fields the form reaches, when it is tried.</param>
    /// <returns>How many activations the call stack has room for; <c>0</c> when the call is made as any other is.</returns>
    public int TryBareMemberOfWith(int callee, int opener, out nint entry, out object?[]? cells)
    {
        if (_body.Callees[callee].BareRefusals < MostBareRefusals && ReferenceOfBlock(opener) is VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var target })
        {
            return TryBareOn(callee, target, out entry, out cells);
        }

        (entry, cells) = (0, null);
        return 0;
    }

    // how many times in a row a call looks for a member it calls with no activation and finds one it can't call so, before it stops looking.
    private const int MostBareRefusals = 4;

    // what each call of a member of an object found the last time it was made with no activation, by the number of the call: the activation's own, as the cells
    // its member accesses find are (_memberFieldCells), and kept with it while it is a spare of its place of the stack.
    private BareMember?[]? _bareMembers;

    // the member a call was last made of with no activation, and the object it was made on: both are found again when the object is another, when anything a
    // call made directly depends on changed (a class defined again among it, DirectEntryEpoch), when the program has other bodies, when the form is no longer
    // tried or when a field is no longer held in the cell found. The object is known by its identity, which no other is ever given, and is not kept: of it, the
    // call has its slots, which it empties when it is destroyed (ObjectInstance.Slots), and the cells of a few scalars.
    private sealed class BareMember
    {
        public VBRuntimeObjectId Object;
        public object?[] Slots = [];
        public long At = -1;
        public object? Image;
        public BareForm? Form;
        public int[] Indices = [];
        public object?[] Cells = [];

        // whether the object still holds each field in the cell found: one given an address since, by VarPtr, is held otherwise.
        public bool HoldsItsCells()
        {
            var (slots, indices, cells) = (Slots, Indices, Cells);
            for (var i = 0; i < indices.Length; i++)
            {
                if ((uint)indices[i] >= (uint)slots.Length || !ReferenceEquals(slots[indices[i]], cells[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public void LetGo()
        {
            (Object, Slots, At, Image, Form, Indices) = (default, [], -1, null, null, []);
            Array.Clear(Cells);
        }
    }

    // what the calls found is let go of with the call the activation returned from (LetGoAfterCall): the invoker keeps the activation after the program ends, and
    // the members may be of classes edited before the next one starts.
    private void LetGoOfBareMembers()
    {
        foreach (var member in _bareMembers ?? [])
        {
            member?.LetGo();
        }
    }

    private int TryBareOn(int callee, VBRuntimeObjectId target, out nint entry, out object?[]? cells)
    {
        (entry, cells) = (0, null);
        if (target.Equals(default(VBRuntimeObjectId)) || !MayEnterDirectly() || IsDebugged || _stack is not { PlacesLeft: > 0 and var left })
        {
            return 0;
        }

        var member = _bareMembers?[callee];
        if (member is null || !member.Object.Equals(target) || member.At != _directAt || _directAt < 0 || !ReferenceEquals(member.Image, _invoker.Image)
            || !member.Form!.IsTried || !member.HoldsItsCells())
        {
            member = FindBareMember(callee, target);
            if (member is null)
            {
                return 0;
            }
        }

        (entry, cells) = (member.Form!.Entry, member.Cells);
        _body.Callees[callee].BareRefusals = 0;
        _body.CountBareCall();
        return left;
    }

    // the member the call invokes on the object, its form ready to be called, and the cells of the object's fields the form reaches, kept for the next call;
    // none when this call is not made so. One whose member, or whose object, is not one to call so is counted (CompiledCallee.BareRefusals). One that may be
    // yet is not counted: a member whose first calls are still to be made, or that no compiled code called before.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private BareMember? FindBareMember(int callee, VBRuntimeObjectId target)
    {
        var called = _body.Callees[callee];
        if (!TryGetInstance(target, out var found) || found is not ObjectInstance instance || MemberOf(called, instance) is not { } symbol || !Takes(called, symbol))
        {
            called.BareRefusals++;
            return null;
        }

        if (_invoker.Image is not { } image || EntryOf(called, symbol) is not { } entered)
        {
            return null;
        }

        if (entered.Body.Bare is not { Exists: not false, IsTried: true } form)
        {
            called.BareRefusals++;
            return null;
        }

        if (!form.WasCalledOnAnObject)
        {
            form.WasCalledOnAnObject = true;
            return null;
        }

        var member = (_bareMembers ??= new BareMember?[_body.Callees.Length])[callee];
        if ((form.Entry == 0 || member is null || !ReferenceEquals(member.Form, form) || !ReferenceEquals(member.Image, image)) && !IsWhatTheProgramHas(form))
        {
            return null;
        }

        // what was found last is overwritten where it is kept: an object called after another allocates nothing.
        var fields = entered.Body.Fields;
        member ??= _bareMembers[callee] = new BareMember();
        member.Object = default;
        if (member.Cells.Length != fields.Count)
        {
            member.Cells = new object?[fields.Count];
        }

        member.Indices = IndicesOn(entered.Body, instance);
        for (var i = 0; i < member.Cells.Length; i++)
        {
            if (ScalarCellOf(instance, member.Indices[i], fields[i]) is not { } cell)
            {
                called.BareRefusals++;
                return null;
            }

            member.Cells[i] = cell;
        }

        (member.Object, member.Slots, member.At, member.Image, member.Form) = (target, instance.Slots, _directAt, image, form);
        return member;
    }

    // the cell the slot of a field of the object holds, made when the field still holds what every object's starts as; none for one that was given an address.
    private static object? ScalarCellOf(ObjectInstance instance, int index, CompiledField field)
        => index >= 0 && (instance.HeldCellOf(index) ?? (instance.TryResolve(index, out _) ? instance.HeldCellOf(index) : null)) is ScalarCell cell
            ? CellOfKind(field, cell)
            : null;

    /// <summary>
    /// The call numbered <paramref name="callee"/> of the body, of a member of an object, tried with no activation, gave up: it is about to be made as any
    /// other is.
    /// </summary>
    /// <param name="callee">The number of the call among the body's callees.</param>
    public void MemberGaveUp(int callee)
    {
        _bareMembers![callee]!.Form!.GiveUp();
        _body.CountGivenUp();
    }

    /// <summary>
    /// Whether a bare form, with <paramref name="left"/> places left on the call stack, its own included, may make a call of another. Not when the stack has
    /// no room for one more; nor, looked at every 16 places, when the thread is near the end of its own; nor, looked at every 10,000 calls, when the
    /// program is to stop. A debugger is given the program before it starts, so none is attached meanwhile.
    /// </summary>
    /// <param name="left">The places left.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MayCallBare(int left) => --_bareUntilLook > 0 && (left & 15) != 1 || LooksBeforeBare(left);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool LooksBeforeBare(int left)
    {
        if (left <= 1 || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return false;
        }

        if (_bareUntilLook > 0)
        {
            return true;
        }

        _bareUntilLook = BareCallsUntilLook;
        return !_executor.IsCancellationPending;
    }
}
