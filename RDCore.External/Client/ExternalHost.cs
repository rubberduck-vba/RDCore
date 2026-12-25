using Microsoft.Extensions.Logging;
using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.SDK.Platform.Channels;

namespace RDCore.External.Client;

/// <summary>
/// The external host of an environment host: <c>rdc</c> in external mode, started the first time a program reaches out, and started again the next time after it stopped.
/// </summary>
/// <remarks>
/// <para>
/// One to an environment host, as the machine's servers are one: the objects a program made outlive the program in its session, and are let go of by what made them.
/// </para>
/// <para>
/// A process that stops takes what it held with it. The objects it held are gone, and a program that uses one is told the server it was the object of is not available,
/// as MS-VBA tells a program whose out-of-process server stopped; the call it was making when it stopped, if any, failed the same way. The next call that needs the
/// external host starts another one - an <em>incarnation</em> of its own, whose objects are never mistaken for the last one's.
/// </para>
/// <para>
/// A run that is stopped while the external host makes its automation or <c>Declare</c> call ends the process, after <see cref="StopGrace"/>
/// (<see cref="RunCalls"/>); a call that shows a form or acts on its window is not ended. Only the external
/// host's own process is ended: a server that runs in a process of its own, such as an Excel the program created, is not.
/// </para>
/// </remarks>
public sealed class ExternalHost : IDisposable
{
    private readonly Func<IExternalHostProcess> _processes;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;

    // guards what is known of the host, and is never held while a process starts, answers or stops: whoever asks whether the host runs waits for none of it.
    private readonly object _gate = new();
    private Incarnation? _current;
    private Start? _starting;
    private int _incarnations;
    private bool _disposed;
    private Task _ending = Task.CompletedTask;

    /// <summary>
    /// How long a call goes on once its run is stopped, before it is ended: a call that returns meanwhile leaves the external host running, with every object
    /// it holds.
    /// </summary>
    public static TimeSpan StopGrace { get; } = TimeSpan.FromMilliseconds(500);

    // how long the process of a call that was ended is given to stop: up to ten seconds once it is asked to, after which its connection ends it, and some
    // to spare.
    private static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(20);

    // how long a process that is starting is given to stop, and then its start to end, once the host is disposed.
    private static readonly TimeSpan GiveUpTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Creates the external host of an environment host; nothing is started until a call needs it.
    /// </summary>
    /// <param name="processes">Creates a process of the external host, not started yet: an <see cref="ExternalHostProcess"/> of <c>rdc</c>.</param>
    /// <param name="logger">A standard logger.</param>
    /// <param name="clock">What times <see cref="StopGrace"/>; the system's when it is <see langword="null"/>.</param>
    public ExternalHost(Func<IExternalHostProcess> processes, ILogger logger, TimeProvider? clock = null)
    {
        _processes = processes;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// The <c>rdc</c> executable next to the assemblies of this process: the environment host is <c>rdc</c> too, and the external host is the same executable, run in
    /// another mode.
    /// </summary>
    public static string DefaultExecutable => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "rdc.exe" : "rdc");

    /// <summary>
    /// What handles an event that an incarnation's servers raised; set by the client that listens to them.
    /// </summary>
    internal Func<Incarnation, AutomationEventParams, AutomationEventResult>? AutomationEvent { get; set; }

    /// <summary>
    /// What answers a call an incarnation's server made to an object of the session through its stand-in; set by the client that hands the objects over.
    /// </summary>
    internal Func<Incarnation, SessionInvokeParams, SessionInvokeResult>? SessionInvoke { get; set; }

    /// <summary>
    /// What is told that an incarnation's stand-in of an object of the session was let go of; set by the client that hands the objects over.
    /// </summary>
    internal Action<SessionReleaseParams>? SessionRelease { get; set; }

    /// <summary>
    /// The incarnation that is running, if one is: what is said to an external host that is not needed yet does not start one, and does not wait for one that
    /// is starting.
    /// </summary>
    internal Incarnation? Running
    {
        get
        {
            lock (_gate)
            {
                return _current is { IsLost: false } running ? running : null;
            }
        }
    }

