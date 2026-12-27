using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Formatting;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;

namespace RDCore.LanguageServer.Formatting;

/// <summary>
/// The edits that format a document the server holds, by the formatting settings as they are when it is asked (<see cref="ModuleIndenter"/>).
/// </summary>
internal sealed class CodeFormattingService(IWorkspaceDocumentService documents, IParsingClientService parsing, IOptions<SdkAppOptions> options)
{
    public async Task<IReadOnlyList<TextEdit>> FormatAsync(Uri documentUri, (int First, int Last)? lines, CancellationToken token)
    {
        if (Module(documentUri) is not { } text)
        {
            return [];
        }

        // the settings are read as they are now: one the user changed applies to the next request.
        var formatting = options.Value.Formatting.ToOptions();
        var parse = await parsing.ParseDocumentAsync(documentUri, token);
        parse = parse.First ?? parse;
        var (first, last) = lines ?? (0, int.MaxValue);
        return [.. ModuleIndenter.Indent(parse, text, formatting, first, last).Select(edit => new TextEdit
        {
            Range = new OmniSharp.Extensions.LanguageServer.Protocol.Models.Range(edit.Line, edit.Character, edit.EndLine, edit.EndCharacter),
            NewText = edit.NewText,
        })];
    }

    public async Task<IReadOnlyList<TextEdit>> OnLineBreakAsync(Uri documentUri, SourcePosition caret, CancellationToken token)
    {
        if (Module(documentUri) is not { } text)
        {
            return [];
        }

        var parse = await parsing.ParseDocumentAsync(documentUri, token);
        return await ModuleBlocks.OnLineBreakAsync(parse.First ?? parse, text, caret, options.Value.Formatting.ToOptions(),
            (closed, cancel) => parsing.ParseFragmentAsync(documentUri, closed, cancel), token);
    }

    public IReadOnlyList<TextEdit> OnQuote(Uri documentUri, SourcePosition caret)
        => Module(documentUri) is { } text ? KeyEdits.OnQuote(text, caret, options.Value.Formatting.ToOptions()) : [];

    public IReadOnlyList<RefactorTextEdit>? OnKey(Uri documentUri, KeyEditsParams key)
        => Module(documentUri) is { } text ? KeyEdits.Of(text, key, options.Value.Formatting.ToOptions()) : null;

    // a program of the platform's BASIC is parsed as the body of a procedure its text does not write: the shell lists its lines as it formats them.
    private string? Module(Uri documentUri)
        => documents.TryGetDocument(documentUri, out var document) && !BasicProgramText.IsProgram(document.Id.Uri.GetFileSystemPath()) ? document.Text : null;
}
