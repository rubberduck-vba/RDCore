using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Platform.Components;

namespace RDCore.LanguageServer.Runtime;

/// <summary>
/// Handles <c>rdcore/session/memory/peek</c>: relays a client's byte read to the component that owns
/// the runtime session.
/// </summary>
internal sealed class SessionPeekHandler(
    IPlatformOrchestrationService orchestration,
    IPlatformClientCapabilitiesService clientCapabilities,
    ILogger<SessionPeekHandler> logger)
    : RDCoreRequestHandler<SessionPeekRequest, PeekResult>
{
    protected override async Task<PeekResult> HandleAsync(SessionPeekRequest request, CancellationToken token)
    {
        clientCapabilities.Require(capabilities => capabilities.SessionMemoryAccess);

        if (orchestration.RuntimeEnvironment is not { } environment)
        {
            logger.LogWarning("rdcore/session/memory/peek: no runtime environment component is registered.");
            return new PeekResult { Address = request.Address };
        }

        await environment.WaitForReadyAsync(token);
        return await environment.SendRequestAsync<HostPeekParams, PeekResult>(
            new HostPeekParams { Address = request.Address }, token);
    }
}

/// <summary>
/// Handles <c>rdcore/session/memory/poke</c>: relays a client's byte write to the component that owns
/// the runtime session.
/// </summary>
internal sealed class SessionPokeHandler(
    IPlatformOrchestrationService orchestration,
    IPlatformClientCapabilitiesService clientCapabilities,
    ILogger<SessionPokeHandler> logger)
    : RDCoreRequestHandler<SessionPokeRequest, PokeResult>
{
    protected override async Task<PokeResult> HandleAsync(SessionPokeRequest request, CancellationToken token)
    {
        clientCapabilities.Require(capabilities => capabilities.SessionMemoryAccess);

        if (orchestration.RuntimeEnvironment is not { } environment)
        {
            logger.LogWarning("rdcore/session/memory/poke: no runtime environment component is registered.");
            return new PokeResult { Address = request.Address };
        }

        await environment.WaitForReadyAsync(token);
        return await environment.SendRequestAsync<HostPokeParams, PokeResult>(
            new HostPokeParams { Address = request.Address, Value = request.Value }, token);
    }
}