    /// <summary>
    /// The incarnation that is running, started if none is. A call made while one starts waits for that start, and makes its own if it fails.
    /// </summary>
    /// <exception cref="ExternalHostUnavailableException">
    /// The external host could not be started, or none was running and the run that asks for one was stopped (<see cref="RunCalls.IsStopped"/>), before the
    /// start or during it.
    /// </exception>
    internal Incarnation Connect()
    {
        while (true)
        {
            Start start;
            bool isOwn;
            lock (_gate)
            {
                if (_disposed)
                {
                    throw new ExternalHostUnavailableException(new ObjectDisposedException(nameof(ExternalHost)));
                }

                if (_current is { IsLost: false } running)
                {
                    return running;
                }

                // none is started for a run that was stopped, and it waits for none that starts.
                RefuseAStoppedRun();
                isOwn = _starting is null;
                start = _starting ?? BeginStart();
            }

            // a run stopped meanwhile is told of neither the failure nor the host, which stays for the next run.
            var failure = start.WaitForIt();
            RefuseAStoppedRun();
            if (failure is null)
            {
                return start.Incarnation!;
            }

            if (isOwn)
            {
                throw new ExternalHostUnavailableException(failure);
            }
        }
    }

    // a run that was stopped makes no other call: what it asks is refused as a call of it is.
    private static void RefuseAStoppedRun()
    {
        if (RunCalls.Current is { IsStopped: true } stopped)
        {
            stopped.Cut();
            throw new ExternalHostUnavailableException(new ExternalHostStoppedException());
        }
    }

    // called with the gate held, when no incarnation runs and none is starting. The start is on a thread of its own, whoever asks for it: what it awaits never
    // comes back to a thread that waits for it. _starting is set once that thread is made, and the thread takes the gate before it ends the start.
    private Start BeginStart()
    {
        var start = new Start();
        _ = Task.Factory.StartNew(() => Run(start), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return _starting = start;
    }

    // whatever happens, the start ends and is said to be over: every call that needs the host waits for it.
    private void Run(Start start)
    {
        Exception? failure = null;
        try
        {
            BringUp(start);
        }
        catch (Exception exception)
        {
            failure = exception;
            GiveUp(start, exception);
        }
        finally
        {
            lock (_gate)
            {
                // a start that succeeded is over already, and another may have begun since.
                if (ReferenceEquals(_starting, start))
                {
                    _starting = null;
                }
            }

            start.Done.SetResult(failure);
        }
    }

    private void BringUp(Start start)
    {
        var process = _processes();
        Incarnation incarnation;
        lock (_gate)
        {
            start.Incarnation = incarnation = new Incarnation(++_incarnations, process);
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        incarnation.Attach(
            process.Start(incarnation.MarkLost),
            raised => AutomationEvent is { } handle ? handle(incarnation, raised) : new AutomationEventResult { Arguments = raised.Arguments },
            call => SessionInvoke is { } answer
                ? answer(incarnation, call)
                : new SessionInvokeResult { Failure = new ExternalFailure { HResult = unchecked((int)0x80004005), Message = "Nothing answers for the session's objects." } },
            released =>
            {
                SessionRelease?.Invoke(released);
                return new ExternalDoneResult();
            });

        var status = incarnation.Send<AutomationStatusParams, AutomationStatusResult>(
            ExternalProtocol.AutomationStatus, new AutomationStatusParams(), served: null);
        incarnation.IsAutomationAvailable = status.IsAvailable;
        incarnation.IsFormHostAvailable = status.IsFormHostAvailable;
        incarnation.HostsVisualBasic6Forms = status.HostsVisualBasic6Forms;
        incarnation.HasDialogs = status.HasDialogs;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _starting = null;
            _current = incarnation;
        }

        _logger.LogInformation("🔌 External host #{Incarnation} is up.", incarnation.Number);
    }

    // a start that failed, or that the host was disposed during, leaves no process: disposing of the process ends it if it still runs.
    private void GiveUp(Start start, Exception failure)
    {
        bool isDisposed;
        lock (_gate)
        {
            isDisposed = _disposed;
        }

        _logger.Log(isDisposed ? LogLevel.Debug : LogLevel.Warning, failure, "🔌 The external host could not be started.");
        if (start.Incarnation is not { } incarnation)
        {
            return;
        }

        incarnation.MarkLost();
        try
        {
            incarnation.Process.Dispose();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "🔌 External host #{Incarnation} could not be stopped.", incarnation.Number);
        }
    }

