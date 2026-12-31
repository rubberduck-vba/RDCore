using MediatR;
using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.LanguageServer.Symbols;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.LanguageServer.Runtime;

// the run sessions extensions open in the environment host, through the language server: an extension names its sessions by the ids the broker gave it, and
// never the host's, so that one extension cannot address another's session and the host can be restarted without an extension knowing its ids. Its runs go
// to the host in the one lane of the host's programs, behind the shell's; its sessions are closed when it exits.
internal sealed class RunSessionBroker(
    IPlatformOrchestrationService orchestration, HostProgramLane lane, ISymbolSyncService symbols, ILogger<RunSessionBroker> logger)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ExtensionInfo, Sessions> _extensions = [];

    // one extension's sessions, by the id it was given, and what cancels its runs when it exits.
    private sealed class Sessions
    {
        public Dictionary<string, string> HostIds { get; } = new(StringComparer.Ordinal);
        public CancellationTokenSource Exited { get; } = new();
        public long LastId { get; set; }
    }

    public async Task<HostRunSessionOpenResult> OpenAsync(ExtensionInfo extension, HostRunSessionOpenParams request, CancellationToken token)
    {
        var environment = await EnvironmentAsync(token);
        await symbols.SyncDeferredAsync(token);
        var opened = await environment.SendRequestAsync<HostRunSessionOpenParams, HostRunSessionOpenResult>(request, token).RelayedAsync();
        lock (_gate)
        {
            var sessions = SessionsOf(extension);
            var id = (++sessions.LastId).ToString(System.Globalization.CultureInfo.InvariantCulture);
            sessions.HostIds[id] = opened.SessionId;
            return opened with { SessionId = id };
        }
    }

    public Task<HostRunSessionExecuteResult> ExecuteAsync(ExtensionInfo extension, HostRunSessionExecuteParams request, CancellationToken token)
        => InHostSessionAsync<HostRunSessionExecuteParams, HostRunSessionExecuteResult>(
            extension, request.SessionId, hostId => request with { SessionId = hostId }, token);

    public Task<HostRunSessionConstantValuesResult> ConstantValuesAsync(
        ExtensionInfo extension, HostRunSessionConstantValuesParams request, CancellationToken token)
        => InHostSessionAsync<HostRunSessionConstantValuesParams, HostRunSessionConstantValuesResult>(
            extension, request.SessionId, hostId => request with { SessionId = hostId }, token);

    // sends the host a request of one of the extension's sessions, by the host's id for it, when the lane of the host's programs lets it in.
    private async Task<TResult> InHostSessionAsync<TParams, TResult>(
        ExtensionInfo extension, string sessionId, Func<string, TParams> requestOf, CancellationToken token) where TParams : IRequest<TResult>
    {
        var (hostId, exited) = HostIdOf(extension, sessionId);
        var environment = await EnvironmentAsync(token);

        using var run = CancellationTokenSource.CreateLinkedTokenSource(token, exited);
        IDisposable? entered;
        try
        {
            entered = await lane.EnterAsync(run.Token);
        }
        catch (OperationCanceledException) when (exited.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw Refusal(RDCoreComponentErrors.UnknownSession, $"The session '{sessionId}' was closed: its extension has exited.");
        }

        using (entered ?? throw Refusal(RDCoreComponentErrors.HostBusy, "The environment host is busy: too many runs wait for it already."))
        {
            try
            {
                return await environment.SendRequestAsync<TParams, TResult>(requestOf(hostId), run.Token).RelayedAsync();
            }
            catch (RpcErrorException refused) when (refused.Code == RDCoreComponentErrors.UnknownSession)
            {
                // the host has no such session any more (a reload closed it, or the host was restarted): the extension's id is gone with it. A HostBusy
                // passes as it is: the lane holds the shell's requests, and a debug program paused at a break is still the host's program between them.
                Forget(extension, sessionId);
                throw;
            }
        }
    }

    public async Task<HostRunSessionCloseResult> CloseAsync(ExtensionInfo extension, HostRunSessionCloseParams request, CancellationToken token)
    {
        // a session that is closed already, or was never opened, is answered as the host answers it: not closed, and no refusal.
        string? hostId;
        lock (_gate)
        {
            hostId = _extensions.TryGetValue(extension, out var sessions) && sessions.HostIds.Remove(request.SessionId, out var known) ? known : null;
        }

        if (hostId is null)
        {
            return new HostRunSessionCloseResult { Closed = false };
        }

        var environment = await EnvironmentAsync(token);
        return await environment.SendRequestAsync<HostRunSessionCloseParams, HostRunSessionCloseResult>(
            new HostRunSessionCloseParams { SessionId = hostId }, token).RelayedAsync();
    }

    // closes every session the extension left open, and refuses the runs it still has waiting for the lane.
    public async Task ExtensionExitedAsync(ExtensionInfo extension, CancellationToken token)
    {
        Sessions? sessions;
        lock (_gate)
        {
            _ = _extensions.Remove(extension, out sessions);
        }

        if (sessions is null)
        {
            return;
        }

        await sessions.Exited.CancelAsync();
        if (sessions.HostIds.Count == 0 || orchestration.RuntimeEnvironment is not { } environment)
        {
            return;
        }

        foreach (var hostId in sessions.HostIds.Values)
        {
            try
            {
                _ = await environment.SendRequestAsync<HostRunSessionCloseParams, HostRunSessionCloseResult>(
                    new HostRunSessionCloseParams { SessionId = hostId }, token);
            }
            catch (Exception exception) when (exception is RequestException or OperationCanceledException or IOException or ObjectDisposedException)
            {
                // a host that is gone, or has the session no more, has closed it.
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug("The run session {session} of an extension that exited was not closed: {reason}", hostId, exception.Message);
                }
            }
        }
    }

    private Sessions SessionsOf(ExtensionInfo extension)
    {
        if (!_extensions.TryGetValue(extension, out var sessions))
        {
            sessions = new Sessions();
            _extensions[extension] = sessions;
        }

        return sessions;
    }

    private (string HostId, CancellationToken Exited) HostIdOf(ExtensionInfo extension, string sessionId)
    {
        lock (_gate)
        {
            if (_extensions.TryGetValue(extension, out var sessions) && sessions.HostIds.TryGetValue(sessionId, out var hostId))
            {
                return (hostId, sessions.Exited.Token);
            }
        }

        throw Refusal(RDCoreComponentErrors.UnknownSession, $"No run session of this extension is '{sessionId}'.");
    }

    private void Forget(ExtensionInfo extension, string sessionId)
    {
        lock (_gate)
        {
            if (_extensions.TryGetValue(extension, out var sessions))
            {
                _ = sessions.HostIds.Remove(sessionId);
            }
        }
    }

    private async Task<IRDCoreClientApp> EnvironmentAsync(CancellationToken token)
    {
        if (orchestration.RuntimeEnvironment is not { } environment)
        {
            throw Refusal(RDCoreComponentErrors.ProjectNotLoaded, "The platform has no environment host to run in.");
        }

        await environment.WaitForReadyAsync(token);
        return environment;
    }

    private static RpcErrorException Refusal(int code, string reason) => new(code, error: null!, reason);
}
