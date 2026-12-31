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
        if (!_invoker.PreparesBare(form) || form.Reached.Any(reached => !ReferenceEquals(_invoker.BodyOf(reached.Procedure), reached.List)))
        {
            form.Drop();
            return false;
        }

        direct.BareImage = image;
        entry = form.Entry;
        return true;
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
