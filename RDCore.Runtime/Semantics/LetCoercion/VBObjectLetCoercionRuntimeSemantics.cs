using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics.Abstract;
using RDCore.SDK;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Meta;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics.Builders;
using RDCore.SDK.Semantics.Facts;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Semantics.LetCoercion;

/// <summary>
/// MS-VBAL 5.5.1.2.13 Let-coercion to and from <c>VBObjectValue</c>
/// </summary>
/// <remarks>
/// The coercion provider dispatches this strategy centrally whenever the SOURCE is an object
/// (<see cref="LetCoercionRuntimeSemanticsProvider.EvaluateLetCoercionSemantics"/>), not just when the
/// destination happens to be one too - MS-VBAL's "Any class -&gt; Any type" and "Nothing -&gt; Any type"
/// rules don't key off the destination at all.
/// </remarks>
public record class VBObjectLetCoercionRuntimeSemantics(
    ILetCoercionRuntimeSemanticsProvider LetCoercionProvider,
    IErrorDetailsRecorder ErrorDetails)
    : LetCoercionRuntimeSemantics<VBObjectType>(ErrorDetails)
{
    /// <summary>
    /// Says how an object was reached, where that decides its error (<see cref="IsReachedByItsClass"/>). Settable rather than a constructor parameter: the
    /// evaluator is built from providers like this one, so this strategy has to exist first.
    /// </summary>
    public RuntimeExpressionEvaluator? Expressions { get; set; }

    /// <summary>
    /// The session a default member is looked up against, and called in. Settable for the same construction-order reason as <see cref="Expressions"/>:
    /// a <see cref="VBObjectValue"/>'s own <c>TypeInfo</c> is always the generic <see cref="VBObjectType"/>, and a live object's actual class is only
    /// known by its <see cref="IObjectInstance.ClassModule"/>.
    /// </summary>
    public IRuntimeSession? Session { get; set; }

    // MS-VBAL 5.5.1.2.13: "Any class -> Any type" is the let-coercion of the object's simple data value, which keeps its own kind
    // (ObjectDefaultMember.SimpleDataValueOf). A Variant is given what the default member returns, read once: an object it returned is held by the Variant,
    // whether or not it has a value (observed in Excel). An object that a default member returned and that has no value raises its own error, and as a
    // condition it raises 13 (observed in Excel for an If). An analysis reads once too, and states the conversion of what each default member returned.
    private LetCoercionResult CoerceValueOf(
        IRuntimeSymbolResolver resolver, ExpressionNode expression, LetCoercionStackFrame frame, VBObjectValue reference)
    {
        if (Session is not { } session || !session.Symbols.TryGetInstance(reference.Value, out var instance)
            || session.Callables is null && ObjectDefaultMember.TryFind(instance.ClassModule, out _))
        {
            return LetCoercionResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.InternalError, expression.SourceLocation,
                Exceptions.VBRuntimeInternalError_LetCoercionStrategyWasNotApplicable));
        }

        var isToVariant = frame.DestinationTypeDesc.Target is VBVariantType;
        var read = isToVariant || Expressions?.Observation is not null
            ? ObjectDefaultMember.EnclosedValueOf(session, reference, out var member)
            : ObjectDefaultMember.SimpleDataValueOf(session, reference,
                returnedWithoutValue: frame.Site is ConversionSite.Condition ? VBRuntimeErrorId.TypeMismatch : null, out member);
        if (!read.IsSuccess)
        {
            return Failed(session, read, expression, frame, member);
        }

        if (isToVariant && HeldObject(read.Result!) is { } returned && !returned.IsNothing())
        {
            var held = new VBVariantValue(returned);
            return LetCoercionResult.Success(returned.IsIndeterminate ? held.AsIndeterminate() : held);
        }

        var coerced = LetCoercionProvider.EvaluateLetCoercionSemantics(resolver, expression, frame with { SourceValue = read.Result! });

        // a number no Date holds is an overflow, and a type mismatch when the number is a Variant's (LetCoercionRuntimeSemanticsProvider): as it is when the
        // object is reached late, which only the expression says. It is asked when it decides, and not for each value read.
        return coerced.ErrorInfo?.ErrorId == (int)VBRuntimeErrorId.Overflow && frame.DestinationTypeDesc.Target is VBDateType
            && read.Result is VBNumericTypedValue && !IsReachedByItsClass(session, expression)
                ? LetCoercionProvider.EvaluateLetCoercionSemantics(resolver, expression, frame with { SourceValue = new VBVariantValue(read.Result) })
                : coerced;
    }

    // the object a value is, or that a Variant holds.
    private static VBObjectValue? HeldObject(VBTypedValue value) => value switch
    {
        VBObjectValue reference => reference,
        VBVariantValue { TypedValue: var held } => HeldObject(held),
        _ => null,
    };

    // whether the expression that was let-coerced is declared as a class, in the statement that is running: a let-assignment is evaluated for an operator
    // of its own, whose right operand is what the code assigns. What is not known to be reached late is not, and an analysis does not ask.
    private bool IsReachedByItsClass(IRuntimeSession session, ExpressionNode expression)
    {
        if (Expressions is not { Observation: null } expressions
            || session.CallStack.Current is not CallStackFrame { Procedure: { } procedure } activation)
        {
            return true;
        }

        var source = expression is VBBinaryOperatorExpressionNode { Token: OperatorSymbolNames.BinaryAssignmentValueOp } assignment
            ? assignment.Right
            : expression;
        var context = new RuntimeEvaluationContext(procedure.Uri);
        if (activation.Body is { } body && activation.Pc >= 0 && activation.Pc < body.Items.Length)
        {
            context = ProcedureExecutor.ResolveContext(context, activation, body, body.Items[activation.Pc]);
        }

        return expressions.DeclaredTypeOf(session, source, context) is VBClassType;
    }

    // what reading the value raised: an error with no location of its own is the coercion's. A call that failed without an error had no answer, which a
    // coercion's result cannot carry as such: it is an internal error, which says whether the program was stopped while the member ran (an End or a Stop in it,
    // which ends the statement as the session's halt says) or the platform failed.
    private LetCoercionResult Failed(
        IRuntimeSession session, RuntimeSemanticsEvaluationResult read, ExpressionNode expression, LetCoercionStackFrame frame,
        VBReturningMemberSymbol? member)
        => LetCoercionResult.Error(read.ErrorInfo switch
        {
            null => VBRuntimeErrorInfo.For(VBRuntimeErrorId.InternalError, expression.SourceLocation, string.Format(
                session.Halt.Pending is null
                    ? Exceptions.VBRuntimeInternalError_LetCoercionDefaultMemberGaveNoError
                    : Exceptions.VBRuntimeInternalError_LetCoercionDefaultMemberStopped,
                member?.Name)),
            VBRuntimeErrorInfo { ErrorId: (int)VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, Location: var location } when location == default
                => OnLetCoercionObjectDoesntSupportThisPropertyOrMethod(expression, frame),
            VBRuntimeErrorInfo { Location: var location } error when location == default
                => VBRuntimeErrorInfo.For((VBRuntimeErrorId)error.ErrorId, expression.SourceLocation, error.Verbose),
            var raised => raised,
        });

    /// <summary>
    /// 💥 Creates and returns a new <see cref="RuntimeSemanticsEvaluationResult"/> with a <see cref="VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet"/> error.
    /// </summary>
    /// <param name="expression">The <em>binary arithmetic operator expression</em> whose <c>ResultSymbol</c> the error result will be attached to.</param>
    /// <param name="verbose">A detailed <c>Verbose</c> message about the error.</param>
    protected static LetCoercionResult OnLetCoercionObjectVariableNotSet(ExpressionNode expression, string verbose)
        => LetCoercionResult.Error(VBRuntimeErrorInfo.For(
            VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, expression.SourceLocation, verbose));

    private VBRuntimeErrorInfo OnLetCoercionObjectDoesntSupportThisPropertyOrMethod(ExpressionNode expression, LetCoercionStackFrame frame) =>
        VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, expression.SourceLocation,
            ErrorDetails.Record(Exceptions.LetCoercionRuntimeErrorExceptionObjectDoesntSupportThisPropertyOrMethod_Verbose, expression, [frame]));

    public override LetCoercionResult EvaluateLetCoercion(
        IRuntimeSymbolResolver resolver,
        ExpressionNode expression,
        LetCoercionStackFrame frame)
        => frame.SourceValue switch
        {
            // IMPLEMENTATION NOTE: moved before VBObjectValue because the inheritance hierarchy would make this case unreachable otherwise.
            VBNothingValue
                => OnLetCoercionObjectVariableNotSet(expression, Exceptions.LetCoercionRuntimeErrorExceptionObjectVariableNotSet),

            // an object variable that is Nothing holds a reference to no object rather than the Nothing literal's value, and is Nothing all the same:
            // "Nothing -> Any type: Runtime error 91". There is no instance to look its class up by.
            VBObjectValue reference when reference.IsNothing()
                => OnLetCoercionObjectVariableNotSet(expression, Exceptions.LetCoercionRuntimeErrorExceptionObjectVariableNotSet),

            VBObjectValue reference => CoerceValueOf(resolver, expression, frame, reference),

            _ => LetCoercionResult.Error(OnLetCoercionObjectRequired(expression, frame))
        };

    protected override ILetCoercionSemanticContextBuilder AnalyzeLetCoercionOperation(
        ILetCoercionSemanticContextBuilder builder,
        IRuntimeSymbolResolver resolver,
        ExpressionNode expression,
        LetCoercionStackFrame frame) => builder; // TODO
}
