using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;

namespace RDCore.Runtime.LanguageCore.Flow;

/// <summary>
/// What the flow analyses share: the symbol a binding of the static pass names, and the expressions a statement evaluates.
/// </summary>
internal static class FlowSymbols
{
    /// <summary>
    /// The symbol whose identity is <paramref name="id"/>, when one of the scopes declares it.
    /// </summary>
    /// <param name="scopes">The scopes of the workspace.</param>
    /// <param name="id">The binding.</param>
    public static Symbol? SymbolOf(ScopeTree scopes, SemanticId id)
        => scopes.TryGetScope(id.Uri, out var scope)
            ? scope.SelfAndAncestors().SelectMany(outer => outer.Declarations).FirstOrDefault(symbol => symbol.SemanticId == id)
            : null;

    /// <summary>
    /// What a statement itself evaluates, every expression under it in tree order, and not what is in the blocks it guards: those are instructions of
    /// their own.
    /// </summary>
    /// <param name="node">The statement, or an expression of one; <see langword="null"/> for none.</param>
    public static IEnumerable<SyntaxNode> ExpressionsOf(SyntaxNode? node)
    {
        foreach (var child in node?.Children ?? [])
        {
            if (child is StatementNode)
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
