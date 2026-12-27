using RDCore.External.Client;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Diagnostics;

namespace RDCore.Runtime.Execution;

/// <inheritdoc cref="ISessionTurn"/>
/// <remarks>
/// The turn is a baton. A program takes it when it starts and gives it up while it waits for a call, and an event takes it for as long as its handlers run; nobody runs without
/// it. What is not the baton is the rule for who may take it: a synchronous event may whenever it is free - which it is, because the program that made the call it was
/// raised by gave it up - and an asynchronous one only when the session is <see cref="IsOpenForEvents">open to them</see>, which is when no program runs or one pumps. Deciding
/// which an event is belongs to whatever received it, which knows whether a call was pending.
/// <para>
/// Each thread has a hold of its own on the baton (<see cref="Hold"/>) and gives up no other, except that code beside a stop is lent the hold of the thread
/// that waits there, and the end of a program gives up the program's. A program starts on the thread of a request and can run on another, so whatever runs its
/// code, or its end, moves the program's hold to its thread first (<see cref="RunProgramHere"/>).
/// </para>
/// <para>
/// Who a thread runs code for is the turn's to know as well: the program, an event of the program, an event of the session, or code beside a program that waits at a
/// stop. An event is the program's when the thread that gave the turn up for it was the program's or an event of the program's, and the code's beside the stop when that
/// code gave it up. One that takes the turn while no program runs is the session's, and so is one its handlers' calls raise.
/// </para>
/// <para>
/// An event raised on the thread that has the turn is raised by what that thread runs (a native function that dispatches the thread's messages, for one)
/// and is handled inside it.
/// </para>
/// <para>
/// The activations of every thread are on the one call stack, so code whose call returned goes on only once the handlers that began above it are done, whether
/// they wait at a stop or for a call of their own. A program that is being ended runs no more code, and on its way to its end waits only for a handler that is at a
/// stop.
/// </para>
/// <para>
/// While a stop is on, no event of the program or of the session begins, and no code of theirs whose call returned goes on. Only the code beside the stop runs, and
/// the handlers of the events its calls raise. The events that waited run after the code that stopped goes on, or before it when such a handler is not done.
/// </para>
/// <para>
/// The program is over once every handler of its events is done, however it ended (<see cref="WaitForHandlers"/>): until then a handler can still use the
/// session, and what it does is of that program.
/// </para>
/// </remarks>
/// <param name="halt">Says whether the session's program is being ended; <see langword="null"/> when nothing does.</param>
internal sealed class SessionTurn(ISessionHalt? halt = null) : ISessionTurn
{
    // who the code a thread runs is for, as far as the turn knows.
    private enum Role
    {
        None,
        Program,
        ProgramEvent,
        SessionEvent,
        Alongside,
        AlongsideEvent,
    }

    // how long an event of the program that waits for a stop to be over serves its thread before it looks again.
    private static readonly TimeSpan HeldServe = TimeSpan.FromMilliseconds(10);

    private readonly SemaphoreSlim _baton = new(1, 1);
    private readonly ThreadLocal<Role> _role = new();
    private readonly ThreadLocal<Action<TimeSpan>?> _serve = new();

    // what each thread has of the turn, made on first use. Code beside a stop has the hold it is lent while it runs (Alongside).
    private readonly ThreadLocal<Hold?> _hold = new();

    // the hold of each program that is not over, the innermost on top. Locked: a program ends on another thread than the one it started on.
    private readonly Stack<Hold> _programHolds = new();

    // the events that wait or are handled on this thread (Waiting), and how many of them _beneath counts.
    private readonly ThreadLocal<(int Waiting, int Counted)> _mine = new();

    private int _programs;
    private int _yielded;
    private int _waiting;

    // the events that can't be done before the code that has the turn goes on: those being handled, and those that wait on a thread that handles another.
    private int _beneath;

    // the events of before the first program started that are not done yet, which it doesn't wait for: what _beneath was then, less those done since.
    private int _beneathTheProgram;

    // how many times a first program started: an event that began under another count is of before the program. Read and written with the turn only.
    private long _started;
    private int _stopped;

    // the threads that wait for a condition (WaitUntil). Locked, as is what the conditions read, unless a single read of it is enough.
    private readonly List<(Func<bool> IsMet, ManualResetEvent IsOver)> _waiters = [];

