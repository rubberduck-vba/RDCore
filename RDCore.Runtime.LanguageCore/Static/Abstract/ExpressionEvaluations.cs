using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.LanguageCore.Static.Abstract;

// an expression is evaluated once however deep it is nested: evaluating it again at each level makes a nested call's work a power of its depth.
internal sealed class ExpressionEvaluations
{
    private readonly Dictionary<ExpressionNode, (StaticEvaluationContext Context, StaticSemanticsEvaluationResult Result)> _evaluated = new(ReferenceEqualityComparer.Instance);

    // the namespace each expression of the tree names, if any, for the resolver and scope it was asked of.
    private readonly Dictionary<ExpressionNode, (ISymbolResolver Resolver, Uri Scope, Symbol? Named)> _namespaces = new(ReferenceEqualityComparer.Instance);

    // what an expression names (NamespaceExpressions.NamespaceOf), a member access classified from what its owner was classified as and each level kept:
    // asking of the whole owner at every level of a chain resolves the chain below it again, so a chain's cost would be the square of its length.
    public Symbol? NamespaceOf(ISymbolResolver resolver, Uri scope, ExpressionNode expression)
    {
        if (_namespaces.TryGetValue(expression, out var kept) && ReferenceEquals(kept.Resolver, resolver) && kept.Scope == scope)
        {
            return kept.Named;
        }

        var named = expression is MemberAccessExpressionNode { Owner: { } owner } access
            ? resolver.NamespaceOf(access, NamespaceOf(resolver, scope, owner), scope)
            : resolver.NamespaceOf(expression, scope);
        _namespaces[expression] = (resolver, scope, named);
        return named;
    }

    public bool TryGet(in StaticEvaluationContext context, ExpressionNode expression, out StaticSemanticsEvaluationResult result)
    {
        if (_evaluated.TryGetValue(expression, out var evaluated) && Answers(evaluated.Context, context))
        {
            result = evaluated.Result;
            return true;
        }

        result = default;
        return false;
    }

    public void Add(in StaticEvaluationContext context, ExpressionNode expression, StaticSemanticsEvaluationResult result)
        => _evaluated[expression] = (context, result);

    private static bool Answers(in StaticEvaluationContext evaluated, in StaticEvaluationContext asked)
        => ReferenceEquals(evaluated.Resolver, asked.Resolver) && ReferenceEquals(evaluated.Scope, asked.Scope)
            && Equals(evaluated.EnclosingWithTargetType, asked.EnclosingWithTargetType)
            && Equals(evaluated.Environment, asked.Environment)
            && (asked.Facts is null || ReferenceEquals(asked.Facts, evaluated.Facts))
            && (asked.Bindings is null || ReferenceEquals(asked.Bindings, evaluated.Bindings));
}
