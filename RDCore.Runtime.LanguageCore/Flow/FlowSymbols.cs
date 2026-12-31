using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Statements;

namespace RDCore.Runtime.LanguageCore.Flow;

/// <summary>
/// What the flow analyses and the refactorings share: the expressions a statement evaluates.
/// </summary>
internal static class FlowSymbols
{
    /// <summary>
    /// What a statement itself evaluates, every expression under it in tree order: the values of the clauses of a <c>Case</c> are among them. What is in the
    /// blocks it guards is not, since a block is not a child of its statement (a <c>Do While</c> or <c>Do Until</c> the parser could not build aside): its
    /// statements are instructions of their own.
    /// </summary>
    /// <param name="node">The statement, or an expression of one; <see langword="null"/> for none.</param>
    public static IEnumerable<SyntaxNode> ExpressionsOf(SyntaxNode? node)
    {
        foreach (var child in node?.Children ?? [])
        {
            // the name of the event a RaiseEvent raises is not evaluated (MS-VBAL §5.4.2.20).
            if (node is KeywordStatementNode { Token: Tokens.RaiseEvent } raise && ReferenceEquals(child, raise.Inputs[0]))
            {
                continue;
            }

            yield return child;
            foreach (var descendant in ExpressionsOf(child))
            {
                yield return descendant;
            }
        }
    }
}