    // the events whose handlers are not done, by number, in the order they began: each is above the ones before it on the call stack. Written with the turn, and
    // the waiters locked.
    private readonly List<long> _begun = [];
    private long _lastBegun;

    // what ends the program that runs, and whether it is over without that: an error of a handler ended it. The token is written with the turn, and read with the
    // waiters locked, on threads without the turn too. It is one reference, so it is read whole, and a program locks the waiters after the write, as it waits.
    private CancellationToken _end;
    private volatile bool _isOver;

    // the calls of the program that runs, which its handlers make on threads of their own. Written and read with the turn.
    private RunCalls? _calls;

    // the handlers of the program's events that are not done, from when the event came: one can still wait for the turn. Of those, the ones that came before the
    // end of the program was asked for (_end), and whether one of them was done only after it. Read and written with the waiters locked.
    private int _handlers;
    private int _handlersToStop;
    private bool _stoppedAHandler;
    private long _heldArrived;
    private long _heldBegun;

    // the place of the event that waits on this thread for a stop to be over, among those that do (WaitForTheStopToBeOver): kept until one that waited begins here,
    // since a later stop can hold that event again.
    private readonly ThreadLocal<long?> _ticket = new();

    // who the thread that last gave the turn up runs code for: what the events that take it meanwhile are.
    private volatile int _yielder;

    // the thread that waits at the stop, and its hold, unless it gave the turn up to wait; and the one that takes the turn back first once the stop is over,
    // before an event that waited for it.
    private volatile Thread? _stoppedThread;
    private volatile Hold? _stoppedHold;
    private volatile Thread? _resuming;

    // the synchronous event of the external host that the thread that waits at the stop handles; none for an asynchronous one, and while no stop is on.
    private (long Number, bool IsSynchronous) _stoppedEvent;

    /// <inheritdoc/>
    public Func<IDisposable>? EventScope { get; set; }

    /// <inheritdoc/>
    public bool IsOpenForEvents => Volatile.Read(ref _stopped) == 0
        && (Volatile.Read(ref _programs) == 0 || Volatile.Read(ref _yielded) > 0);

    /// <inheritdoc/>
    public event Action<bool>? Running;

    /// <inheritdoc/>
    public bool IsRunning => Volatile.Read(ref _programs) > 0;

    /// <inheritdoc/>
    public bool RunsAnEventOfTheProgram => _role.Value is Role.ProgramEvent && IsRunning;

    /// <inheritdoc/>
    public bool RunsAnEventOfTheSession => _role.Value is Role.SessionEvent;

    /// <summary>
    /// Raised on the thread of an event of the session (<see cref="RunsAnEventOfTheSession"/>) once its handlers are done, and the turn is given back: what a
    /// debugger that resumed one of them stopped answers by.
    /// </summary>
    internal event Action<Thread>? SessionEventHandled;

    /// <inheritdoc/>
    public Action<TimeSpan>? ServeOfTheCallingThread => _serve.Value;

    // the hold of the code this thread runs.
    private Hold Own => _hold.Value ??= new Hold(_baton);

    /// <summary>
    /// Asserts, in a Debug build, that the session's code may run on this thread. While a program is in progress, code that runs without the turn gives up none
    /// as it calls, and an event its call raises would wait for ever: what runs it here calls <see cref="RunProgramHere"/>, <see cref="RunEvent(Action)"/> or
    /// <see cref="Alongside"/>.
    /// </summary>
    /// <param name="session">The session whose code is about to run.</param>
    [Conditional("DEBUG")]
    internal static void AssertCodeMayRunHere(IRuntimeSession session)
        => Debug.Assert(
            session.Turn is not SessionTurn { IsRunning: true } turn || turn.Own.IsIn || turn._role.Value is Role.Alongside or Role.AlongsideEvent,
            "The session's code runs on a thread that does not have the turn (SessionTurn.RunProgramHere).");

