using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Services;

namespace RDCore.LanguageServer.Completion;

/// <summary>
/// Handles <c>rdcore/session/signatureHelp</c>: what the call being written at a position of a module the client supplies takes, with the signature help
/// <c>textDocument/signatureHelp</c> answers with.
/// </summary>
internal sealed class SessionSignatureHelpHandler(ICompletionService completion, IPlatformClientCapabilitiesService clientCapabilities)
    : RDCoreRequestHandler<SessionSignatureHelpParams, SignatureHelp?>
{
    protected override Task<SignatureHelp?> HandleAsync(SessionSignatureHelpParams request, CancellationToken token)
    {
        clientCapabilities.Require(capabilities => capabilities.SessionSignatureHelp);

        return completion.SignatureHelpFragmentAsync(request.ModuleName, request.Source, new Position(request.Line, request.Character), token);
    }
}