    /// <summary>
    /// The incarnation that is running, started if none is; <see langword="false"/> when none could be.
    /// </summary>
    internal bool TryConnect(out Incarnation? incarnation)
    {
        try
        {
            incarnation = Connect();
            return true;
        }
        catch (ExternalHostUnavailableException)
        {
            incarnation = null;
            return false;
        }
    }

    /// <summary>
    /// Starts the external host in the background, ahead of the first call that needs it, unless it is running or already being started.
    /// </summary>
    /// <remarks>
    /// A start waits for a process to come up. One start is made, on a thread of its own, and a session that asks while it is being made returns at once. The
    /// start does not wait on the thread pool, whose threads the programs of the sessions run on.
    /// </remarks>
    internal void Prepare()
    {
        lock (_gate)
        {
            if (!_disposed && _current is not { IsLost: false } && _starting is null)
            {
                _ = BeginStart();
            }
        }
    }

    /// <summary>
    /// Ends the call a stopped run waits for, once <see cref="StopGrace"/> is over and it has not returned. Returns at once.
    /// </summary>
    /// <param name="run">The run.</param>
    internal void EndCallsOf(RunCalls run)
    {
        // a process that is starting has no call of a program's to end.
        if (Running is { } incarnation && incarnation.InProgress.Has(run))
        {
            run.AfterTheGrace(_clock, () => EndCallsOf(run, incarnation));
        }
    }

    private void EndCallsOf(RunCalls run, Incarnation incarnation)
    {
        switch (incarnation.InProgress.TakeFrom(run))
        {
            case CallsInProgress.Waits.ForItsOwnCall:
                End(incarnation);
                break;
            case CallsInProgress.Waits.BehindAnother:
                run.Leave();
                break;
        }
    }

    // ends a process that is making a call nobody waits for any longer. Its callers are answered as the channel closes, before the process has stopped, and
    // the next call starts another process.
    private void End(Incarnation incarnation)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, incarnation))
            {
                return;
            }

            _current = null;
            incarnation.MarkLost();
            var stop = Task.Factory.StartNew(() => StopEnded(incarnation), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _ending = _ending.IsCompleted ? stop : Task.WhenAll(_ending, stop);
        }

        _logger.LogInformation("🔌 External host #{Incarnation} is ended: the program was stopped in a call that did not return.", incarnation.Number);
        incarnation.Calls?.Dispose();
    }

    private void StopEnded(Incarnation incarnation)
    {
        try
        {
            incarnation.Process.Stop(EndTimeout);
            incarnation.Process.Dispose();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "🔌 External host #{Incarnation} could not be stopped.", incarnation.Number);
        }
    }

    /// <summary>
    /// Stops the incarnation that is running, if one is, gives up the one that is starting, and waits for the ones a stopped run ended.
    /// </summary>
    public void Dispose()
    {
        Incarnation? stopping;
        Start? starting;
        Task ending;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            stopping = _current;
            _current = null;
            // a start that has made no process yet starts none, and is not waited for.
            starting = _starting is { Incarnation: not null } ? _starting : null;
            ending = _ending;
        }

        if (starting is not null)
        {
            Abandon(starting);
        }

        if (stopping is not null)
        {
            stopping.MarkLost();
            stopping.Calls?.Dispose();
            stopping.Process.Stop(TimeSpan.FromSeconds(5));
            stopping.Process.Dispose();
        }

        // a process that was ended is stopped on a thread that does not keep this one alive: a program that is over would leave it running.
#pragma warning disable VSTHRD002
        _ = ending.Wait(EndTimeout);