    /// <inheritdoc/>
    public void Enter()
    {
        var hold = Own;
        hold.Take();
        lock (_programHolds)
        {
            _programHolds.Push(hold);
        }

        _role.Value = Role.Program;
        if (Interlocked.Increment(ref _programs) != 1)
        {
            return;
        }

        _started++;
        Volatile.Write(ref _beneathTheProgram, Volatile.Read(ref _beneath));

        // what is told fails - a host of windows that stopped - and the program does not start: the turn is given back, or nothing ever takes it again.
        try
        {
            Running?.Invoke(true);
        }
        catch
        {
            _ = Interlocked.Decrement(ref _programs);
            _role.Value = Role.None;
            GiveUpTheProgramsHold();
            throw;
        }
    }

    /// <summary>
    /// The code of the program, or what ends it, runs on this thread from now on: the program's hold on the turn is this thread's, and the thread that had it
    /// can no longer give the turn up. Does nothing when the program does not have the turn, or has it here already.
    /// </summary>
    internal void RunProgramHere()
    {
        var own = Own;
        lock (_programHolds)
        {
            if (_programHolds.TryPeek(out var hold) && hold != own && hold.TryMoveTo(own))
            {
                _ = _programHolds.Pop();
                _programHolds.Push(own);
            }
        }
    }

    // the innermost program is over: its hold is given up, whatever thread ends it.
    private void GiveUpTheProgramsHold()
    {
        lock (_programHolds)
        {
            if (_programHolds.TryPop(out var hold))
            {
                _ = hold.GiveUp();
            }
        }
    }

    /// <inheritdoc/>
    public void Exit()
    {
        // the turn is given back whatever being told the program ended does, or nothing ever takes it again.
        try
        {
            if (Interlocked.Decrement(ref _programs) == 0)
            {
                // an error can end the program between two procedures it runs, where no run is there to put back what it says (RunsUntil).
                _isOver = false;
                Running?.Invoke(false);
            }
        }
        finally
        {
            if (_role.Value is Role.Program)
            {
                _role.Value = Role.None;
            }

            GiveUpTheProgramsHold();
        }
    }

    /// <inheritdoc/>
    public IDisposable Yield()
    {
        var (role, hold) = (_role.Value, Own);
        if (!hold.IsIn && role is not (Role.Alongside or Role.AlongsideEvent))
        {
            return NoScope.Instance;
        }

        // a program that waits for a call is a thread that receives the calls the server makes meanwhile: the events that waited are handled now.
        var previous = _yielder;
        _yielder = (int)role;
        var waitsAtTheStop = hold.IsIn && Thread.CurrentThread == _stoppedThread;
        if (waitsAtTheStop)
        {
            _stoppedHold = null;
        }

        // code beside a stop can find the turn given up - by the thread that waits there, or by other code beside it - and what its call raises is still its own.
        _ = Interlocked.Increment(ref _yielded);
        var lastBegun = _lastBegun;
        if (hold.GiveUp())
        {
            return new YieldScope(this, hold, previous, waitsAtTheStop, lastBegun);
        }

        _ = Interlocked.Decrement(ref _yielded);
        return new YieldScope(this, null, previous, waitsAtTheStop, lastBegun);
    }

    // the one place a turn that was given up is taken back.
    private void TakeBack(Hold hold, long lastBegun)
    {
        hold.Take();
        var isBeneathAHandler = _begun.Count > 0 && _begun[^1] > lastBegun;
        if (isBeneathAHandler)
        {
            // a handler that began beside the stop this thread waited at is not done, and its call can raise an event that waits for this thread to go on. The
            // events that waited may go now: they begin before this thread goes on, each as what has the turn gives it up.
            Resumed();
        }

        if (isBeneathAHandler || IsHeldByAStop(Thread.CurrentThread))
        {
            WaitToGoOn(hold, lastBegun);
        }

        _ = Interlocked.Decrement(ref _yielded);
    }

    // lets the events go that waited for this thread to go on after its stop. Does nothing for a thread that was at none.
    private void Resumed()
    {
        if (Interlocked.CompareExchange(ref _resuming, null, Thread.CurrentThread) == Thread.CurrentThread)
        {
            LookAgain();
        }
    }

