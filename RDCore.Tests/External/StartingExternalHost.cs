using Microsoft.Extensions.Logging.Abstractions;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Hosting;
using RDCore.SDK.Platform.Channels;

namespace RDCore.Tests.External;

/// <summary>
/// An external host whose start waits where the test says, in memory: no process is started and no pipe is opened.
/// </summary>
/// <param name="forms">The form host of its processes; none when it is <see langword="null"/>.</param>
internal sealed class StartingExternalHost(IFormHost? forms = null) : IDisposable
{
    // a cap on a hang, not a budget: each wait is on what the start does.
    public static readonly TimeSpan Hang = TimeSpan.FromMinutes(1);

    private readonly TaskCompletionSource _up = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ExternalHost? _host;
    private int _made;
    private int _started;

    /// <summary>
    /// The external host.
    /// </summary>
    public ExternalHost Host => _host ??= new ExternalHost(Make, NullLogger<ExternalHost>.Instance);

    /// <summary>
    /// Whether the process is made only once <see cref="LetItBeMade"/> is set.
    /// </summary>
    public bool IsMadeLate { get; init; }

    /// <summary>
    /// Whether the first process fails to come up.
    /// </summary>
    public bool FirstFails { get; init; }

    /// <summary>
    /// Whether a process that is asked to stop while it starts comes up all the same.
    /// </summary>
    public bool ComesUpWhenStopped { get; init; }

    /// <summary>
    /// Lets a process that is made late be made.
    /// </summary>
    public ManualResetEventSlim LetItBeMade { get; } = new();

    /// <summary>
    /// Completes once the first process is being made.
    /// </summary>
    public TaskCompletionSource Making { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once the first process is starting, with the thread that starts it.
    /// </summary>
    public TaskCompletionSource<Thread> Starting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once a process was asked to stop.
    /// </summary>
    public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once a process was disposed of.
    /// </summary>
    public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// How many processes were made.
    /// </summary>
    public int Made => Volatile.Read(ref _made);

    /// <summary>
    /// How many processes were started.
    /// </summary>
    public int Started => Volatile.Read(ref _started);

    /// <summary>
    /// Lets the processes come up, or fail to.
    /// </summary>
    public void LetItStart() => _up.TrySetResult();

    public void Dispose()
    {
        LetItBeMade.Set();
        LetItStart();
        // a host that hangs in Dispose does not hang the run.
#pragma warning disable VSTHRD002
        _ = Task.Run(Host.Dispose).Wait(Hang);
#pragma warning restore VSTHRD002
    }

    private IExternalHostProcess Make()
    {
        var number = Interlocked.Increment(ref _made);
        Making.TrySetResult();
        if (IsMadeLate)
        {
            LetItBeMade.Wait();
        }

        return new Process(this, fails: FirstFails && number == 1);
    }

    private sealed class Process(StartingExternalHost owner, bool fails) : IExternalHostProcess
    {
        private CallChannel? _served;
        private volatile bool _isStopped;

        public int ProcessId => Environment.ProcessId;

        public CallChannel Start(Action onExited)
        {
            _ = Interlocked.Increment(ref owner._started);
            // said once the start waits: what it awaits is not there yet, so it resumes where the context of this thread says.
            var up = ComeUpAsync();
            owner.Starting.TrySetResult(Thread.CurrentThread);
#pragma warning disable VSTHRD002
            up.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002

            var calls = new OneWay();
            var answers = new OneWay();
            _served = new CallChannel(calls, answers);
            new ExternalAutomationService(UnavailableAutomationServer.Instance, owner.Forms).ServeOn(_served);
            _served.Start();
            return new CallChannel(answers, calls);
        }

        // resumes on the context of the thread that starts the process, as the connection of a real one does.
        private async Task ComeUpAsync()
        {
#pragma warning disable VSTHRD003
            await owner._up.Task;
#pragma warning restore VSTHRD003
            if (fails || (_isStopped && !owner.ComesUpWhenStopped))
            {
                throw new InvalidOperationException("The process did not come up.");
            }
        }

        public void Stop(TimeSpan timeout)
        {
            _isStopped = true;
            owner.Stopped.TrySetResult();
            owner.LetItStart();
        }

        public void Dispose()
        {
            _served?.Dispose();
            owner.Disposed.TrySetResult();
        }
    }

    private IFormHost? Forms => forms;

    // what one end writes and the other reads. Either end closes it.
    private sealed class OneWay : Stream
    {
        private readonly Queue<byte> _written = new();
        private bool _isClosed;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            lock (_written)
            {
                while (_written.Count == 0 && !_isClosed)
                {
                    _ = Monitor.Wait(_written);
                }

                var read = Math.Min(buffer.Length, _written.Count);
                for (var index = 0; index < read; index++)
                {
                    buffer[index] = _written.Dequeue();
                }

                return read;
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_written)
            {
                ObjectDisposedException.ThrowIf(_isClosed, this);
                foreach (var one in buffer)
                {
                    _written.Enqueue(one);
                }

                Monitor.PulseAll(_written);
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            lock (_written)
            {
                _isClosed = true;
                Monitor.PulseAll(_written);
            }

            base.Dispose(disposing);
        }
    }
}
