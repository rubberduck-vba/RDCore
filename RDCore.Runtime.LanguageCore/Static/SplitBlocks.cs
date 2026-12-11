using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using System.Collections.Immutable;

namespace RDCore.Runtime.LanguageCore.Static;

/// <summary>
/// The blocks of a module that conditional compilation splits: a block statement that opens in one branch of a <c>#If</c> and ends in another or outside it
/// (<strong>MS-VBAL §3.4</strong>).
/// </summary>
/// <remarks>
/// Conditional compilation is applied to the lines before the syntax is read (<strong>MS-VBAL §3.4</strong>), and the parser reads every branch. A block that
/// starts and ends in the same branch, or outside every branch, is the same block in both readings. A block that does not is a block of the text as written
/// and of no live code, whatever the constants are: the module is read again from the lines that are live.
/// </remarks>
public static class SplitBlocks
{
    /// <summary>
    /// Whether a module's block structure is split by conditional compilation: a block statement (<c>If</c>, <c>For</c>, <c>For Each</c>, <c>Do</c>,
    /// <c>While</c>, <c>With</c>, <c>Select Case</c>) whose start and end are not both live or both in one dead range, or a grammar error that lies in a dead
    /// range. <strong>MS-VBAL §3.4</strong>: conditional compilation is applied to the lines, before the syntax, so a module with such a block is read again
    /// from its live lines.
    /// </summary>
    /// <param name="tree">The module as first parsed, every branch read.</param>
    /// <param name="errors">
    /// The first parse's grammar errors, that is, its syntax errors that are not on a directive's line: a directive's errors are the directive's, and are kept
    /// whatever the module's lines are.
    /// </param>
    /// <param name="dead">
    /// The ranges of the dead branches, as the environment host evaluated the module's directives with the project's constants.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the module must be parsed again from its live lines; <see langword="false"/> when the first parse stands.
    /// </returns>
    public static bool Straddles(ModuleNode tree, ImmutableArray<VBSyntaxErrorInfo> errors, ImmutableArray<SourceLocation> dead)
    {
        if (dead.IsDefaultOrEmpty)
        {
            return false;
        }

        // an error that is in a dead range, or in a statement that begins in one, is what the parse made of lines the live code does not have: a closer split
        // whose first closer is live closes the block there, and the stray closer after it is an error in no statement, which recovery ends the procedure at.
        var options = new StaticSemanticsOptions(dead);
        return errors.Any(error => options.IsDeadAt(error.Location)
                || error.StatementStart is { } statement && options.IsDeadAt(error.Location with { Range = new SourceRange(statement, statement) }))
            || tree.Descendants().Any(node => !options.IsDead(node.SourceLocation) && ErrorOf(node, options) is not null);
    }

    // the error MS-VBA reports of a block that a branch of a #If splits: a live opening statement whose end is excluded is not closed, and a live end whose
    // opening statement is excluded closes no block; a block with both ends excluded and live code between them is reported where that code begins. Each is
    // reported at its live statement, with MS-VBA's description. None for a statement that is no block, or a block that is not split.
    internal static VBCompileErrorInfo? ErrorOf(SyntaxNode node, StaticSemanticsOptions options)
    {
        (VBCompileErrorId Opened, VBCompileErrorId Closed)? block = node switch
        {
            IfBlockStatementNode => (VBCompileErrorId.BlockIfWithoutEndIf, VBCompileErrorId.EndIfWithoutBlockIf),
            ForStatementNode or ForEachStatementNode => (VBCompileErrorId.ForWithoutNext, VBCompileErrorId.NextWithoutFor),
            DoLoopStatementNode or DoLoopUntilStatementNode or DoLoopWhileStatementNode or DoUntilLoopStatementNode or DoWhileLoopStatementNode
                => (VBCompileErrorId.DoWithoutLoop, VBCompileErrorId.LoopWithoutDo),
            WithStatementNode => (VBCompileErrorId.ExpectedEndWith, VBCompileErrorId.EndWithWithoutWith),
            SelectCaseStatementNode => (VBCompileErrorId.SelectCaseWithoutEndSelect, VBCompileErrorId.EndSelectWithoutSelectCase),
            WhileWendStatementNode => (VBCompileErrorId.SyntaxError, VBCompileErrorId.WendWithoutWhile),
            _ => null,
        };

        if (block is not (var opened, var closed))
        {
            return null;
        }

        var (document, range) = node.SourceLocation;
        (VBCompileErrorId Id, SourcePosition At)? error = (options.DeadRangeAt(document, range.Start), options.DeadRangeAt(document, range.End)) switch
        {
            (null, null) => null,
            (null, not null) => (opened, range.Start),
            (not null, null) => (closed, range.End),
            ({ } start, not null) => (VBCompileErrorId.SyntaxError, start.End),
        };

        return error is (var id, var at)
            ? VBCompileErrorInfo.For(id, node.SourceLocation with { Range = new SourceRange(at, at) },
                Exceptions.VBCompileError_BlockEndsInAnotherBranch_Verbose)
            : null;
    }
}
