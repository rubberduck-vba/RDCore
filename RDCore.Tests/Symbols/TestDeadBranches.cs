using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Source;
using System.Collections.Immutable;

namespace RDCore.Tests.Symbols;

/// <summary>
/// The dead branch a test says, as the host's evaluation of the directives would answer it: the innermost directive body that has the first line a test names.
/// </summary>
internal static class TestDeadBranches
{
    /// <param name="parse">The module as written, every branch read.</param>
    /// <param name="text">The module's text.</param>
    /// <param name="line">What the first line of the dead branch has; the first line of the text that has it counts.</param>
    public static ImmutableArray<SourceLocation> HoldingLine(ModuleParseResult parse, string text, string line)
    {
        var at = Array.FindIndex(text.Split("\r\n"), each => each.Contains(line, StringComparison.Ordinal));
        return [.. parse.PrecompilerTrivia.SelectMany(root => new[] { root }.Concat(root.Descendants())).OfType<PrecompilerTriviaNode>()
            .Where(body => body.SourceLocation.Range.Start.Line <= at && at <= body.SourceLocation.Range.End.Line)
            .OrderBy(body => body.SourceLocation.Range.End.Line - body.SourceLocation.Range.Start.Line).Take(1).Select(body => body.SourceLocation)];
    }
}