    // code that gave the turn up when lastBegun was the last event goes on once the handlers above it are done and no stop is on;
    // code beside a stop ignores the stop.
    // Code that is being ended doesn't wait for those: one may never be done, such as one in a call that doesn't return, or one that shows a form the program hides
    // as it ends.
    private void WaitToGoOn(Hold hold, long lastBegun)
    {
        var (thread, isAlongside) = (Thread.CurrentThread, _role.Value is Role.Alongside or Role.AlongsideEvent);
        WaitUntil(hold, () => (isAlongside || !IsHeldByAStop(thread))
            && (_begun.Count == 0 || _begun[^1] <= lastBegun || _isOver || _end.IsCancellationRequested || halt?.Pending is not null));
    }

    /// <summary>
    /// Waits, with the turn given up, until <paramref name="isMet"/> says so, and has the turn again as it returns. Returns at once when it is met already.
    /// </summary>
    /// <remarks>
    /// The condition is read with the turn, and again each time the turn is taken back, since it can change before that; and by <see cref="LookAgain"/>, on the
    /// thread that changed something it reads. It is always read with the waiters locked, so it takes no other lock and waits for nothing.
    /// </remarks>
    /// <param name="hold">The hold of the code this thread runs, which has the turn.</param>
    /// <param name="isMet">Whether the wait is over.</param>
    private void WaitUntil(Hold hold, Func<bool> isMet)
    {
        while (true)
        {
            using var isOver = new ManualResetEvent(initialState: false);
            var waiter = (isMet, isOver);
            lock (_waiters)
            {
                if (isMet())
                {
                    return;
                }

                _waiters.Add(waiter);
            }

            _ = hold.GiveUp();
            try
            {
                WaitStarted?.Invoke();
                WaitServing(isOver);
            }
            finally
            {
                lock (_waiters)
                {
                    _ = _waiters.Remove(waiter);
                }

                hold.Take();
            }
        }
    }

    /// <summary>
    /// Raised on a thread that starts to wait for a condition (<see cref="WaitUntil"/>), once it has given the turn up.
    /// </summary>
    internal event Action? WaitStarted;

    /// <summary>
    /// Raised, with nothing locked, when something that a waiter of the turn reads changes, such as a handler that is done and no longer counted
    /// (<see cref="HasHandlers"/>), or an end of the program that is asked for. What waits for such a change without <see cref="WaitUntil"/> looks again.
    /// </summary>
    internal event Action? Changed;

    // something that a waiter's condition reads changed: the threads whose condition is met go on.
    private void LookAgain()
    {
        lock (_waiters)
        {
            foreach (var (isMet, isOver) in _waiters)
            {
                if (isMet())
                {
                    _ = isOver.Set();
                }
            }
        }

        Changed?.Invoke();
    }

    // what is waited for can need a call that only this thread makes.
    private void WaitServing(ManualResetEvent done)
    {
        if (ServedThread.Current is { } served)
        {
            served.WaitFor(done);
        }
        else if (_serve.Value is { } serve)
        {
            while (!done.WaitOne(0))
            {
                serve(HeldServe);
            }
        }
        else
        {
            _ = done.WaitOne();
        }
    }

    /// <summary>
    /// Says what ends the program that runs, until what is returned is disposed of: once <paramref name="end"/> is cancelled, the program doesn't wait for a
    /// handler that is in a call before it goes on to its end.
    /// </summary>
    /// <param name="end">Cancelled when the program is ended, and not when it is paused.</param>
    /// <param name="calls">The calls the program makes to the external host, which its handlers make too; <see langword="null"/> when it makes none.</param>
    /// <returns>What says the program is over.</returns>
    internal IDisposable RunsUntil(CancellationToken end, RunCalls? calls = null)
    {
        var (previousEnd, previousIsOver, previousCalls, previouslyStopped) = (_end, _isOver, _calls, _stoppedAHandler);
        (_end, _isOver, _calls, _stoppedAHandler) = (end, false, calls, false);
        var registration = end.UnsafeRegister(static turn => ((SessionTurn)turn!).LookAgain(), this);
        return new Scope(() =>
        {
            registration.Dispose();
            (_end, _isOver, _calls, _stoppedAHandler) = (previousEnd, previousIsOver, previousCalls, previouslyStopped);
            LookAgain();
        });
    }

