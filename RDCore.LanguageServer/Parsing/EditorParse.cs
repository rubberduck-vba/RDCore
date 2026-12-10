using RDCore.SDK.Model.AST;

namespace RDCore.LanguageServer.Parsing;

internal static class EditorParse
{
    /// <summary>
    /// The parse an editor feature reads (MS-VBAL §3.4): the module as written, with every branch of its conditional compilation. A module whose blocks a
    /// branch splits is chosen from its live lines for everything derived from the program, and the editor still reads the lines as they are written.
    /// </summary>
    /// <param name="parsing">The parse holder.</param>
    /// <param name="documentUri">The document.</param>
    /// <param name="token">A token that cancels the parse.</param>
    public static async Task<ModuleParseResult> EditorParseAsync(this IParsingClientService parsing, Uri documentUri, CancellationToken token)
    {
        var parse = await parsing.ParseDocumentAsync(documentUri, token);
        return parse.First ?? parse;
    }
}
