using Microsoft.Extensions.Logging.Abstractions;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Hosting;
using RDCore.External.Protocol;
using RDCore.SDK.Platform.Channels;
using System.Globalization;

namespace RDCore.Tests.External;

/// <summary>
/// An external host in the test's own process, whose calls return only when the test says: the external host's service, on a pipe of its own, with one server,
/// which makes one call at a time as an apartment does, and one library.
/// </summary>
/// <remarks>
/// While <see cref="Holds"/> is set, these never return before the test lets them (<see cref="Let"/>): the creation of <c>Lab.Held</c>, the member <c>Wait</c> of
/// any object, the function <c>Hang</c> of any library, and being told whether a program runs, to hold its forms' messages. <c>Ping</c> returns <c>1</c>,
/// <c>Raise</c> raises <c>Pinged</c> and returns once it is handled, and <c>RaiseThenWait</c> does as <c>Wait</c> once it is.
/// </remarks>
internal sealed class HeldExternalHost : IDisposable
{
    private readonly List<Served> _processes = [];
    private volatile bool _holds;

    public HeldExternalHost()
    {
        Host = new ExternalHost(() => new Served(this), NullLogger<ExternalHost>.Instance, Clock);
        World = ExternalHosts.WorldOf(Host);
    }

    /// <summary>
    /// The external host.
    /// </summary>
    public ExternalHost Host { get; }

    /// <summary>
    /// What a program reaches through it.
    /// </summary>
    public ExternalWorld World { get; }

    /// <summary>
    /// What times the grace of a stop.
    /// </summary>
    public ArmedClock Clock { get; } = new();

    /// <summary>
    /// Whether the calls that can be held are.
    /// </summary>
    public bool Holds
    {
        get => _holds;
        set => _holds = value;
    }

    /// <summary>
    /// Completes once a call is held.
    /// </summary>
    public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once a <c>Ping</c> reached the host, which makes it in its turn.
    /// </summary>
    public TaskCompletionSource PingArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once a release was made.
    /// </summary>
    public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once a process was asked to stop.
    /// </summary>
    public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Lets the held calls return.
    /// </summary>
    public ManualResetEventSlim Let { get; } = new();

    /// <summary>
    /// The process that runs goes, as one that crashes does.
    /// </summary>
    public void Crash()
    {
        lock (_processes)
        {
            _processes[^1].Dispose();
        }
    }

    public void Dispose()
    {
        Let.Set();
        Host.Dispose();
    }

    private void Hold()
    {
        if (Holds)
        {
            Called.TrySetResult();
            Let.Wait();
        }
    }

    /// <summary>
    /// A clock the test moves, which says when something waits for it.
    /// </summary>
    public sealed class ArmedClock : TimeProvider
    {
        private readonly ManualClock _clock = new();

        /// <summary>
        /// Completes once a timer was made.
        /// </summary>
        public TaskCompletionSource Armed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// How many timers wait.
        /// </summary>
        public int Pending => _clock.Pending;

        /// <summary>
        /// The grace of a stop passes.
        /// </summary>
        public void PassTheGrace() => Pass(ExternalHost.StopGrace);

        /// <summary>
        /// Time passes.
        /// </summary>
        public void Pass(TimeSpan time) => _clock.Advance(time);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _clock.CreateTimer(callback, state, dueTime, period);
            Armed.TrySetResult();
            return timer;
        }
    }

    private sealed class Served(HeldExternalHost owner) : IExternalHostProcess
    {
        private CallChannel? _served;

        public int ProcessId => Environment.ProcessId;

        public CallChannel Start(Action onExited)
        {
            var name = $"RDCore.Tests.{Guid.NewGuid():N}";
            // the listening end's pipes are there once it is asked to listen, so the calling end connects before the listening end takes the connection.
            var accepting = CallChannel.ListenAsync(name);
            var calling = CallChannel.Connect(name, TimeSpan.FromSeconds(30));
            // the listening end completes on a thread of its own once both pipes are connected, and never needs this one.
#pragma warning disable VSTHRD002
            _served = accepting.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            new ExternalAutomationService(new Server(owner)).ServeOn(_served);
            _served.Handle<NativeCallParams, NativeCallResult>(ExternalProtocol.NativeCall, call =>
            {
                if (call.EntryPoint == "Hang")
                {
                    owner.Hold();
                }

                return new NativeCallResult { Lookup = NativeLookup.Found };
            });
            _served.Handle<FormHoldParams, ExternalDoneResult>(ExternalProtocol.FormHold, _ =>
            {
                owner.Hold();
                return new ExternalDoneResult();
            });
            lock (owner._processes)
            {
                owner._processes.Add(this);
            }

            _served.Start();
            return calling;
        }

        public void Stop(TimeSpan timeout)
        {
            _served?.Dispose();
            owner.Stopped.TrySetResult();
        }

        public void Dispose() => _served?.Dispose();
    }

    private sealed class Server(HeldExternalHost owner) : IAutomationServer
    {
        // one call at a time; the thread that raises an event makes the calls of its handlers inside the call that raised it.
        private readonly object _apartment = new();
        private readonly Dictionary<object, IAutomationEventSink> _sinks = new(ReferenceEqualityComparer.Instance);

        public bool IsAvailable => true;

        public object CreateObject(string progId)
        {
            lock (_apartment)
            {
                if (progId == "Lab.Held")
                {
                    owner.Hold();
                }

                return new object();
            }
        }

        public IReadOnlyList<string>? RegisteredNamesOf(string name) => name switch
        {
            "Lab.Held" => ["Lab.Held.1", "Lab.Held"],
            "Lab.Unnamed" => [],
            _ => null,
        };

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            if (member == "Ping")
            {
                owner.PingArrived.TrySetResult();
            }

            lock (_apartment)
            {
                switch (member)
                {
                    case "Wait":
                        owner.Hold();
                        break;
                    case "Raise":
                        RaisePinged(target);
                        break;
                    case "RaiseThenWait":
                        RaisePinged(target);
                        owner.Hold();
                        break;
                }

                return 1;
            }
        }

        private void RaisePinged(object source) => _sinks[source].OnEvent(new AutomationEvent("Pinged", [], isSynchronous: true, Thread.Sleep));

        public string? ClassNameOf(object target) => null;

        public void Release(object handle)
        {
            lock (_apartment)
            {
                owner.Released.TrySetResult();
            }
        }

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink) => _sinks[source] = sink;

        public void Unadvise(object source) => _sinks.Remove(source);
    }
}
