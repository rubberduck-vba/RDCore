using OmniSharp.Extensions.LanguageServer.Protocol;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;

namespace RDCore.LanguageServer.Formatting;

// rdcore/textDocument/keyEdits: what onTypeFormatting has no character for. It is not gated: a client that sends it reads the answer.
internal sealed class KeyEditsHandler(CodeFormattingService formatting, IncomingDocumentChanges incoming)
    : RDCoreRequestHandler<KeyEditsRequest, IReadOnlyList<RefactorTextEdit>?>
{
    protected override async Task<IReadOnlyList<RefactorTextEdit>?> HandleAsync(KeyEditsRequest request, CancellationToken token)
    {
        if (request.TextDocument?.Uri is not { } uri)
        {
            return null;
        }

        var document = DocumentUri.From(uri).ToUri();
        return await incoming.WhileCurrentAsync(document, token, _ => Task.FromResult(formatting.OnKey(document, request)));
    }
}
