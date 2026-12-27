using RDCore.Runtime.Semantics.Abstract;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics.Builders;
using RDCore.SDK.Semantics.Flags;

namespace RDCore.Runtime.Semantics.LetCoercion;

/// <summary>
/// MS-VBAL 5.5.1.2.10 Let-coercion to and from <c>VBNullType</c>
/// </summary>
public record class VBNullTypeLetCoercionRuntimeSemantics(
    IErrorDetailsRecorder ErrorDetails)
    : LetCoercionRuntimeSemantics<VBNullType>(ErrorDetails)
{
    public override LetCoercionResult EvaluateLetCoercion(
        IRuntimeSymbolResolver resolver,
        ExpressionNode expression,
        LetCoercionStackFrame frame) => frame.SourceValue switch
        {
            // MS-VBAL 5.5.1.2.10: Null -> a resizable array or UDT is Type mismatch (13), not Overflow.
            VBNullValue when frame.DestinationTypeDesc.GetTargetType() is VBUserDefinedType or VBResizableArrayType
                => LetCoercionResult.Error(OnLetCoercionTypeMismatch(expression, frame)),

            // MS-VBA says 424 of Null to a class or Object, as of any other value that is not an object (observed in Excel), where MS-VBAL 5.5.1.2.10 says 94.
            VBNullValue when frame.DestinationTypeDesc.GetTargetType() is VBObjectType or VBClassType
                => LetCoercionResult.Error(OnLetCoercionObjectRequired(expression, frame)),

            VBNullValue when frame.DestinationTypeDesc.GetTargetType() is not VBNullType and not VBFixedSizeArrayType and not VBVariantType
                => LetCoercionResult.Error(OnLetCoercionInvalidUseOfNull(expression, frame)),

            _ => LetCoercionResult.NotApplicable(frame)
        };

    protected override ILetCoercionSemanticContextBuilder AnalyzeLetCoercionOperation(
        ILetCoercionSemanticContextBuilder builder,
        IRuntimeSymbolResolver resolver,
        ExpressionNode expression,
        LetCoercionStackFrame frame)
    {
        // the operand is the Null one, and it is that operand's coercion that fails (MS-VBAL 5.5.1.2.10).
        builder.AddLetCoercionFlags(ConversionSemanticFlags.NullOperand |
            frame.SourceValue switch
            {
                VBNullValue when frame.DestinationTypeDesc.GetTargetType() is VBUserDefinedType or VBResizableArrayType
                    => ConversionSemanticFlags.Failed,

                VBNullValue when frame.DestinationTypeDesc.GetTargetType() is not VBNullType and not VBFixedSizeArrayType and not VBVariantType
                    => ConversionSemanticFlags.Failed,
                _ => 0
            }, frame.OperandIndex);
        return builder;
    }
}
