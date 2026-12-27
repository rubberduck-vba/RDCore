using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.SDK;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Analysis;
using RDCore.SDK.Semantics.Builders;
using RDCore.SDK.Semantics.Context;
using RDCore.SDK.Semantics.Facts;
using RDCore.Runtime.LanguageCore.Plans;
using RDCore.SDK.Semantics.Runtime.Operators;
using System.Numerics;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Semantics.Operators;

/// <summary>
/// Provides <c>virtual</c> overloads to simplify the implementation of <em>unary arithmetic operators</em> runtime semantics.
/// </summary>
public abstract record class UnaryArithmeticOperatorRuntimeSemantics(
    ILetCoercionRuntimeSemanticsProvider LetCoercionProvider, 
    IErrorDetailsRecorder ErrorDetails) 
    : UnaryOperatorRuntimeSemantics<UnaryArithmeticOperatorSemanticContext, ArithmeticOperatorSemanticFlags>(LetCoercionProvider, ErrorDetails)
{
    protected sealed override ISemanticContextContributor<UnaryArithmeticOperatorSemanticContext, ArithmeticOperatorSemanticFlags> AnalyzeEffectiveType(
        ISemanticContextContributor<UnaryArithmeticOperatorSemanticContext, ArithmeticOperatorSemanticFlags> builder,
        DetermineOperatorEffectiveTypeResult context)
    {
        // the error that stopped the operation - a missing effective type among them - is reported once, by the analysis.
        return context.Result switch
        {
            VBNumericType => builder.AddFlags(ArithmeticOperatorSemanticFlags.VBNumericEffectiveType),
            VBDateType => builder.AddFlags(ArithmeticOperatorSemanticFlags.VBDateEffectiveType),
            VBNullType => builder.AddFlags(ArithmeticOperatorSemanticFlags.VBNullEffectiveType),
            _ => builder
        };
    }

    protected override OperatorFact? CreateFact(
        string token, ExpressionNode expression, VBType? effectiveType, ArithmeticOperatorSemanticFlags flags,
        StringComparisonRules comparison, bool isValueKnown, VBErrorInfo? error)
        => new ArithmeticOperatorFact(expression.Identity, expression.SourceLocation, token, effectiveType, isValueKnown, error, flags);

    /// <summary>
    /// The operator: one of the <c>Tokens</c> arithmetic operators, which is what its <see cref="OperationPlan"/> is made for.
    /// </summary>
    protected abstract string Operator { get; }

    /// <remarks>
    /// The effective type is the operation's plan (<see cref="OperationPlanner"/>), made once for each value type and kept.
    /// </remarks>
    protected sealed override DetermineOperatorEffectiveTypeResult DetermineOperatorEffectiveType(
        IRuntimeSymbolResolver resolver,
        ExpressionNode expression,
        OperatorEvaluationFrame frame)
        => EffectiveTypeOf(OperationPlanner.ForValue(Operator, frame[InputIndex.UnaryOperand].TypeInfo), expression);

    /// <summary>
    /// Evaluates the runtime semantics of a unary arithmetic operator, computing the result in the
    /// effective type's own CLR representation. Integral overflow (e.g. negating the minimum value of
    /// a signed integral type) is surfaced as <see cref="VBRuntimeErrorId.Overflow"/> - or, for a Variant operand, evaluated again in a wider type
    /// (<see cref="VariantArithmeticOverflow"/>).
    /// </summary>
    /// <param name="frame">The frame of the operation: what it says of the operand as it was given decides what an overflow does.</param>
    /// <param name="effectiveType">The <em>effective data type</em> of the operation.</param>
    /// <param name="operand">The unary operand being evaluated, already let-coerced to <paramref name="effectiveType"/>.</param>
    /// <param name="expression">The unary operator expression, for error attribution.</param>
    protected virtual RuntimeSemanticsEvaluationResult EvaluateRuntimeSemantics(
        OperatorEvaluationFrame frame, VBNumericType effectiveType, VBNumericTypedValue operand, ExpressionNode expression)
    {
        try
        {
            VBTypedValue result = effectiveType switch
            {
                VBByteType => new VBByteValue(EvaluateNumericOp(((VBByteValue)operand).Value)),
                VBIntegerType => new VBIntegerValue(EvaluateNumericOp(((VBIntegerValue)operand).Value)),
                VBLongType => new VBLongValue(EvaluateNumericOp(((VBLongValue)operand).Value)),
                VBLongLongType => new VBLongLongValue(EvaluateNumericOp(((VBLongLongValue)operand).Value)),
                VBSingleType => new VBSingleValue(EvaluateNumericOp(((VBSingleValue)operand).Value)),
                VBDoubleType => new VBDoubleValue(EvaluateNumericOp(((VBDoubleValue)operand).Value)),
                VBCurrencyType => new VBCurrencyValue(EvaluateNumericOp(((VBCurrencyValue)operand).Value.Value)),
                VBDecimalType => new VBDecimalValue(EvaluateNumericOp(((VBDecimalValue)operand).Value)),
                _ => throw new NotSupportedException($"Effective type '{effectiveType.Name}' is not a supported arithmetic numeric type."),
            };
            return RuntimeSemanticsEvaluationResult.Success(result);
        }
        catch (OverflowException) when (VariantArithmeticOverflow.Widens(frame, effectiveType)
            && VariantArithmeticOverflow.Widened(EvaluateNumericOp(operand.AsDouble)) is { } widened)
        {
            return RuntimeSemanticsEvaluationResult.Success(widened);
        }
        catch (OverflowException) when (VariantArithmeticOverflow.WidensLongLong(frame, effectiveType))
        {
            return RuntimeSemanticsEvaluationResult.Success(new VBDoubleValue(EvaluateNumericOp(operand.AsDouble)));
        }
        catch (OverflowException)
        {
            return RuntimeSemanticsEvaluationResult.Error(OnRuntimeError(VBRuntimeErrorId.Overflow, expression, Exceptions.VBRuntimeError_ArithmeticOverflow));
        }
    }

    /// <summary>
    /// Evaluates the runtime semantics of a unary arithmetic operator whose effective type is <see cref="VBDateType"/>.<br/>
    /// 👉 the operand has been let-coerced to a <see cref="VBDoubleValue"/> during validation.
    /// </summary>
    /// <param name="frame">The frame of the operation: what it says of the operand as it was given decides what an overflow does.</param>
    /// <param name="effectiveType">The <em>effective data type</em> of the operation.</param>
    /// <param name="operand">The unary operand being evaluated.</param>
    /// <param name="expression">The unary operator expression, for error attribution.</param>
    protected virtual RuntimeSemanticsEvaluationResult EvaluateRuntimeSemantics(
        OperatorEvaluationFrame frame, VBDateType effectiveType, VBNumericTypedValue operand, ExpressionNode expression)
    {
        // a result that is not a date (the negation of a date past 1700) is an overflow, or the Double with a Variant operand (MS-VBA, recorded in Excel).
        var serial = EvaluateNumericOp(((VBDoubleValue)operand).Value);
        return VBDateType.IsValidSerial(serial)
            ? RuntimeSemanticsEvaluationResult.Success(new VBDateValue(serial))
            : VariantArithmeticOverflow.WidensDate(frame, serial)
                ? RuntimeSemanticsEvaluationResult.Success(new VBDoubleValue(serial))
                : RuntimeSemanticsEvaluationResult.Error(OnRuntimeError(VBRuntimeErrorId.Overflow, expression, Exceptions.VBRuntimeError_ArithmeticOverflow));
    }

    /// <summary>
    /// Evaluates the numeric result of a unary arithmetic operation in the effective type's own representation.
    /// </summary>
    /// <typeparam name="T">The CLR representation of the operation's <em>effective numeric type</em>.</typeparam>
    /// <param name="operand">The managed value of a numeric unary expression operand, in the operation's effective type.</param>
    protected abstract T EvaluateNumericOp<T>(T operand) where T : INumber<T>;
}
