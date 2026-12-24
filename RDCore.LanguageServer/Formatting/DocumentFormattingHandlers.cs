using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Server;

namespace RDCore.LanguageServer.Formatting;

/// <summary>
/// <c>textDocument/formatting</c> (<strong>LSP 3.17</strong> §Document Formatting Request): the edits that indent every line of a document.
/// </summary>
/// <remarks>
/// The settings are the server's (<c>Formatting</c>), and not the request's <c>FormattingOptions</c>: the indentation follows the editor's tab size when no
/// indentation is set, through the configuration the client owns. A change to the document that arrives meanwhile ends the request, answered
/// <c>ContentModified</c>: edits of a text that is not there any more would put the wrong lines in the wrong places.
/// </remarks>
internal sealed class DocumentFormattingHandler(CodeFormattingService formatting, TextDocumentSelector selector, IncomingDocumentChanges incoming)
    : DocumentFormattingHandlerBase
{
    public override async Task<TextEditContainer?> Handle(DocumentFormattingParams request, CancellationToken cancellationToken)
    {
        var document = request.TextDocument.Uri.ToUri();
        var edits = await incoming.WhileCurrentAsync(document, cancellationToken, token => formatting.FormatAsync(document, lines: null, token));
        return new TextEditContainer(edits);
    }

    protected override DocumentFormattingRegistrationOptions CreateRegistrationOptions(DocumentFormattingCapability capability, ClientCapabilities clientCapabilities)
        => new() { DocumentSelector = selector };
}

/// <summary>
/// <c>textDocument/rangeFormatting</c> (<strong>LSP 3.17</strong> §Document Range Formatting Request): the edits that indent the lines a range is on.
/// </summary>
/// <remarks>
/// A line is indented by what encloses it in the whole module, whatever the range: the range says which lines are given edits. A range that ends at the start
/// of a line - a selection of whole lines - does not take in that line, and one that starts or ends inside a continued statement takes in all of its lines. The
/// empty lines between two procedures are spaced only when the range takes in the line above them and the first line of the procedure after them: no line
/// outside of the range is changed.
/// </remarks>
internal sealed class DocumentRangeFormattingHandler(CodeFormattingService formatting, TextDocumentSelector selector, IncomingDocumentChanges incoming)
    : DocumentRangeFormattingHandlerBase
{
    public override async Task<TextEditContainer> Handle(DocumentRangeFormattingParams request, CancellationToken cancellationToken)
    {
        var document = request.TextDocument.Uri.ToUri();
        var (start, end) = (request.Range.Start, request.Range.End);
        var last = end.Character == 0 && end.Line > start.Line ? end.Line - 1 : end.Line;
        var edits = await incoming.WhileCurrentAsync(document, cancellationToken, token => formatting.FormatAsync(document, (start.Line, last), token));
        return new TextEditContainer(edits);
    }

    protected override DocumentRangeFormattingRegistrationOptions CreateRegistrationOptions(DocumentRangeFormattingCapability capability, ClientCapabilities clientCapabilities)
        => new() { DocumentSelector = selector };
}

/// <summary>
/// <c>textDocument/onTypeFormatting</c> (<strong>LSP 3.17</strong> §Document on Type Formatting Request) for a line break: the new line indented, the
/// closer of the block the line before it opens (<c>If x Then</c> gets its <c>End If</c>) when the document has none, and the string literal the break is in
/// closed, or split in two that are joined; and for a <c>"</c>, the closing quote it was typed before deleted, when an editor took it for an escaped one.
/// </summary>
/// <remarks>
/// The server claims the line break and the quote, and no other character: a client gives Enter to the server that claims it, and does no indenting of its own
/// then. The position of the request is after the character: for a line break, on the new line, after the indentation the client gave it. A change to the
/// document that arrives meanwhile ends the request, answered <c>ContentModified</c>.
/// </remarks>
internal sealed class DocumentOnTypeFormattingHandler(CodeFormattingService formatting, TextDocumentSelector selector, IncomingDocumentChanges incoming)
    : DocumentOnTypeFormattingHandlerBase
{
    private const string LineBreak = "\n";
    private const string Quote = "\"";

    public override async Task<TextEditContainer?> Handle(DocumentOnTypeFormattingParams request, CancellationToken cancellationToken)
    {
        if (request.Character is not (LineBreak or Quote))
        {
            return new TextEditContainer();
        }

        var document = request.TextDocument.Uri.ToUri();
        var caret = new SourcePosition(request.Position.Line, request.Position.Character);
        var edits = await incoming.WhileCurrentAsync(document, cancellationToken, token => request.Character == LineBreak
            ? formatting.OnLineBreakAsync(document, caret, token)
            : Task.FromResult(formatting.OnQuote(document, caret)));
        return new TextEditContainer(edits);
    }

    protected override DocumentOnTypeFormattingRegistrationOptions CreateRegistrationOptions(DocumentOnTypeFormattingCapability capability, ClientCapabilities clientCapabilities)
        => new() { DocumentSelector = selector, FirstTriggerCharacter = LineBreak, MoreTriggerCharacter = new Container<string>(Quote) };
}
