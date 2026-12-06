using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Symbols;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Services;

namespace RDCore.LanguageServer.Runtime;

/// <summary>
/// Handles <c>rdcore/session/discard</c>: takes a module the client supplied out of the platform's runtime session, by asking the component that
/// owns it.
/// </summary>
/// <remarks>
/// The module is addressed by name, as it was when it was run: the language server holds no copy of what the host defined, and nothing about the module
/// but its name is needed to take it out.
/// </remarks>
internal sealed class SessionDiscardHandler(
    ISymbolSyncService symbols,
    IPlatformClientCapabilitiesService clientCapabilities,
    IEditStatusMonitor? editStatus = null)
    : RDCoreRequestHandler<SessionDiscardRequest, DiscardResult>
{
    protected override async Task<DiscardResult> HandleAsync(SessionDiscardRequest request, CancellationToken token)
    {
        clientCapabilities.Require(capabilities => capabilities.SessionDiscard);

        var discarded = await symbols.DiscardModuleAsync(request.ModuleName, token, request.EndProgram);

        // a program the discard ended has no edits it does not have. The host has answered: a request cancelled now is not one whose answer is lost.
        if (request.EndProgram && editStatus is not null)
        {
            await editStatus.CheckAsync(CancellationToken.None);
        }

        return discarded;
    }
}
