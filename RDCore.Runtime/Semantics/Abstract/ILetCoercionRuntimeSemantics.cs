using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics.Analysis;
using RDCore.SDK.Semantics.Builders;
using RDCore.SDK.Semantics.Context.Abstract;

namespace RDCore.Runtime.Semantics.Abstract;

// MS-VBAL §5.5.1.2: the let-coercion of a value to one declared type. The expression is the coerced value's own: an operand of an operator, or a
// construct that coerces with no operator node of its own (a condition's truth test). A run-time error is in the result, never thrown.
public interface ILetCoercionRuntimeSemantics
{
    Type LetCoercionSpecification { get; }

    LetCoercionResult EvaluateLetCoercion(
        IRuntimeSymbolResolver resolver,
        ExpressionNode expression,
        LetCoercionStackFrame frame);

    // the semantic context of the coercion, which analyzers (RDCore.Diagnostics, extensions) analyze.
    LetCoercionAnalysisContext Analyze(
        ILetCoercionSemanticContextBuilder builder, 
        IRuntimeSymbolResolver resolver, 
        ExpressionNode expression, 
        LetCoercionStackFrame frame,
        LetCoercionResult result);
}
