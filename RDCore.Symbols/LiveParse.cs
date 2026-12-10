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
/// A module whose blocks no branch splits (<see cref="SplitBlocks.Straddles"/>) is read the same either way, and the first parse stands. Any other is read
/// again from its text with the dead branches and every directive line blanked, which keeps every position; the chosen parse is that one, with the
/// directives and the designer of the first, and the first as <see cref="ModuleParseResult.First"/>.
/// </remarks>
public static class LiveParse
{
    /// <summary>
    /// The parse to derive findings, symbols and the program from: <paramref name="first"/> itself when it stands; else the parse of the live lines.
    /// </summary>
    public static async Task<ModuleParseResult> OfAsync(
        ModuleParseResult first, string text, ImmutableArray<SourceLocation> dead, Func<string, CancellationToken, Task<ModuleParseResult>> reparse,
        CancellationToken token = default)
        => LiveText(first, text, dead) is { } live ? Merged(first, await reparse(live, token).ConfigureAwait(false)) : first;

    /// <summary>
    /// <see cref="OfAsync"/> where the parser answers at once (the host that loads a program in process).
    /// </summary>
    public static ModuleParseResult Of(ModuleParseResult first, string text, ImmutableArray<SourceLocation> dead, Func<string, ModuleParseResult> reparse)
        => LiveText(first, text, dead) is { } live ? Merged(first, reparse(live)) : first;

    // the text to parse again, with every dead branch and every directive line blanked; null when the first parse stands.
    private static string? LiveText(ModuleParseResult first, string text, ImmutableArray<SourceLocation> dead)
    {
        if (first.SyntaxTree is not { } tree || dead.IsDefaultOrEmpty)
        {
            return null;
        }

        var directives = DirectiveRanges(first);
        var grammarErrors = first.SyntaxErrors.Where(error => !IsOnALine(directives, error.Location)).ToImmutableArray();
        return SplitBlocks.Straddles(tree, grammarErrors, dead)
            ? TextLines.Blank(text, [.. dead.Where(branch => branch.Uri == tree.SourceLocation.Uri).Select(branch => branch.Range), .. directives])
            : null;
    }

    // the chosen parse: the second's tree, with the directives and the designer of the first, the first as First, and every directive error once. A second
    // that has no tree is no parse of the live lines, and the first stands.
    private static ModuleParseResult Merged(ModuleParseResult first, ModuleParseResult second)
    {
        if (second.SyntaxTree is null)
        {
            return first;
        }

        // the second parse is of text with no directive: the errors of the directives are the first's alone.
        var directives = DirectiveRanges(first);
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

    // the lines of the directives: each conditional block's range outside the bodies of its branches, and each #Const. A stray directive has no node and stays
    // in the text, which the second parse reports as it reports any.
    internal static IReadOnlyList<SourceRange> DirectiveRanges(ModuleParseResult parse)
    {
        var ranges = new List<SourceRange>();
        foreach (var node in parse.PrecompilerTrivia.SelectMany(root => new[] { root }.Concat(root.Descendants())))
        {
            if (node is PrecompilerConstantDeclarationNode constant)
            {
                ranges.Add(constant.SourceLocation.Range);
            }
            else if (node is PrecompilerIfBlockStatementNode block)
            {
                var at = block.SourceLocation.Range.Start;
                foreach (var body in block.Descendants().OfType<PrecompilerTriviaNode>()
                    .Where(body => block.Children.Contains(body)
                        || block.Children.Any(child => child is not PrecompilerTriviaNode && child.Children.Contains(body)))
                    .Select(body => body.SourceLocation.Range).OrderBy(range => range.Start))
                {
                    ranges.Add(new SourceRange(at, body.Start));
                    at = body.End;
                }

                ranges.Add(new SourceRange(at, block.SourceLocation.Range.End));
            }
        }

        return ranges;
    }

    // a range ends where the next line or body begins, which is no part of it.
    private static bool IsOnALine(IReadOnlyList<SourceRange> ranges, SourceLocation location)
        => ranges.Any(range => range.Start <= location.Range.Start && location.Range.Start < range.End);
}
