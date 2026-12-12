using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Workspace;

namespace RDCore.LanguageServer.Folding;

/// <summary>
/// Serves <c>textDocument/foldingRange</c>, projecting each multi-line member declaration of the
/// requested document into a foldable region.
/// </summary>
/// <remarks>
/// <para>
/// Resolves the document against the workspace and parses through <see cref="IParsingClientService"/>,
/// the same way <c>DocumentDiagnosticsService</c> does. Reading only the parse cache would be cheaper and
/// would answer empty at exactly the wrong moment: the workspace parse is a background bring-up that
/// waits on the parsing server process, so it has usually not finished when a client asks for ranges on
/// the document it has just opened. <c>ParseDocumentAsync</c> waits for that readiness, so the request
/// blocks briefly on a cold start instead of returning nothing.
/// </para>
/// <para>
/// A document that is not part of the workspace answers empty without parsing, so a stray file cannot
/// put a failed result into the shared cache.
/// </para>
/// </remarks>
internal sealed class FoldingRangeHandler(
    IWorkspaceDocumentService documents,
    IParsingClientService parsing) : FoldingRangeHandlerBase
{
    public override async Task<Container<FoldingRange>?> Handle(FoldingRangeRequestParam request, CancellationToken cancellationToken)
    {
        var uri = request.TextDocument.Uri.ToUri();

        if (Resolve(uri) is null)
        {
            return new Container<FoldingRange>();
        }

        var parseResult = await parsing.ParseDocumentAsync(uri, cancellationToken);
        parseResult = parseResult.First ?? parseResult;

        // Deliberately not gated on IsSuccess. A module with syntax errors is when an outline is worth
        // most, and the members that did recover carry usable spans; those that did not are dropped by
        // the span test in the projector.
        if (parseResult.SyntaxTree is null)
        {
            return new Container<FoldingRange>();
        }

        // each module of the file folds: its own, and each block's with the block itself.
        var ranges = FoldingRangeProjector.Project(parseResult);

        // the label of the header's fold is for a client that says it shows one.
        if (Capability?.FoldingRange?.CollapsedText != true)
        {
            ranges = ranges.Select(range => new FoldingRange
            {
                StartLine = range.StartLine,
                EndLine = range.EndLine,
                Kind = range.Kind,
            });
        }

        // a program of the platform's BASIC is parsed as the body of a procedure it does not write: its folds are moved to its lines, and that procedure,
        // which begins on the header, has none.
        if (BasicProgramText.IsProgram(request.TextDocument.Uri.GetFileSystemPath()))
        {
            ranges = ranges
                .Where(range => range.StartLine >= BasicProgramText.HeaderLines)
                .Select(range => new FoldingRange
                {
                    StartLine = range.StartLine - BasicProgramText.HeaderLines,
                    EndLine = range.EndLine - BasicProgramText.HeaderLines,
                    Kind = range.Kind,
                    CollapsedText = range.CollapsedText,
                });
        }

        return new Container<FoldingRange>(ranges.ToArray());
    }

    protected override FoldingRangeRegistrationOptions CreateRegistrationOptions(
        FoldingRangeCapability capability, ClientCapabilities clientCapabilities)
        => new();

    private WorkspaceDocument? Resolve(Uri documentUri)
        => documents.TryGetModule(documentUri, out var document) ? document : null;
}