    /// <summary>
    /// Whether the end that was asked of the program (<see cref="RunsUntil"/>) interrupted a handler of its events: one that was not done yet as it was asked.
    /// </summary>
    internal bool StoppedAHandler
    {
        get
        {
            lock (_waiters)
            {
                return _end.IsCancellationRequested && (_handlersToStop > 0 || _stoppedAHandler);
            }
        }
    }

    /// <summary>
    /// Keeps the program from being over until what is returned is disposed of, as a handler in progress does (<see cref="WaitForHandlers"/>): something done
    /// for it on another thread must not reach the next program.
    /// </summary>
    /// <returns>What says it is done.</returns>
    internal IDisposable KeepsTheProgram()
    {
        lock (_waiters)
        {
            _handlers++;
        }

        return new Scope(() =>
        {
            lock (_waiters)
            {
                _handlers--;
            }

            LookAgain();
        });
    }

    /// <summary>
    /// Whether a handler of an event of the program is in progress, or waits for the turn.
    /// </summary>
    internal bool HasHandlers
    {
        get
        {
            lock (_waiters)
            {
                return _handlers > 0;
            }
        }
    }

    /// <summary>
    /// Waits, with the turn given up, until no handler of an event of the program is in progress: the last thing a program does, on the thread that has its turn.
    /// </summary>
    internal void WaitForHandlers() => WaitUntil(Own, () => _handlers == 0);

    // a handler of an event of the program, from when the event came to when its handlers are done and gave the turn up.
    private Scope Handling()
    {
        bool canBeStopped;
        lock (_waiters)
        {
            canBeStopped = !_end.IsCancellationRequested;
            _handlers++;
            _handlersToStop += canBeStopped ? 1 : 0;
        }

        return new Scope(() =>
        {
            lock (_waiters)
            {
                _handlers--;
                if (canBeStopped)
                {
                    _handlersToStop--;
                    _stoppedAHandler |= _end.IsCancellationRequested;
                }
            }

            LookAgain();
        });
    }

    /// <summary>
    /// The program ends with an error of one of its handlers: it runs no more code, and waits for no handler that is in a call.
    /// </summary>
    internal void EndTheProgram()
    {
        _isOver = true;
        LookAgain();
    }

    /// <inheritdoc/>
    public void Pump()
    {
        // a handler doesn't wait for the events being handled, its own among them. The program does wait for a handler that is in the middle of a call of its own, but
        // not for one that was as the program started, and is not done yet.
        int? handled = _role.Value is Role.ProgramEvent or Role.SessionEvent or Role.Alongside or Role.AlongsideEvent ? Volatile.Read(ref _beneath) : null;
        bool IsDone() => Volatile.Read(ref _waiting) <= (handled ?? Volatile.Read(ref _beneathTheProgram));

        // only what holds the turn can open it. There is nothing to open it for when no other event waits, nor while a stop is on,
        // when those that wait can't begin.
        if (Volatile.Read(ref _stopped) > 0 || !Own.IsIn || IsDone())
        {
            return;
        }

        // the events that waited take their turns, and each says it is done by no longer waiting. A handler can need a call of this thread to be done.
        using (Yield())
        {
            var served = ServedThread.Current;
            SpinWait.SpinUntil(() =>
            {
                served?.Serve();
                return IsDone();
            });
        }
    }

    /// <inheritdoc/>
    public IDisposable Waiting()
    {
        _ = Interlocked.Increment(ref _waiting);
        _mine.Value = (_mine.Value.Waiting + 1, _mine.Value.Counted);
        return new Scope(() =>
        {
            _mine.Value = (_mine.Value.Waiting - 1, _mine.Value.Counted);
            _ = Interlocked.Decrement(ref _waiting);
        });
    }

    /// <inheritdoc/>
    public void RunEvent(Action handle) => Run(handle, null);

    /// <inheritdoc/>
    public void RunEvent(Action handle, Action<TimeSpan> serve) => Run(handle, serve);

