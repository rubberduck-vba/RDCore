using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.CLI.Host.Handlers;

/// <summary>
/// Handles <c>rdcore/host/runSession/open</c>: opens a run session of the project the host runs (<see cref="RunSessions"/>).
/// </summary>
internal sealed class HostRunSessionOpenHandler(RunSessions runs) : RDCoreRequestHandler<HostRunSessionOpenParams, HostRunSessionOpenResult>
{
    protected override async Task<HostRunSessionOpenResult> HandleAsync(HostRunSessionOpenParams request, CancellationToken token)
        => new() { SessionId = await runs.OpenAsync(request.ProjectUri, token) };
}

/// <summary>
/// Handles <c>rdcore/host/runSession/execute</c>: runs a procedure in a run session, unattended.
/// </summary>
internal sealed class HostRunSessionExecuteHandler(RunSessions runs) : RDCoreRequestHandler<HostRunSessionExecuteParams, HostRunSessionExecuteResult>
{
    protected override Task<HostRunSessionExecuteResult> HandleAsync(HostRunSessionExecuteParams request, CancellationToken token)
        => runs.ExecuteAsync(request, token);
}

/// <summary>
/// Handles <c>rdcore/host/runSession/close</c>: closes a run session.
/// </summary>
internal sealed class HostRunSessionCloseHandler(RunSessions runs) : RDCoreRequestHandler<HostRunSessionCloseParams, HostRunSessionCloseResult>
{
    protected override Task<HostRunSessionCloseResult> HandleAsync(HostRunSessionCloseParams request, CancellationToken token)
        => Task.FromResult(new HostRunSessionCloseResult { Closed = runs.Close(request.SessionId) });
}
