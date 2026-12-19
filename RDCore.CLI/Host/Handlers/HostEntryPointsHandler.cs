using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.SDK.Platform.Components;

namespace RDCore.CLI.Host.Handlers;

/// <summary>
/// Handles <c>rdcore/host/entryPoints</c>: answers with where the program of the modules asked about starts, as <c>rdc run</c> starts it, under the session's
/// <c>build</c> section, or at the procedure the request names.
/// </summary>
/// <remarks>
/// The members are the ones <c>DefineSymbolsHandler</c> defined: of the headers a declaration has in the branches of a <c>#If</c> block, the live one's. A
/// module is found as <c>rdcore/host/execute</c> finds the one it runs.
/// </remarks>
internal sealed class HostEntryPointsHandler(IEnvironmentSessionProvider sessionProvider)
    : RDCoreRequestHandler<HostEntryPointsParams, HostEntryPointsResult>
{
    protected override Task<HostEntryPointsResult> HandleAsync(HostEntryPointsParams request, CancellationToken token)
    {
        if (!sessionProvider.IsComposed)
        {
            // not an error: the session is composed on the LSP initialize handshake, so a request can arrive first.
            return Task.FromResult(new HostEntryPointsResult());
        }

        // a launch that names its procedure runs it, a library's too.
        var session = sessionProvider.Session;
        var build = request.EntryPoint is { Length: > 0 } named ? new ProjectBuild { EntryPoint = named } : session.Build;
        var resolved = ProgramRunner.Resolve(session, request.Modules, build);

        return Task.FromResult(new HostEntryPointsResult
        {
            Module = resolved.Module?.Name,
            EntryPoint = resolved.Procedure?.Name,
            Refusal = resolved.Refusal,
            Candidates = [.. resolved.Candidates.Select(candidate => candidate.Module.Name)],
        });
    }
}