    private void Run(Action handle, Action<TimeSpan>? serve)
    {
        // the thread that has the turn gave it up for nobody: what it raises is for whom it runs code itself.
        var outer = Own;
        var nested = outer.IsIn;
        var yielder = nested ? _role.Value : (Role)_yielder;

        // an event that a call of code beside a stop raised is that code's; one with no program running is the session's; any other is the program's. None of the
        // program's or the session's begins while a stop is on, except inside code that has the turn, which waits for it.
        var role = yielder is Role.Alongside or Role.AlongsideEvent ? Role.AlongsideEvent
            : Volatile.Read(ref _programs) == 0 ? Role.SessionEvent
            : Role.ProgramEvent;
        using var handling = role is Role.ProgramEvent ? Handling() : null;
        var hold = outer;
        long number = 0;
        if (!nested)
        {
            // the hold of code beside a stop can be lent to other code beside it, which must not give up the turn of this event.
            hold = _role.Value is Role.Alongside or Role.AlongsideEvent ? new Hold(_baton) : outer;
            if (role is Role.AlongsideEvent)
            {
                hold.Take();
            }
            else
            {
                TakeWhileNoStopIsOn(hold, serve);
            }

            _hold.Value = hold;
            number = Begin();
        }

        var mine = _mine.Value;
        var begun = mine.Waiting - mine.Counted;
        var started = _started;
        _mine.Value = (mine.Waiting, mine.Waiting);
        _ = Interlocked.Add(ref _beneath, begun);
        var (previousRole, previousServe) = (_role.Value, _serve.Value);
        (_role.Value, _serve.Value) = (role, serve);
        IDisposable? scope = null;
        try
        {
            // a program that runs prints where it prints; an event that nothing runs for prints where the host says.
            // The scope is opened only once the turn is had, and
            // closed before it is given up: an event that still waits redirects no one's output.
            scope = Volatile.Read(ref _programs) == 0 ? EventScope?.Invoke() : null;

            // what the handler lets go of between its calls is of the program's run, as what its calls let go of is.
            using (RunCalls.OnThisThread(role is Role.ProgramEvent ? _calls : null))
            {
                handle();
            }
        }
        finally
        {
            (_role.Value, _serve.Value) = (previousRole, previousServe);
            _ = Interlocked.Add(ref _beneath, -begun);
            if (_started != started)
            {
                _ = Interlocked.Add(ref _beneathTheProgram, -begun);
            }

            _mine.Value = mine;
            scope?.Dispose();
            if (!nested)
            {
                Done(number);
                _ = hold.GiveUp();
                _hold.Value = outer;
            }

            if (role is Role.SessionEvent && previousRole is not Role.SessionEvent)
            {
                SessionEventHandled?.Invoke(Thread.CurrentThread);
            }
        }
    }

    private long Begin()
    {
        lock (_waiters)
        {
            _begun.Add(++_lastBegun);
            return _lastBegun;
        }
    }

    private void Done(long number)
    {
        lock (_waiters)
        {
            _ = _begun.Remove(number);
        }

        LookAgain();
    }

    // takes the turn for an event of the program or of the session, which begins only while no stop is on.
    // That is certain only once the turn is had: the code that
    // has the turn can stop while the event waits for it.
    private void TakeWhileNoStopIsOn(Hold hold, Action<TimeSpan>? serve)
    {
        var waited = false;
        while (true)
        {
            if (IsHeldByAStop(Thread.CurrentThread))
            {
                WaitForTheStopToBeOver(serve);
                waited = true;
            }

            hold.Take();
            if (!IsHeldByAStop(Thread.CurrentThread))
            {
                break;
            }

            _ = hold.GiveUp();
        }

        // the next event that waited may begin once this one gives the turn up: its call can raise one that waits in turn. One that didn't wait leaves the place to
        // the event that waits beneath it on the thread.
        if (waited && _ticket.Value is not null)
        {
            _ticket.Value = null;
            _ = Interlocked.Increment(ref _heldBegun);
        }
    }

    // whether a stop holds a thread that runs code of the program or of the session.
    // A stop that is over still holds every other thread until the one that waited
    // there goes on, or finds a handler above it (TakeBack). An event raised on that one runs above the stopped code, and doesn't wait for it to go on.
    private bool IsHeldByAStop(Thread thread)
        => Volatile.Read(ref _stopped) > 0 || _resuming is { } resuming && resuming != thread;

