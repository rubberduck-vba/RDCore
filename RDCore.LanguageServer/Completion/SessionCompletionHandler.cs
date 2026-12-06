using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Services;

namespace RDCore.LanguageServer.Completion;

/// <summary>
/// Handles <c>rdcore/session/completion</c>: what can be written at a position of a module the client supplies, with the list <c>textDocument/completion</c>
/// answers with.
/// </summary>
internal sealed class SessionCompletionHandler(ICompletionService completion, IPlatformClientCapabilitiesService clientCapabilities)
    : RDCoreRequestHandler<SessionCompletionParams, CompletionList>
{
    protected override Task<CompletionList> HandleAsync(SessionCompletionParams request, CancellationToken token)
    {
        clientCapabilities.Require(capabilities => capabilities.SessionCompletion);

        return request.Command is { } command
            ? completion.CompleteCommandAsync(request.ModuleName, request.Source, command, token)
            : completion.CompleteFragmentAsync(request.ModuleName, request.Source, new Position(request.Line, request.Character), token, request.TriggerCharacter);
    }
}