#pragma warning restore VSTHRD002
    }

    // the start's own thread disposes of the process, which can be while this one stops it. The process may not have been there to stop yet: once the start is
    // over, it is gone.
    private void Abandon(Start starting)
    {
        try
        {
            starting.Incarnation!.Process.Stop(GiveUpTimeout);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "🔌 The external host was let go of while it was stopped.");
        }

#pragma warning disable VSTHRD002
        _ = starting.Done.Task.Wait(GiveUpTimeout);
#pragma warning restore VSTHRD002
    }

    // one start of a process of the external host: every call that needs the host while it is made waits for the same one.
    private sealed class Start
    {
        // completes when the start is over, with why it failed or with null. It never fails itself: a start nobody waits for leaves no unobserved exception.
        public TaskCompletionSource<Exception?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // what is being started, once its process is made; set under the gate. It is the one that runs once the start is over, unless it failed.
        public Incarnation? Incarnation { get; set; }

        // waits until the start is over, and gives why it failed. A thread others ask for calls makes them meanwhile.
        public Exception? WaitForIt()
        {
            ServedThread.Current?.WaitFor(((IAsyncResult)Done.Task).AsyncWaitHandle);
#pragma warning disable VSTHRD002
            return Done.Task.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        }
    }
}

/// <summary>
/// One process of an external host, from when it was started to when it stopped.
/// </summary>
/// <param name="number">Which incarnation it is: the first is <c>1</c>.</param>
/// <param name="process">The process.</param>
internal sealed class Incarnation(int number, IExternalHostProcess process)
{
    private readonly TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Which incarnation it is.
    /// </summary>
    public int Number { get; } = number;

    /// <summary>
    /// The process of this incarnation, through which it was started and is stopped.
    /// </summary>
    public IExternalHostProcess Process { get; } = process;

    /// <summary>
    /// The channel the calls go over, once it is attached.
    /// </summary>
    public CallChannel? Calls { get; private set; }

    /// <summary>
    /// The calls that wait for an answer of this process.
    /// </summary>
    public CallsInProgress InProgress { get; } = new();

    /// <summary>
    /// Attaches the channel the calls go over, and starts it: the process is lost when the channel closes, which it does as soon as the process stops.
    /// </summary>
    /// <param name="calls">The channel.</param>
    /// <param name="onEvent">Handles an event the process raises.</param>
    /// <param name="onSessionInvoke">Answers a call the process's servers made to an object of the session.</param>
    /// <param name="onSessionRelease">Is told that the process let go of a stand-in of an object of the session.</param>
    public void Attach(
        CallChannel calls, Func<AutomationEventParams, AutomationEventResult> onEvent, Func<SessionInvokeParams, SessionInvokeResult> onSessionInvoke,
        Func<SessionReleaseParams, ExternalDoneResult> onSessionRelease)
    {
        Calls = calls;
        calls.Handle(ExternalProtocol.AutomationEvent, onEvent);
        calls.Handle(ExternalProtocol.SessionInvoke, onSessionInvoke);
        calls.Handle(ExternalProtocol.SessionRelease, onSessionRelease);
        calls.Start();
        _ = calls.Closed.ContinueWith(_ => MarkLost(), TaskScheduler.Default);
    }

    /// <summary>
    /// Whether the process has stopped.
    /// </summary>
    public bool IsLost => _lost.Task.IsCompleted;

    /// <summary>
    /// Completes when the process is seen to stop: when <see cref="IsLost"/> becomes <see langword="true"/>.
    /// </summary>
    public Task Lost => _lost.Task;

    /// <summary>
    /// Whether the process has automation servers to reach.
    /// </summary>
    public bool IsAutomationAvailable { get; set; }

    /// <summary>
    /// Whether the process can host forms.
    /// </summary>
    public bool IsFormHostAvailable { get; set; }

    /// <summary>
    /// Whether the process creates the forms a Visual Basic 6.0 designer wrote.
    /// </summary>
    public bool HostsVisualBasic6Forms { get; set; }

    /// <summary>
    /// Whether the process shows the program's dialogs beside its forms.
    /// </summary>
    public bool HasDialogs { get; set; }

