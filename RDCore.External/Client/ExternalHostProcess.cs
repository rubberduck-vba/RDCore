using RDCore.External.Protocol;
using RDCore.SDK.Client;
using RDCore.SDK.Client.Connection;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Channels;

namespace RDCore.External.Client;

/// <summary>
/// One process of an external host, as an <see cref="ExternalHost"/> starts it: what it starts, the channel its calls go over, and how it is stopped.
/// </summary>
public interface IExternalHostProcess : IDisposable
{
    /// <summary>
    /// The identifier of the process, once it is started.
    /// </summary>
    int ProcessId { get; }

    /// <summary>
    /// Starts the process and connects to it, and gives the channel the calls go over, not started. It throws when the process cannot be started or does
    /// not come up.
    /// </summary>
    /// <param name="onExited">What is told that the process stopped.</param>
    /// <returns>The channel the calls go over, not started.</returns>
    CallChannel Start(Action onExited);

    /// <summary>
    /// Asks the process to stop, and waits at most <paramref name="timeout"/> for it to. It can be called while <see cref="Start"/> runs on another thread,
    /// which then ends without waiting for the process to come up.
    /// </summary>
    /// <param name="timeout">How long to wait for the process to stop.</param>
    void Stop(TimeSpan timeout);
}

/// <summary>
/// The process of an external host that <c>rdc</c> is, run in external mode, which a <see cref="ChildConnection"/> starts, supervises and stops.
/// </summary>
/// <param name="connection">The connection to the process, and the process.</param>
/// <param name="executable">The executable the external host is: <c>rdc</c> (<see cref="ExternalHost.DefaultExecutable"/>).</param>
public sealed class ExternalHostProcess(ChildConnection connection, string executable) : IExternalHostProcess
{
    /// <inheritdoc/>
    public int ProcessId => connection.ProcessId;

    /// <inheritdoc/>
    public CallChannel Start(Action onExited)
    {
        var pipeName = PlatformPipeName.New(CoreServerComponent.ExternalHost);
        // the connection resumes on the context of the thread that starts it: that is a thread of the start's own, which has none, so it completes on the
        // thread pool and never needs the thread that waits for it.
#pragma warning disable VSTHRD002
        connection.ConnectAsync(new ChildConnectionRequest
        {
            ServerExecutablePath = executable,
            PipeName = pipeName,
            Mode = RDCoreServerProcess.ExternalMode,
            ExpectedComponent = CoreServerComponent.ExternalHost,
            // a process that stopped is not started again behind the program's back: what it held is gone, and the next call starts a new one.
            MaxRestartAttempts = 0,
            ConfigureClient = _ => { },
            OnPeerExited = onExited,
        }, CancellationToken.None).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002

        // the calls go over pipes of their own, which the process opened before it said it was up.
        return CallChannel.Connect(ExternalProtocol.CallsPipeName(pipeName), TimeSpan.FromSeconds(30));
    }

    // stopping is synchronous: the wait is bounded, and the shutdown never needs the thread that waits for it.
    /// <inheritdoc/>
    public void Stop(TimeSpan timeout)
    {
#pragma warning disable VSTHRD002
        _ = StoppedAsync().Wait(timeout);
#pragma warning restore VSTHRD002
    }

    // the process is gone, and not only told to stop, when this is over: disposing of a connection whose process still runs ends the processes it started
    // too, which a library the program called may have started, and which are the user's.
    private async Task StoppedAsync()
    {
        await connection.ShutdownAsync().ConfigureAwait(false);
        await connection.WaitForExitAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Dispose() => connection.Dispose();
}
