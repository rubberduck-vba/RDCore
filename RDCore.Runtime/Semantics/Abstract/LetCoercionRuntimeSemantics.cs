using RDCore.Runtime.Semantics.Conversion;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics.Analysis;
using RDCore.SDK.Semantics.Builders;
using RDCore.SDK.Semantics.Flags;
using System.Diagnostics.CodeAnalysis;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Semantics.Abstract;

/// <summary>
/// The base class for all <em>let-coercion strategies</em>.
/// </summary>
/// <typeparam name="TStrategy">The <see cref="VBType"/> for which this <em>let-coercion runtime semantics</em> implementation is applicable.</typeparam>
/// <remarks>
/// 👉 Let-coercion runtime mechanics specifically <strong>do not inherit</strong> <c>RuntimeSemantics</c>.
/// </remarks>
/// <see cref="LetCoercionRuntimeSemanticsProvider"/>
public abstract record class LetCoercionRuntimeSemantics<TStrategy> : ILetCoercionRuntimeSemantics
    where TStrategy : VBType
{
    private readonly IErrorDetailsRecorder _errorDetails;
    protected LetCoercionRuntimeSemantics(IErrorDetailsRecorder errorDetails)
    {
        _errorDetails = errorDetails;
    }

    public Type LetCoercionSpecification { get; } = typeof(TStrategy);

    /// <summary>
    /// Evaluates let-coercion runtime semantics.
    /// </summary>
    /// <typeparam name="TContext">The type of <em>semantic context</em> of the <c>expression</c> the let-coercion is occurring inside of.</typeparam>
    /// <typeparam name="TFlags">The type of semantic flags associated with the semantic context of the <c>expression</c>.</typeparam>
    /// <param name="resolver">A symbol lookup service.</param>
    /// <param name="expression">The <c>ExpressionNode</c> that is being evaluated.</param>
    /// <param name="frame">The current stack frame of the coercion operation.</param>
    /// <returns></returns>
    public abstract LetCoercionResult EvaluateLetCoercion(
        IRuntimeSymbolResolver resolver, 
        ExpressionNode expression, 
        LetCoercionStackFrame frame);

    /// <summary>
    /// Override this method to add specialized flags and/or diagnostics to the semantic context of a <em>let-coercion</em> operation.
    /// </summary>
    /// <param name="builder">Builds the semantic context of the conversion operation.</param>
    /// <param name="resolver">A symbol lookup service.</param>
    /// <param name="expression">The <c>ExpressionNode</c> that is being evaluated.</param>
    /// <param name="frame">The current stack frame of the coercion operation.</param>
    /// <param name="result">The result of the let-coercion operation for the current stack frame.</param>
    /// <returns>The <see cref="LetCoercionAnalysisContext"/> for the context of this <em>let-coercion</em> operation.</returns>
    public LetCoercionAnalysisContext Analyze(
        ILetCoercionSemanticContextBuilder builder, 
        IRuntimeSymbolResolver resolver, 
        ExpressionNode expression, 
        LetCoercionStackFrame frame,
        LetCoercionResult result)
    {
        var coercionSemanticContext = AnalyzeLetCoercionOperation(builder, resolver, expression, frame);
        var flags = coercionSemanticContext.Flags;

        if (flags.HasFlag(ConversionSemanticFlags.Failed))
        {
            builder.AddOnError(result.ErrorInfo?.AsErrorInfo);
            // an Error()/Success() call isn't required to attach its own frame for the ordinary case,
            // but LetCoercionAnalysisContext.Merge (the caller's caller) unconditionally reads
            // Result.Frame — guarantee at least the current frame is present rather than propagate an
            // empty Frames array into a later IndexOutOfRangeException.
            return new(expression.Identity, result.Frames.IsEmpty ? result with { Frames = [frame] } : result, flags);
        }
        return new(expression.Identity, LetCoercionResult.NotApplicable(frame), flags);
    }

    /// <summary>
    /// Uses a <em>semantic context flags builder</em> to incrementally build the semantic flags in the context of a specific let-coercion evaluation frame.
    /// </summary>
    /// <typeparam name="TContext">The type of <em>semantic context</em> of the <c>expression</c> the let-coercion is occurring inside of.</typeparam>
    /// <typeparam name="TFlags">The type of semantic flags associated with the semantic context of the <c>expression</c>.</typeparam>
    /// <param name="builder">Builds the semantic context of the conversion operation.</param>
    /// <param name="resolver">A symbol lookup service.</param>
    /// <param name="expression">The <c>ExpressionNode</c> that is being evaluated.</param>
    /// <param name="frame">The current stack frame of the coercion operation.</param>
    /// <returns></returns>
    protected abstract ILetCoercionSemanticContextBuilder AnalyzeLetCoercionOperation(
        ILetCoercionSemanticContextBuilder builder, 
        IRuntimeSymbolResolver resolver, 
        ExpressionNode expression, 
        LetCoercionStackFrame frame);

    /// <summary>
    /// Validates that the <c>sourceValue</c> is within the range of <em>destination declared type</em>.
    /// </summary>
    /// <param name="error">Any run-time error that needs to be thrown following this validation, if it failed.</param>
    /// <returns><c>true</c> if the specified <c>sourceValue</c> is within the range of the <c>destinationDeclaredType</c>; <c>false</c> otherwise.</returns>
    protected bool ValidateDestinationTypeRange(ExpressionNode expression, LetCoercionStackFrame frame, [MaybeNullWhen(true)][NotNullWhen(false)] out VBRuntimeErrorInfo? error)
    {
        error = VBNumericType.IsWithinRange(((VBNumericTypedValue)frame.SourceValue).AsDouble, (VBNumericType)frame.DestinationTypeDesc.Target) 
            ? null : OnLetCoercionOverflow(expression, frame);
        // the value is within range if we don't have an impending overflow error:
        return error is null;
    }

    /// <summary>
    /// A helper method to get a <c>VBRuntimeErrorInfo</c> error metadata from derived types as needed.
    /// </summary>
    protected VBRuntimeErrorInfo OnLetCoercionTypeMismatch(ExpressionNode expression, LetCoercionStackFrame frame) =>
        VBRuntimeErrorInfo.For(VBRuntimeErrorId.TypeMismatch, expression.SourceLocation,
            _errorDetails.Record(Exceptions.LetCoercionRuntimeErrorExceptionTypeMismatch_Verbose, expression, [frame]));

    /// <summary>
    /// The result of copying an array there is no memory for.
    /// </summary>
    protected LetCoercionResult OnLetCoercionOutOfMemory(ExpressionNode expression, LetCoercionStackFrame frame) =>
        LetCoercionResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.OutOfMemory, expression.SourceLocation,
            _errorDetails.Record(Exceptions.VBRuntimeError_OutOfMemory_ArrayElements_Verbose, expression, [frame])), frame);

    /// <summary>
    /// The frame with a <c>Variant</c> source replaced by the value it holds, at any depth of nesting.
    /// </summary>
    /// <remarks>
    /// The conversions take the value, not the <c>Variant</c> that holds it, and the provider unwraps a source before it dispatches. A caller that
    /// holds a strategy and calls it itself - a statement coercing its own operand - has no provider to do it, so the strategies that such callers
    /// use say it of themselves, and a <c>Variant</c> operand is no different from the value in it.
    /// </remarks>
    protected static LetCoercionStackFrame WithoutVariant(LetCoercionStackFrame frame)
    {
        while (frame.SourceValue is VBVariantValue { TypedValue: { } wrapped })
        {
            frame = frame with { SourceValue = wrapped };
        }

        return frame;
    }

    /// <summary>
    /// Reports the outcome of a <see cref="ValueConversions"/> conversion as the outcome of this coercion: the
    /// conversion knows what the value becomes or which error it raises, and only the coercion knows where.
    /// </summary>
    protected LetCoercionResult FromConversion(ValueConversionResult conversion, ExpressionNode expression, LetCoercionStackFrame frame)
        => conversion switch
        {
            { IsApplicable: false } => LetCoercionResult.NotApplicable(frame),
            { Error: VBRuntimeErrorId.Overflow } => LetCoercionResult.Error(OnLetCoercionOverflow(expression, frame)),
            { Error: VBRuntimeErrorId.TypeMismatch } => LetCoercionResult.Error(OnLetCoercionTypeMismatch(expression, frame)),
            { Error: VBRuntimeErrorId.InvalidUseOfNull } => LetCoercionResult.Error(OnLetCoercionInvalidUseOfNull(expression, frame)),
            // a Date that is no day, as text (ValueConversions.TryMomentOf).
            { Error: VBRuntimeErrorId.InvalidProcedureCallOrArgument } => LetCoercionResult.Error(OnLetCoercionInvalidProcedureCallOrArgument(expression, frame)),
            { Error: not null } => throw new InvalidOperationException(
                $"A conversion raised {conversion.Error}, which no let-coercion reports."),
            { Value: { } value } => LetCoercionResult.Success(value),
            _ => throw new InvalidOperationException("A conversion neither succeeded nor failed."),
        };

    /// <summary>
    /// A helper method to get a <c>VBRuntimeErrorInfo</c> error metadata from derived types as needed.
    /// </summary>
    protected VBRuntimeErrorInfo OnLetCoercionObjectRequired(ExpressionNode expression, LetCoercionStackFrame frame) =>
        VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectRequired, expression.SourceLocation,
            _errorDetails.Record(Exceptions.LetCoercionRuntimeErrorExceptionObjectRequired, expression, [frame]));

    /// <summary>
    /// A helper method to get a <c>VBRuntimeErrorInfo</c> error metadata from derived types as needed.
    /// </summary>
    protected VBRuntimeErrorInfo OnLetCoercionOverflow(ExpressionNode expression, LetCoercionStackFrame frame) =>
        VBRuntimeErrorInfo.For(VBRuntimeErrorId.Overflow, expression.SourceLocation,
            _errorDetails.Record(Exceptions.LetCoercionRuntimeErrorExceptionOverflow_Verbose, expression, [frame]));

    /// <summary>
    /// A helper method to get a <c>VBRuntimeErrorInfo</c> error metadata from derived types as needed.
    /// </summary>
    protected VBRuntimeErrorInfo OnLetCoercionInvalidUseOfNull(ExpressionNode expression, LetCoercionStackFrame frame) =>
        VBRuntimeErrorInfo.For(VBRuntimeErrorId.InvalidUseOfNull, expression.SourceLocation,
            _errorDetails.Record(Exceptions.LetCoercionRuntimeErrorExceptionInvalidUseOfNull_Verbose, expression, [frame]));

    /// <summary>
    /// A helper method to get a <c>VBRuntimeErrorInfo</c> error metadata from derived types as needed.
    /// </summary>
    protected VBRuntimeErrorInfo OnLetCoercionInvalidProcedureCallOrArgument(ExpressionNode expression, LetCoercionStackFrame frame) =>
        VBRuntimeErrorInfo.For(VBRuntimeErrorId.InvalidProcedureCallOrArgument, expression.SourceLocation,
            _errorDetails.Record(Exceptions.LetCoercionRuntimeErrorExceptionInvalidProcedureCallOrArgument_Verbose, expression, [frame]));
}
