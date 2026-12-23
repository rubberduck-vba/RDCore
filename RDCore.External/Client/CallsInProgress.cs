using RDCore.External.Native;
using RDCore.External.Protocol;

namespace RDCore.External.Client;

/// <summary>
/// The calls that wait for an answer of one process of the external host, in the order they were sent, each with the run that makes it.
/// </summary>
/// <remarks>
/// The process makes its automation calls one at a time, on the one thread its objects live on: the first that waits is the one being made, and the others
/// wait for it. A call a handler of an event makes is made inside the call that raised the event, and a <c>Declare</c>d procedure is called on a thread of its own.
/// </remarks>
internal sealed class CallsInProgress
{
    private readonly List<Call> _calls = [];
    private long _last;

    // how the process makes a call: in turn, or without waiting for the others.
    private enum Making
    {
        InTurn,
        InAnEvent,
        OnItsOwn,
    }

    // CanLeave: the run waits for the call in a way it can stop. IsLeft: it stopped, and the process has still to make the call or to finish it.
    private readonly record struct Call(long Number, RunCalls? Run, Making Making, bool CanLeave, bool IsLeft);

    /// <summary>
    /// What a stopped run waits for.
    /// </summary>
    public enum Waits
    {
        /// <summary>
        /// Nothing: its call returned.
        /// </summary>
        ForNothing,

        /// <summary>
        /// A call of its own, which the process is making.
        /// </summary>
        ForItsOwnCall,

        /// <summary>
        /// Another run's call, before its own is made, and it can stop waiting.
        /// </summary>
        BehindAnother,

        /// <summary>
        /// Another run's call, before its own is made, and it cannot stop waiting.
        /// </summary>
        BehindAnotherForGood,
    }

    /// <summary>
    /// Adds a call that is about to be sent.
    /// </summary>
    /// <param name="method">The method it calls.</param>
    /// <param name="request">What it is called with.</param>
    /// <param name="run">The run that makes it, if one does.</param>
    /// <param name="canLeave">Whether it waits behind another run's call, and its run has to be able to stop waiting.</param>
    /// <returns>Its number, which <see cref="Remove"/> takes; <c>0</c> for a call that is not followed, such as one about a form.</returns>
    /// <exception cref="ExternalHostStoppedException">The run was stopped: it makes no other call.</exception>
    public long Add<TParams>(string method, TParams request, RunCalls? run, out bool canLeave)
    {
        canLeave = false;
        Making making;
        if (method.StartsWith(ExternalProtocol.AutomationArea, StringComparison.Ordinal))
        {
            making = request is AutomationRequest { HandlingEvent: not 0 } ? Making.InAnEvent : Making.InTurn;
        }
        else if (method == ExternalProtocol.NativeCall)
        {
            making = Making.OnItsOwn;
        }
        else
        {
            return 0;
        }

        lock (_calls)
        {
            // read with the lock held: a run that is stopped from here on finds the call.
            if (run is { IsStopped: true })
            {
                run.Cut();
                throw new ExternalHostStoppedException();
            }

            canLeave = making is Making.InTurn && run is { CanEnd: true } && IsBehindAnother(run, _calls.Count);
            _calls.Add(new Call(++_last, run, making, canLeave, IsLeft: false));
            return _last;
        }
    }

    /// <summary>
    /// Removes a call that was answered, or that never will be.
    /// </summary>
    /// <param name="number">Its number, as <see cref="Add{TParams}"/> gave it.</param>
    public void Remove(long number)
    {
        if (number == 0)
        {
            return;
        }

        lock (_calls)
        {
            // the last one sent is the likeliest: a run waits for one call at a time.
            for (var index = _calls.Count - 1; index >= 0; index--)
            {
                if (_calls[index].Number == number)
                {
                    _calls.RemoveAt(index);
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="run"/> waits for a call.
    /// </summary>
    /// <param name="run">The run.</param>
    public bool Has(RunCalls run)
    {
        lock (_calls)
        {
            return _calls.Exists(call => call.Run == run && !call.IsLeft);
        }
    }

    /// <summary>
    /// Takes the calls of a stopped run from it, unless it waits behind another run's call and cannot stop.
    /// </summary>
    /// <param name="run">The run.</param>
    /// <returns>What the run waits for, which says how its wait is ended.</returns>
    public Waits TakeFrom(RunCalls run)
    {
        lock (_calls)
        {
            var first = _calls.FindIndex(call => call.Run == run && !call.IsLeft);
            if (first < 0)
            {
                return Waits.ForNothing;
            }

            var own = _calls.Exists(call => call.Run == run && call.Making is not Making.InTurn);
            if (own || !IsBehindAnother(run, first))
            {
                run.Cut();
                return Waits.ForItsOwnCall;
            }

            if (_calls.Exists(call => call.Run == run && !call.IsLeft && !call.CanLeave))
            {
                return Waits.BehindAnotherForGood;
            }

            for (var index = first; index < _calls.Count; index++)
            {
                if (_calls[index].Run == run)
                {
                    _calls[index] = _calls[index] with { IsLeft = true };
                }
            }

            run.Cut(leaving: true);
            return Waits.BehindAnother;
        }
    }

    // whether one of the first calls, up to a place, is one the process makes before the run's: another's, that somebody still waits for. One that its run
    // left keeps nobody else's process alive. Asked for every call: no lambda, which would allocate.
    private bool IsBehindAnother(RunCalls run, int place)
    {
        for (var index = 0; index < place; index++)
        {
            var call = _calls[index];
            if (call.Run != run && !call.IsLeft && call.Making is not Making.OnItsOwn)
            {
                return true;
            }
        }

        return false;
    }
}