    // serves the thread of an event until the stop is over. The events that waited begin in the order they came, each once the one before it began. An event that is
    // raised as the thread is served, and waits too, runs above the one that waits there: it takes that one's place, and the one beneath takes a new one.
    private void WaitForTheStopToBeOver(Action<TimeSpan>? serve)
    {
        var spin = new SpinWait();
        while (Volatile.Read(ref _heldBegun) != (_ticket.Value ??= Interlocked.Increment(ref _heldArrived)) - 1 || IsHeldByAStop(Thread.CurrentThread))
        {
            if (serve is not null)
            {
                serve(HeldServe);
            }
            else
            {
                spin.SpinOnce();
            }
        }
    }

    /// <inheritdoc/>
    public IDisposable Stopped()
    {
        _stoppedThread = Thread.CurrentThread;
        _stoppedHold = Own;
        var handled = RemoteAutomationServer.HandlingEvent;
        _stoppedEvent = handled.IsSynchronous ? handled : default;
        _ = Interlocked.Increment(ref _stopped);
        return new Scope(() =>
        {
            // a thread that gave the turn up to wait takes it back before the events that waited: they run after the code it goes on with, or before that when a
            // handler that began beside the stop is not done (TakeBack).
            if (_stoppedHold is null)
            {
                _resuming = _stoppedThread;
            }

            _stoppedThread = null;
            _stoppedHold = null;
            _stoppedEvent = default;
            _ = Interlocked.Decrement(ref _stopped);
            LookAgain();
        });
    }

    /// <inheritdoc/>
    public IDisposable Alongside()
    {
        // the thread that waits at the stop lends the turn it kept, which the code gives up while it calls and has again afterwards. One that gave it up has
        // nothing to lend: its hold is in again as it goes on, or as an event is handled on it.
        // The thread that waits lends the synchronous event it handles too: the external host's thread that raised it makes only the calls made for that event until
        // it is handled. The thread of an asynchronous one makes any call, and can raise a second event meanwhile: until the second is handled, it makes no call
        // made for the first.
        var (previous, own, ownEvent) = (_role.Value, Own, RemoteAutomationServer.HandlingEvent);
        (_role.Value, _hold.Value, RemoteAutomationServer.HandlingEvent) = (Role.Alongside, _stoppedHold ?? own, _stoppedEvent);
        return new Scope(() => (_role.Value, _hold.Value, RemoteAutomationServer.HandlingEvent) = (previous, own, ownEvent));
    }

    /// <summary>
    /// A hold on the turn, which is in (it has the turn) or out. Nothing else takes the baton or releases it, and only the change from in to out releases it, so
    /// there is one release for each time it is taken, whichever threads give the hold up.
    /// </summary>
    private sealed class Hold(SemaphoreSlim baton)
    {
        private int _in;

        public bool IsIn => Volatile.Read(ref _in) != 0;

        // a thread others ask for calls makes them while it waits: who has the turn may be waiting for one. The turn is never queued for there, so a call made
        // meanwhile can take it, and it is tried first each time the thread wakes: a thread that gives the turn up, and only then asks for a call, is after it.
        public void Take()
        {
            if (ServedThread.Current is { } served)
            {
                while (!baton.Wait(0))
                {
                    served.WaitFor(baton.AvailableWaitHandle);
                }
            }
            else
            {
                baton.Wait();
            }

            Volatile.Write(ref _in, 1);
        }

        public bool GiveUp()
        {
            if (Interlocked.Exchange(ref _in, 0) == 0)
            {
                return false;
            }

            _ = baton.Release();
            return true;
        }

        // the baton stays taken: it is the other hold's.
        public bool TryMoveTo(Hold other)
        {
            if (Interlocked.Exchange(ref _in, 0) == 0)
            {
                return false;
            }

            Volatile.Write(ref other._in, 1);
            return true;
        }
    }

    // what Yield gives: the events that take the turn until it is disposed are those of the code that gave it up. With no hold, there is no turn to take back.
    private sealed class YieldScope(SessionTurn turn, Hold? hold, int previousYielder, bool waitsAtTheStop, long lastBegun) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (hold is not null)
            {
                turn.TakeBack(hold, lastBegun);
            }

            turn._yielder = previousYielder;
            if (waitsAtTheStop)
            {
                turn.Resumed();
            }
        }
    }

    private sealed class Scope(Action dispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                dispose();
            }
        }
    }

    private sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new();

        public void Dispose()
        {
        }
    }
}
