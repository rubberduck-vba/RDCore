using RDCore.Runtime.Semantics.Abstract;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics.Builders;
using RDCore.SDK.Semantics.Flags;

namespace RDCore.Runtime.Semantics.LetCoercion;

/// <summary>
/// MS-VBAL 5.5.1.2.12 Let-coercion to <c>VBVariantType</c>
/// </summary>
public record class VBVariantTypeLetCoercionRuntimeSemantics(
    ILetCoercionRuntimeSemanticsProvider Provider,
    IErrorDetailsRecorder ErrorDetails) 
    : LetCoercionRuntimeSemantics<VBVariantType>(ErrorDetails) 
{
    public override LetCoercionResult EvaluateLetCoercion(
        IRuntimeSymbolResolver resolver, 
        ExpressionNode expression, 
        LetCoercionStackFrame frame) => frame.SourceValue switch
        {
            // a large array, for whose copy there may be no memory.
            VBArrayValue { IsLarge: true } array => array.TryDataCopy(out var copy)
                ? LetCoercionResult.Success(new VBVariantValue(copy))
                : OnLetCoercionOutOfMemory(expression, frame),

            // "The result is a copy of the source value": an array or a record the Variant is given is its own, and shares no element with the source.
            not VBObjectValue and not VBNothingValue =>
                LetCoercionResult.Success(new VBVariantValue(DataValues.Copy(frame.SourceValue))),

            _ => LetCoercionResult.NotApplicable(frame)
        };

    protected override ILetCoercionSemanticContextBuilder AnalyzeLetCoercionOperation(
        ILetCoercionSemanticContextBuilder builder,
        IRuntimeSymbolResolver resolver,
        ExpressionNode expression,
        LetCoercionStackFrame frame) => builder.AddFlags(ConversionSemanticFlags.VariantTarget);
}
