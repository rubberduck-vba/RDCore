using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Meta;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics.Facts;

namespace RDCore.Runtime.Semantics.LetCoercion;

// MS-VBAL §5.5.1.2: a value that no code wrote (an argument a host gives, an operand an extension's library gives) Let-coerced to a declared type exactly as
// an assignment of it would be, by the session's own coercion. The value is a literal of the given place, which is where an error it raises is said to be.
public static class ValueLetCoercion
{
    public static RuntimeSemanticsEvaluationResult Coerce(
        ILetCoercionRuntimeSemanticsProvider letCoercion, IRuntimeSession session, VBTypedValue value, VBType type, SourceLocation location)
    {
        var literal = Literal(value, location);
        var coerced = letCoercion.EvaluateLetCoercionSemantics(session.Symbols.Resolver, literal, new()
        {
            NodeId = literal.Identity,
            SourceValue = value,
            DestinationTypeDesc = new VBTypeDescValue(type),
            Site = ConversionSite.Assignment,
        });

        return coerced switch
        {
            { IsSuccess: true, Result: { } result } => RuntimeSemanticsEvaluationResult.Success(result),
            { ErrorInfo: { } error } => RuntimeSemanticsEvaluationResult.Error(error),
            _ => RuntimeSemanticsEvaluationResult.InternalError(),
        };
    }

    public static LiteralExpressionNode Literal(VBTypedValue value, SourceLocation location)
        => new(new SyntaxNodeId(location.Uri?.AbsolutePath ?? string.Empty, []), location, value);
}
