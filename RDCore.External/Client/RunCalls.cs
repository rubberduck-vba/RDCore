namespace RDCore.External.Client;

/// <summary>
/// The calls one run of a program makes to the external host, so that stopping the run ends the call it waits for.
/// </summary>
/// <remarks>
/// <para>
/// A call to an automation server's object, or of a <c>Declare</c>d procedure, waits until it returns, which may be never: a query in a deadlock, a server
/// that shows a dialog nobody sees. Once the run is stopped, a call still in progress after <see cref="ExternalHost.StopGrace"/> is ended. Nothing can
/// interrupt a call from outside the process that makes it, so the external host is ended with it, and the next call that needs one starts another.
/// </para>
/// <para>
/// The sessions of an environment host share its external host, whose automation calls are made one at a time. A run whose call only waits for another
/// run's to be over stops waiting, and the external host stays.
/// </para>
/// <para>
/// A run that was given nothing that ends it (<see cref="EndsWith"/>) ends no call. Its calls count all the same: another run's call may wait behind them.
/// </para>
/// </remarks>
/// <param name="host">The external host the calls are made by.</param>
public sealed class RunCalls(ExternalHost host)
{
    // the run whose code this thread runs, and whether the thread lets go of a stopped run's objects without waiting for the answers.
    [ThreadStatic]
    private static RunCalls? t_current;

    [ThreadStatic]
    private static bool t_lettingGo;

    private readonly CancellationTokenSource _left = new();
    private CancellationToken _end;
    private volatile bool _ending;
    private volatile bool _isCut;
    private volatile bool _wasCut;
    private volatile bool _leftOneBehind;
    private ITimer? _grace;

    /// <summary>
    /// The run whose code the current thread runs, if one does.
    /// </summary>
    internal static RunCalls? Current => t_current;

    /// <summary>
    /// Whether what the current thread lets go of is let go of without waiting for the external host to answer: the run it is of was stopped.
    /// </summary>
    internal static bool LetsGoWithoutWaiting => t_lettingGo || t_current is { IsStopped: true };

    /// <summary>
    /// Whether the run is given what ends its calls, and so can stop waiting for one.
    /// </summary>
    internal bool CanEnd => _end.CanBeCanceled;

    /// <summary>
    /// Whether the run was stopped: it makes no other call.
    /// </summary>
    internal bool IsStopped => _ending || _end.IsCancellationRequested;

    /// <summary>
    /// Cancelled when the run stops waiting for a call that waits for another run's.
    /// </summary>
    internal CancellationToken Left => _left.Token;

    /// <summary>
    /// Whether the run in progress lost a call to its stop: one that was ended, or one that was not made. What such a call answered is not the program's.
    /// </summary>
    public bool IsCut => _isCut;

    /// <summary>
    /// Whether the run lost a call to its stop, once it is over too.
    /// </summary>
    public bool WasCut => _wasCut;

    /// <summary>
    /// Whether the run stopped waiting for a call that the external host has still to make: what is let go of afterwards waits behind that call
    /// (<see cref="LettingGo"/>).
    /// </summary>
    public bool LeftOneBehind => _leftOneBehind;

    /// <summary>
    /// Says the current thread runs the code of <paramref name="run"/>, until what is returned is disposed of.
    /// </summary>
    /// <param name="run">The run; <see langword="null"/> leaves the thread as it is.</param>
    /// <returns>What says the thread runs what it ran before.</returns>
    public static ThreadScope OnThisThread(RunCalls? run)
    {
        var outer = new ThreadScope(t_current, t_lettingGo);
        t_current = run ?? t_current;
        return outer;
    }

    /// <summary>
    /// Says the current thread lets go of what a stopped run held, without waiting for the external host to answer, until what is returned is disposed of.
    /// </summary>
    /// <returns>What says the thread waits again.</returns>
    public static ThreadScope LettingGo()
    {
        var outer = new ThreadScope(t_current, t_lettingGo);
        t_lettingGo = true;
        return outer;
    }

    /// <summary>
    /// Gives the run what ends it, until what is returned is disposed of: once <paramref name="end"/> is cancelled, the run makes no other call, and the
    /// one it waits for is ended after <see cref="ExternalHost.StopGrace"/>.
    /// </summary>
    /// <param name="end">Cancelled when the run is ended, and not when it is paused.</param>
    /// <returns>What says the run is over.</returns>
    public IDisposable EndsWith(CancellationToken end)
    {
        _end = end;
        return new Ends(this, end.UnsafeRegister(static run => ((RunCalls)run!).EndTheCall(), this));
    }

    /// <summary>
    /// Ends the call the run waits for, as its end does: for a program that is ended while it waits at a stop, in a handler of an event the call raised.
    /// </summary>
    /// <remarks>Does nothing for a run that waits for no call.</remarks>
    public void EndTheCall()
    {
        _ending = true;
        host.EndCallsOf(this);
    }

    /// <summary>
    /// Calls <paramref name="then"/> once the grace of a stop is over.
    /// </summary>
    /// <param name="clock">What times the grace.</param>
    /// <param name="then">What is done about the call that is still in progress.</param>
    internal void AfterTheGrace(TimeProvider clock, Action then)
    {
        var timer = clock.CreateTimer(static state => ((Action)state!)(), then, ExternalHost.StopGrace, Timeout.InfiniteTimeSpan);
        Interlocked.Exchange(ref _grace, timer)?.Dispose();
    }

    /// <summary>
    /// Says the run lost a call to its stop.
    /// </summary>
    /// <param name="leaving">Whether the call is one that waits for another run's, and is left to the external host.</param>
    internal void Cut(bool leaving = false)
    {
        _isCut = true;
        _wasCut = true;
        _leftOneBehind |= leaving;
    }

    /// <summary>
    /// Stops waiting for the call that waits for another run's.
    /// </summary>
    internal void Leave() => _left.Cancel();

    // the code of the run's session may be run again by the same pipeline once the run is over, by an event of an object the session kept: it is not the
    // stopped run's.
    private void Over()
    {
        Interlocked.Exchange(ref _grace, null)?.Dispose();
        _end = default;
        _ending = false;
        _isCut = false;
    }

    private sealed class Ends(RunCalls run, CancellationTokenRegistration registration) : IDisposable
    {
        public void Dispose()
        {
            registration.Dispose();
            run.Over();
        }
    }

    /// <summary>
    /// What a thread ran before <see cref="OnThisThread"/> or <see cref="LettingGo"/>, which it runs again once this is disposed of on that thread.
    /// </summary>
    public readonly struct ThreadScope : IDisposable
    {
        private readonly RunCalls? _current;
        private readonly bool _lettingGo;

        internal ThreadScope(RunCalls? current, bool lettingGo) => (_current, _lettingGo) = (current, lettingGo);

        /// <inheritdoc/>
        public void Dispose() => (t_current, t_lettingGo) = (_current, _lettingGo);
    }
}
