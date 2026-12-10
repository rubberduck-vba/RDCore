using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Semantics.Refactoring;
using System.Collections.Immutable;

namespace RDCore.Symbols;

/// <summary>
/// The one chooser of a module's parse: the parse of the text as written, or of the lines that are live (<strong>MS-VBAL §3.4</strong>).
/// </summary>
/// <remarks>
/// Conditional compilation is applied to the lines before the syntax is read, and the parser reads every branch. A module whose blocks no branch splits
/// is read the same either way, and the first parse stands. One with a split block (<see cref="SplitBlocks.Straddles"/>) is read again from its text with
/// the dead branches and every directive line blanked, which keeps every position; the chosen parse is that one, with the directives and the designer of
/// the first, and the first as <see cref="ModuleParseResult.First"/>.
/// </remarks>
public static class LiveParse
{
    /// <summary>
    /// The parse to derive findings, symbols and the program from.
    /// </summary>
    /// <param name="first">The parse of the text as written.</param>
    /// <param name="text">The text <paramref name="first"/> is the parse of.</param>
    /// <param name="dead">The dead branches, as the environment host evaluated the directives; none when it did not answer.</param>
    /// <param name="reparse">Parses a text, as the parser does.</param>
    /// <param name="token">Cancels the reparse.</param>
    /// <returns><paramref name="first"/> itself when it stands; else the parse of the live lines.</returns>
    public static async Task<ModuleParseResult> OfAsync(
        ModuleParseResult first, string text, ImmutableArray<SourceLocation> dead, Func<string, CancellationToken, Task<ModuleParseResult>> reparse,
        CancellationToken token = default)
        => LiveText(first, text, dead) is { } live ? Merged(first, await reparse(live, token).ConfigureAwait(false)) : first;

    /// <summary>
    /// The parse to derive findings, symbols and the program from, where the parser answers at once (the host that loads a program in process).
    /// </summary>
    /// <param name="first">The parse of the text as written.</param>
    /// <param name="text">The text <paramref name="first"/> is the parse of.</param>
    /// <param name="dead">The dead branches, as the environment host evaluated the directives; none when it did not answer.</param>
    /// <param name="reparse">Parses a text, as the parser does.</param>
    /// <returns><paramref name="first"/> itself when it stands; else the parse of the live lines.</returns>
    public static ModuleParseResult Of(ModuleParseResult first, string text, ImmutableArray<SourceLocation> dead, Func<string, ModuleParseResult> reparse)
        => LiveText(first, text, dead) is { } live ? Merged(first, reparse(live)) : first;

    // the text to parse again, with every dead branch and every directive line blanked; null when the first parse stands (MS-VBAL §3.4).
    private static string? LiveText(ModuleParseResult first, string text, ImmutableArray<SourceLocation> dead)
    {
        if (first.SyntaxTree is not { } tree || dead.IsDefaultOrEmpty)
        {
            return null;
        }

        var directives = DirectiveRanges(first);
        var grammarErrors = first.SyntaxErrors.Where(error => !IsOnALine(directives, error.Location)).ToImmutableArray();
        if (!SplitBlocks.Straddles(tree, grammarErrors, dead))
        {
            return null;
        }

        var document = tree.SourceLocation.Uri;
        return TextLines.Blank(text, [.. dead.Where(branch => branch.Uri == document).Select(branch => branch.Range), .. directives]);
    }

    // the chosen parse: the second's tree, with the directives and the designer of the first, the first as First, and every error once. A second that has no
    // tree is no parse of the live lines, and the first stands.
    private static ModuleParseResult Merged(ModuleParseResult first, ModuleParseResult second)
    {
        if (second.SyntaxTree is null)
        {
            return first;
        }

        var directives = DirectiveRanges(first);
        // the directives of the first parse report their own errors, once: the second parse is of text with none.
        var directiveErrors = first.SyntaxErrors.Where(error => IsOnALine(directives, error.Location)
            && !second.SyntaxErrors.Any(each => each.Location == error.Location && each.Description == error.Description));
        return second with
        {
            PrecompilerTrivia = first.PrecompilerTrivia,
            Designer = first.Designer,
            First = first,
            SyntaxErrors = [.. second.SyntaxErrors, .. directiveErrors],
        };
    }

    // the lines of the directives: each conditional block's range outside the bodies of its branches, and each #Const. Stray directives with no node stay
    // in the text, and the second parse reports them as it reports any.
    internal static IReadOnlyList<SourceRange> DirectiveRanges(ModuleParseResult parse)
    {
        var ranges = new List<SourceRange>();
        foreach (var root in parse.PrecompilerTrivia)
        {
            foreach (var node in new[] { root }.Concat(root.Descendants()))
            {
                switch (node)
                {
                    case PrecompilerConstantDeclarationNode constant:
                        ranges.Add(constant.SourceLocation.Range);
                        break;
                    case PrecompilerIfBlockStatementNode block:
                        var bodies = block.Descendants().OfType<PrecompilerTriviaNode>()
                            .Where(body => block.Children.Contains(body)
                                || block.Children.Any(child => child is not PrecompilerTriviaNode && child.Children.Contains(body)))
                            .Select(body => body.SourceLocation.Range).OrderBy(range => range.Start).ToList();
                        var at = block.SourceLocation.Range.Start;
                        foreach (var body in bodies)
                        {
                            ranges.Add(new SourceRange(at, body.Start));
                            at = body.End;
                        }

                        ranges.Add(new SourceRange(at, block.SourceLocation.Range.End));
                        break;
                }
            }
        }

        return ranges;
    }

    private static bool IsOnALine(IReadOnlyList<SourceRange> ranges, SourceLocation location)
        => ranges.Any(range => location.Range.Start.Line >= range.Start.Line && location.Range.Start.Line <= range.End.Line
            && (location.Range.Start.Line > range.Start.Line || location.Range.Start.Character >= range.Start.Character)
            && (location.Range.Start.Line < range.End.Line || location.Range.Start.Character <= range.End.Character));
}
