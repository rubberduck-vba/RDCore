using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics.Builders;
using RDCore.SDK.Semantics.Context;
using RDCore.SDK.Semantics.Context.Abstract;

namespace RDCore.Runtime.Semantics.Abstract;

// the runtime semantics of a node: Evaluate runs it in the semantic context Analyze built, and returns a run-time error in its result, never throws it.
public interface IRuntimeSemantics<TContext, TFlags>
    where TContext : SemanticContext<TFlags>, new()
    where TFlags : struct, Enum
{
    RuntimeSemanticsEvaluationResult Evaluate(
        IRuntimeSession session,
        TContext context,
        SyntaxNode node,
        params VBTypedValue[] inputs);

    // returns its builder.
    ISemanticFlagsAccumulator<TFlags> Analyze(
        IRuntimeSession session,
        ConversionOperationSemanticContext conversionContext,
        ISemanticFlagsAccumulator<TFlags> builder,
        SyntaxNode node,
        params VBTypedValue[] inputs);
}
