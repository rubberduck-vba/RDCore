using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Values.Meta;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Analysis;
using RDCore.SDK.Semantics.Builders;
using RDCore.SDK.Semantics.Context;
using RDCore.SDK.Semantics.Context.Abstract;
using RDCore.SDK.Semantics.Facts;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Plans;
using System.Numerics;

namespace RDCore.Runtime.Semantics.Operators.Logical;

/// <summary>
/// <strong>MS-VBAL 5.6.9.8 Logical Operators</strong><br/>
/// 👉 Logical operators are <em>simple data operators</em> 
/// that perform <strong>bitwise computations</strong> on their operands.
/// </summary>
public abstract record class BinaryLogicalOperatorRuntimeSemantics(
    ILetCoercionRuntimeSemanticsProvider LetCoercionSemanticsProvider, 
    IErrorDetailsRecorder ErrorDetails)
    : BinaryOperatorRuntimeSemantics<BinaryLogicalOperatorSemanticContext, LogicalOperatorSemanticFlags>(LetCoercionSemanticsProvider, ErrorDetails)
{
    /// <summary>
    /// Evaluates the bitwise result of a binary logical operation in the effective type's own representation.
    /// </summary>
    /// <typeparam name="T">The CLR representation of the operation's <em>effective integral type</em>.</typeparam>
    /// <param name="lhs">The managed value of the left-hand side (LHS) operand, in the operation's effective type.</param>
    /// <param name="rhs">The managed value of the right-hand side (RHS) operand, in the operation's effective type.</param>
    protected abstract T EvaluateBitwiseOp<T>(T lhs, T rhs) where T : IBinaryInteger<T>;

    /// <summary>
    /// Computes the bitwise result in the effective type's own CLR representation, dispatching
    /// <see cref="EvaluateBitwiseOp{T}(T, T)"/> on the effective integral type. Operands have already
    /// been let-coerced to <paramref name="effectiveType"/> by the evaluation pipeline.
    /// </summary>
    protected RuntimeSemanticsEvaluationResult EvaluateBitwise(VBType effectiveType, VBTypedValue lhs, VBTypedValue rhs)
    {
        VBTypedValue result = effectiveType switch
        {
            VBBooleanType => new VBBooleanValue(EvaluateBitwiseOp(BooleanBits(lhs), BooleanBits(rhs)) != 0),
            VBByteType => new VBByteValue(EvaluateBitwiseOp(((VBByteValue)lhs).Value, ((VBByteValue)rhs).Value)),
            VBIntegerType => new VBIntegerValue(EvaluateBitwiseOp(((VBIntegerValue)lhs).Value, ((VBIntegerValue)rhs).Value)),
            VBLongType => new VBLongValue(EvaluateBitwiseOp(((VBLongValue)lhs).Value, ((VBLongValue)rhs).Value)),
            VBLongLongType => new VBLongLongValue(EvaluateBitwiseOp(((VBLongLongValue)lhs).Value, ((VBLongLongValue)rhs).Value)),
            _ => throw new NotSupportedException($"Effective type '{effectiveType.Name}' is not a supported logical/bitwise type."),
        };
        return RuntimeSemanticsEvaluationResult.Success(result);
    }

    // VBA Boolean is bitwise over its -1 / 0 representation.
    private static int BooleanBits(VBTypedValue value) => value switch
    {
        VBBooleanValue b => b.Value.StoredValue != 0 ? -1 : 0,
        VBNumericTypedValue n => n.AsDouble != 0 ? -1 : 0,
        _ => 0,
    };

    /// <summary>
    /// The operand's value for the MS-VBAL 5.6.9.8 binary Null-operand tables, which treat Boolean
    /// as an integral value via its -1/0 representation (RD-VBAL §5.0.2.1) — the same convention
    /// <see cref="BooleanBits"/> already applies for the both-integral bitwise fast path.
    /// <see langword="null"/> for any operand the tables don't classify as integral. The value is the whole number it is, which a LongLong past 2^53 is not
    /// as a Double.
    /// </summary>
    protected static long? AsNullOperandTableValue(VBTypedValue value) => value switch
    {
        VBBooleanValue b => b.Value.StoredValue != 0 ? -1L : 0L,
        _ => ValueConversions.WholeValueOf(value),
    };

    /// <summary>
    /// Builds a MS-VBAL 5.6.9.8 Null-operand-table result in the operation's effective type — a
    /// <see cref="VBBooleanValue"/> for a Boolean effective type (Boolean is Let-coerced to Integer
    /// for the bitwise step, but the operator's result is Let-coerced back), the effective
    /// <see cref="VBNumericType"/>'s own representation of <paramref name="value"/> otherwise.
    /// </summary>
    /// <remarks>
    /// The value is an operand let-coerced to the effective type, or 0: it is within the range of the type.
    /// </remarks>
    protected static VBTypedValue CreateNullOperandTableResult(VBType effectiveType, long value) =>
        effectiveType is VBBooleanType ? new VBBooleanValue(value != 0) : ValueConversions.FromWhole(value, (VBNumericType)effectiveType).Value!;

    /// <summary>
    /// What MS-VBA gives for an <c>Or</c> or an <c>Imp</c> beside a <c>Null</c>: <paramref name="result"/>, computed with 0 in place of the <c>Null</c>,
    /// or <c>Null</c> when no bit of it is set.
    /// </summary>
    /// <remarks>
    /// MS-VBAL 5.6.9.8.3 keeps the zero of an <c>Or</c>, and 5.6.9.8.6 the zero of a <c>Byte</c> 255 <c>Imp Null</c>. An <paramref name="operand"/> that is
    /// not known assumes a value, so no bit set says nothing of it: the result stays.
    /// </remarks>
    /// <param name="result">The result computed with 0 in place of the <c>Null</c>, in the operation's effective type.</param>
    /// <param name="operand">The operand that is not <c>Null</c>.</param>
    protected static VBTypedValue NullWhenNoBitIsSet(VBTypedValue result, VBTypedValue operand)
        => AsNullOperandTableValue(result) == 0 && !operand.IsIndeterminate ? VBNullValue.Null : result;

    protected override OperatorFact? CreateFact(
        string token, ExpressionNode expression, VBType? effectiveType, LogicalOperatorSemanticFlags flags,
        StringComparisonRules comparison, bool isValueKnown, VBErrorInfo? error)
        => new LogicalOperatorFact(expression.Identity, expression.SourceLocation, token, effectiveType, isValueKnown, error, flags);

    /// <summary>
    /// The operator: one of the <c>Tokens</c> logical operators, which is what its <see cref="OperationPlan"/> is made for.
    /// </summary>
    protected abstract string Operator { get; }

    /// <remarks>
    /// The effective type is the operation's plan (<see cref="OperationPlanner"/>), made once for each pair of value types and kept. A Boolean operation is
    /// evaluated over the -1/0 of its operands, which are let-coerced to Boolean.
    /// </remarks>
    protected sealed override DetermineOperatorEffectiveTypeResult DetermineBinaryOperatorEffectiveType(
        IRuntimeSymbolResolver resolver,
        BinaryLogicalOperatorSemanticContext context,
        ExpressionNode expression,
        OperatorEvaluationFrame frame)
        => EffectiveTypeOf(OperationPlanner.ForValues(
            Operator, frame[InputIndex.BinaryLeftOperand].GetTargetType(), frame[InputIndex.BinaryRightOperand].GetTargetType()), expression);

    protected override RuntimeSemanticsEvaluationResult EvaluateBinaryOperatorExpressionResult(
        IRuntimeSymbolResolver resolver,
        BinaryLogicalOperatorSemanticContext context, 
        ExpressionNode expression, 
        OperatorEvaluationFrame frame)
    {
        var lhs = frame[InputIndex.BinaryLeftOperand];
        var rhs = frame[InputIndex.BinaryRightOperand];

        // both operands are integral (or Boolean): a plain bitwise computation in the effective type.
        // the evaluation pipeline has already let-coerced them to it.
        if (lhs.TypeInfo is IIntegralNumericType or VBBooleanType && rhs.TypeInfo is IIntegralNumericType or VBBooleanType)
        {
            return EvaluateBitwise(frame.EffectiveType, lhs, rhs);
        }
        // a Null effective type is two Null operands, whatever holds them: a Variant holding Null is no different from Null.
        else if (frame.EffectiveType is VBNullType)
        {
            return EvaluateNullBinaryExpressionResult();
        }

        return EvaluateSemanticallly(resolver, expression, frame);
    }

    /// <summary>
    /// Evaluates the not-bitwise evaluation branches of the MS-VBAL specifications for a logical operator.
    /// </summary>
    /// <remarks>
    /// Operands are <strong>explicitly specified</strong> as being evaluated bitwise only given specific operand data types.
    /// Base implementation has already handled the case where both operands are <see cref="IIntegralNumericType"/>, and the case where they're both <c>Null</c>.
    /// </remarks>
    protected abstract RuntimeSemanticsEvaluationResult EvaluateSemanticallly(
        IRuntimeSymbolResolver resolver, 
        ExpressionNode expression, 
        OperatorEvaluationFrame frame);

    protected override ISemanticContextContributor<BinaryLogicalOperatorSemanticContext, LogicalOperatorSemanticFlags> Analyze(
        IRuntimeSymbolResolver resolver,
        ConversionOperationSemanticContext coercionContext,
        ISemanticContextContributor<BinaryLogicalOperatorSemanticContext, LogicalOperatorSemanticFlags> builder,
        ExpressionNode expression,
        OperatorAnalysisContext analysisContext,
        params VBTypedValue[] operands)
    {
        return LogicalOperatorAnalysis.Analyze(builder, analysisContext.EffectiveTypeResult, operands);
    }
}
