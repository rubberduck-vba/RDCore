using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Refactoring;
using System.Collections.Immutable;

namespace RDCore.Symbols;

/// <summary>
/// The one chooser of a module's parse: the parse of the text as written, or of the lines that are live (<strong>MS-VBAL §3.4</strong>).
/// </summary>
/// <remarks>
/// A module whose blocks no branch splits (<see cref="SplitBlocks.Straddles"/>) is read the same either way, and the first parse stands, with the
/// directives of its dead branches marked and those branches as its <see cref="ModuleParseResult.DeadBranches"/>
/// (<see cref="ModuleParseResult.WithExcludedDirectives"/>). Any other is read
/// again from its text with the dead branches and every directive line blanked, which keeps every position; the chosen parse is that one, with the
/// directives, the dead branches and the designer of the first, and the first as <see cref="ModuleParseResult.First"/>. A host of a composed program is given the live lines
/// alone (<see cref="OfLiveLines"/>), whether or not a branch splits a block.
/// </remarks>
public static class LiveParse
{
    /// <summary>
    /// The parse to derive findings, symbols and the program from: <paramref name="first"/> when it stands, the same instance unless its dead branches
    /// change; else the parse of the live lines.
    /// </summary>
    public static async Task<ModuleParseResult> OfAsync(
        ModuleParseResult first, string text, ImmutableArray<SourceLocation> dead, Func<string, CancellationToken, Task<ModuleParseResult>> reparse,
        CancellationToken token = default)
    {
        first = Marked(first, dead);
        return LiveText(first, text, dead) is { } live ? Merged(first, await reparse(live, token).ConfigureAwait(false)) : first;
    }

    /// <summary>
    /// <see cref="OfAsync"/> where the parser answers at once (the host that loads a program in process).
    /// </summary>
    public static ModuleParseResult Of(ModuleParseResult first, string text, ImmutableArray<SourceLocation> dead, Func<string, ModuleParseResult> reparse)
    {
        first = Marked(first, dead);
        return LiveText(first, text, dead) is { } live ? Merged(first, reparse(live)) : first;
    }

    /// <summary>
    /// The parse of the live lines of a file: <paramref name="first"/> itself when no branch of the file is dead; else, whether or not a branch splits a
    /// block, the parse of the text with the dead branches and every directive line blanked, with <paramref name="first"/> as its
    /// <see cref="ModuleParseResult.First"/>. A second parse that has no tree leaves <paramref name="first"/>.
    /// </summary>
    /// <param name="first">The parse of the text as written, every branch read.</param>
    /// <param name="text">The text of the file.</param>
    /// <param name="dead">The dead branches of the program, of this file and of others.</param>
    /// <param name="reparse">Parses the blanked text.</param>
    public static ModuleParseResult OfLiveLines(
        ModuleParseResult first, string text, ImmutableArray<SourceLocation> dead, Func<string, ModuleParseResult> reparse)
        => first.SyntaxTree is { } tree && dead.Any(branch => branch.Uri == tree.SourceLocation.Uri)
            ? Merged(first, reparse(Blanked(text, tree, dead, ConditionalCompilationBlocks.DirectiveRangesOf(first.PrecompilerTrivia))))
            : first;

    // MS-VBAL §3.4: the parse with its dead branches, and each module directive saying whether one holds it.
    private static ModuleParseResult Marked(ModuleParseResult first, ImmutableArray<SourceLocation> dead)
        => first.WithExcludedDirectives(dead.IsDefault ? [] : dead);

    // the text with the dead branches of its file and every directive line blanked, in place.
    private static string Blanked(string text, ModuleNode tree, ImmutableArray<SourceLocation> dead, IReadOnlyList<SourceRange> directives)
        => TextLines.Blank(text, [.. dead.Where(branch => branch.Uri == tree.SourceLocation.Uri).Select(branch => branch.Range), .. directives]);

    // the text to parse again, with every dead branch and every directive line blanked; null when the first parse stands.
    private static string? LiveText(ModuleParseResult first, string text, ImmutableArray<SourceLocation> dead)
    {
        if (first.SyntaxTree is not { } tree)
        {
            return null;
        }

        var directives = ConditionalCompilationBlocks.DirectiveRangesOf(first.PrecompilerTrivia);
        var grammarErrors = first.SyntaxErrors.Where(error => !IsOnALine(directives, error.Location)).ToImmutableArray();

        // a module whose directives leave no branch dead is the text of its live lines but for them; when the grammar refused it, the parse of the lines
        // without the directives is the one the block scanner reads, as it does not read a module that has directives.
        if (dead.IsDefaultOrEmpty)
        {
            return directives.Count > 0 && !grammarErrors.IsEmpty ? TextLines.Blank(text, [.. directives]) : null;
        }

        return SplitBlocks.Straddles(tree, grammarErrors, dead) ? Blanked(text, tree, dead, directives) : null;
    }

    // the chosen parse: the second's tree, with the directives, the dead branches and the designer of the first, the first as First, and every directive error once. A second
    // that has no tree is no parse of the live lines, and the first stands.
    private static ModuleParseResult Merged(ModuleParseResult first, ModuleParseResult second)
    {
        if (second.SyntaxTree is null)
        {
            return first;
        }

        // the second parse is of text with no directive: the errors of the directives are the first's alone.
        var directives = ConditionalCompilationBlocks.DirectiveRangesOf(first.PrecompilerTrivia);
        var directiveErrors = first.SyntaxErrors.Where(error => IsOnALine(directives, error.Location)
            && !second.SyntaxErrors.Any(each => each.Location == error.Location && each.Description == error.Description));
        return second with
        {
            PrecompilerTrivia = first.PrecompilerTrivia,
            DeadBranches = first.DeadBranches,
            Designer = first.Designer,
            First = first,
            SyntaxErrors = [.. second.SyntaxErrors, .. directiveErrors],
        };
    }

    // a range ends where the next line or body begins, which is no part of it.
    private static bool IsOnALine(IReadOnlyList<SourceRange> ranges, SourceLocation location)
        => ranges.Any(range => range.Start <= location.Range.Start && location.Range.Start < range.End);
}