    /// <summary>
    /// Says the process has stopped.
    /// </summary>
    public void MarkLost() => _lost.TrySetResult();

    /// <summary>
    /// Sends a request, and waits for the answer - or for the process to stop, which closes the channel and is an answer too.
    /// </summary>
    /// <param name="method">The method the request calls.</param>
    /// <param name="request">What it is called with.</param>
    /// <exception cref="ExternalHostStoppedException">
    /// The process stopped before it answered, or the run that makes the call was stopped (<see cref="RunCalls.IsCut"/>).
    /// </exception>
    /// <exception cref="CallChannelException">The process failed to answer.</exception>
    /// <remarks>
    /// A thread waits for the external host here, and for its start (<see cref="ExternalHost.Connect"/>). A thread others ask for calls
    /// (<see cref="ServedThread"/>) makes them meanwhile: the answer can depend on one, when the process raises an event first whose handler reads a control.
    /// </remarks>
    public TResult Send<TParams, TResult>(string method, TParams request) => Send<TParams, TResult>(method, request, ServedThread.Current);

    // served: how the calling thread is served while it waits; null when it waits and does nothing else.
    internal TResult Send<TParams, TResult>(string method, TParams request, ServedThread? served)
    {
        if (IsLost || Calls is not { } calls)
        {
            throw new ExternalHostStoppedException();
        }

        var run = RunCalls.Current;
        var number = InProgress.Add(method, request, run, out var canLeave);
        var left = false;
        try
        {
            if (canLeave)
            {
                return SendBehindAnother<TParams, TResult>(calls, method, request, run!, number, served, out left);
            }

            if (served is null)
            {
                return calls.Call<TParams, TResult>(method, request);
            }

            var answer = calls.CallAsync<TParams, TResult>(method, request);
            served.WaitFor(((IAsyncResult)answer).AsyncWaitHandle);

            // the answer came: its result is read, and not waited for.
#pragma warning disable VSTHRD002
            return answer.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        }
        catch (CallChannelException) when (calls.Closed.IsCompleted || IsLost)
        {
            // a process that stops on its own while the run is being stopped ends the call as the stop would have, and the program is told no error.
            if (run is { IsStopped: true })
            {
                run.Cut();
            }

            MarkLost();
            throw new ExternalHostStoppedException();
        }
        finally
        {
            if (!left)
            {
                InProgress.Remove(number);
            }
        }
    }

    // a call that waits for another run's to be over, whose run can stop waiting for both (left): the process still has the call then, and makes it in its turn.
    private TResult SendBehindAnother<TParams, TResult>(
        CallChannel calls, string method, TParams request, RunCalls run, long number, ServedThread? served, out bool left)
    {
        left = false;
        var answer = calls.CallAsync<TParams, TResult>(method, request);
#pragma warning disable VSTHRD002
        try
        {
            if (served is not null)
            {
                // over with the answer, or once the run stops waiting: the thread makes the calls asked of it until then.
                var over = answer.WaitAsync(run.Left);
                served.WaitFor(((IAsyncResult)over).AsyncWaitHandle);
                return over.GetAwaiter().GetResult();
            }

            _ = Task.WaitAny([answer], run.Left);
        }
        catch (OperationCanceledException)
        {
            left = true;
            _ = answer.ContinueWith(_ => InProgress.Remove(number), TaskScheduler.Default);
            throw new ExternalHostStoppedException();
        }

        return answer.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    /// <summary>
    /// Sends a request without waiting for the answer, which nobody reads.
    /// </summary>
    /// <typeparam name="TParams">What the method is called with.</typeparam>
    /// <param name="method">The method the request calls.</param>
    /// <param name="request">What it is called with.</param>
    public void Post<TParams>(string method, TParams request)
    {
        if (!IsLost && Calls is { } calls)
        {
            _ = calls.CallAsync<TParams, ExternalDoneResult>(method, request);
        }
    }
}

/// <summary>
/// The external host could not be started.
/// </summary>
/// <param name="inner">Why.</param>
internal sealed class ExternalHostUnavailableException(Exception inner) : Exception(ExternalMessages.HostUnavailable, inner);
