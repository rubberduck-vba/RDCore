using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics.Operators;
using RDCore.SDK;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Meta;
using RDCore.SDK.Semantics;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Runtime.StdLib;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.Plans;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Semantics;

// MS-VBAL §5.6.9.3: an expression of Single, Double and Date operations of operands of declared types is computed in the x87's extended format, and
// rounded where its value is stored (ExtendedIntermediates; observed in Excel). An operation's plan, made of the declared types of its
// operands, says whether it is one: a plan that is not deferred, of such an effective type. Its value is a WideValue until something takes it - stored as
// the type of the expression by default, converted to its own type by what let-coerces it to a numeric one, compared at its precision by a comparison.
public sealed partial class RuntimeExpressionEvaluator
{
    // what the extended evaluation of a node gives: its value, or the error evaluating an operand raised.
    private readonly record struct WideResult(WideValue Value, RuntimeSemanticsEvaluationResult? Failed);

    /// <summary>
    /// Whether <paramref name="node"/> is an extended intermediate: an arithmetic operation of a <c>Single</c>, <c>Double</c> or <c>Date</c> effective type
    /// whose operands have declared types, a negation of one, parentheses around one, or <c>Abs</c>, <c>Int</c>, <c>Fix</c>, <c>CSng</c> or <c>CDbl</c> of
    /// one.
    /// </summary>
    /// <remarks>
    /// An analysis - an observation of the operations, or an evaluation that assumes the values of variables - evaluates each operation on its own, as
    /// the operator does (one at a time, each rounded twice): what it states is of each, and what it assumes is no value to compute with.
    /// </remarks>
    private bool IsWide(BoundNode node) => Observation is null && !AssumesVariables && WideTypeOf(node) is not null;

    // the type of an extended intermediate's expression; null for a node that is not one. CSng of one is a Single and CDbl a Double, as they are declared
    // (MS-VBAL §6.1.2.3.1.11, §6.1.2.3.1.5); Abs, Int and Fix, declared to return a Variant (§6.1.2.10.1.1, §6.1.2.3.1.18, §6.1.2.3.1.16), are of the type
    // of the number they are given in MS-VBA, which computes them on it (observed in Excel).
    private static VBType? WideTypeOf(BoundNode node) => node switch
    {
        BoundBinary binary => PlanOf(binary) is { IsDeferred: false } plan && ExtendedIntermediates.IsArithmetic(plan.Operator)
            && ExtendedIntermediates.IsFloating(plan.EffectiveType) ? plan.EffectiveType : null,
        BoundUnary { Plan: { Operator: Tokens.NegationOp } } unary => PlanOf(unary) is { IsDeferred: false } plan
            && ExtendedIntermediates.IsFloating(plan.EffectiveType) ? plan.EffectiveType : null,
        BoundUnary { Plan: null, Operation.Token: OperatorSymbolNames.UnaryArithmeticPrecedenceOp or OperatorSymbolNames.UnaryLetCoerceOp, Operand: var enclosed }
            => WideTypeOf(enclosed),
        BoundCall call when WideFunctionOf(call) is { } function && ExtendedIntermediates.Applies(function.Key) && WideTypeOf(function.Argument) is { } type
            => function.Key == ExtendedIntermediates.CSngFunction ? VBSingleType.TypeInfo
                : function.Key == ExtendedIntermediates.CDblFunction ? VBDoubleType.TypeInfo
                : type,
        _ => null,
    };

    // the plan of an operation, made again of the types of its extended operands where they are what deferred it: an operand that is Abs(x) of a Double is
    // a Double, which the plan made of the declared types took for the Variant Abs is declared to return.
    private static OperationPlan? PlanOf(BoundBinary binary)
    {
        if (binary.Plan is not { IsDeferred: true, Operands: [var declaredLeft, var declaredRight] } plan)
        {
            return binary.Plan;
        }

        var left = WideTypeOf(binary.Left) ?? declaredLeft;
        var right = WideTypeOf(binary.Right) ?? declaredRight;
        return ReferenceEquals(left, declaredLeft) && ReferenceEquals(right, declaredRight) || IsUntyped(left) || IsUntyped(right)
            ? plan
            : OperationPlanner.ForValues(plan.Operator, left, right);
    }

    private static OperationPlan? PlanOf(BoundUnary unary)
        => unary.Plan is { IsDeferred: true } plan && WideTypeOf(unary.Operand) is { } operand ? OperationPlanner.ForValue(plan.Operator, operand) : unary.Plan;

    // a declared type that says nothing of the value: what an operand of it holds decides the plan, when it is evaluated.
    private static bool IsUntyped(VBType type) => type is VBVariantType or VBObjectType;

    // a call of a member of the standard library of one argument, by the key its implementation is found by, and its argument.
    private static (string Key, BoundNode Argument)? WideFunctionOf(BoundCall call)
        => call is { BoundArguments: [{ Value: { } argument, Elements.IsDefaultOrEmpty: true }] }
            && call.Procedure.GetProperty(SymbolProperties.ExternalTarget) is { } key && StandardLibrary.IsLibraryMember(call.Procedure)
            ? (key, argument)
            : null;

    // what an argument that is an extended intermediate was evaluated to ahead of the call it is given to (ArgumentCalls.Know).
    private static bool TryKnownExtended(IRuntimeSession session, BoundNode node, out WideValue known)
    {
        known = default;
        return KnownOperands.AnyHeld && session.CallStack.Current is CallStackFrame { Known: { } operands } && operands.TryGetExtended(node.Expression, out known);
    }

    private WideResult EvaluateWide(IRuntimeSession session, BoundNode node, RuntimeEvaluationContext context)
    {
        // an argument evaluated ahead of the call it is given to (ArgumentCalls.Know) is not evaluated again.
        if (TryKnownExtended(session, node, out var known))
        {
            return new WideResult(known, null);
        }

        switch (node)
        {
            case BoundBinary binary when PlanOf(binary) is { } plan:
            {
                var (left, right) = EvaluateWideOperands(session, binary, plan, context);
                if (left.Failed is not null)
                {
                    return left;
                }

                return right.Failed is not null
                    ? right
                    : new WideResult(ExtendedIntermediates.Operate(plan.Operator, left.Value, right.Value, plan.EffectiveType!), null);
            }
            case BoundUnary { Plan: not null } unary when PlanOf(unary) is { } plan:
            {
                var operand = EvaluateWideOperand(session, unary.Operand, plan, context);
                return operand.Failed is not null ? operand : new WideResult(ExtendedIntermediates.Negate(operand.Value, plan.EffectiveType!), null);
            }
            case BoundUnary unary:
                return EvaluateWide(session, unary.Operand, context);
            case BoundCall call when WideFunctionOf(call) is { } function:
            {
                var argument = EvaluateWide(session, function.Argument, context);
                if (argument.Failed is not null)
                {
                    return argument;
                }

                return Intercepted(session, call, argument.Value) is { } decided
                    ? WidenedAnswer(session, call, decided)
                    : new WideResult(ExtendedIntermediates.Apply(function.Key, argument.Value)!.Value, null);
            }
            default:
                return new WideResult(default, RuntimeSemanticsEvaluationResult.InternalError());
        }
    }

    // the pipeline of the session's external calls, when an interceptor beside the platform's policy sees them; null when none does.
    private ExternalCallPipeline? InterceptedCalls
        => Bindings is RuntimeCallableBindingFactory { External: ExternalCallPipeline { HasOtherInterceptors: true } pipeline } ? pipeline : null;

    // what a call of a library function computed here, on an extended value, yields when an interceptor refuses or answers it, which is shown the argument as
    // the function would be given it, stored in a Variant; null when the function is computed. An argument whose own operations signalled an error
    // (X / 0) raises it before any call: no interceptor is asked, and the function computed of it raises that error.
    private RuntimeSemanticsEvaluationResult? Intercepted(IRuntimeSession session, BoundCall call, WideValue argument)
    {
        if (InterceptedCalls is not { } pipeline || call.Procedure is not VBTypeMemberSymbol function
            || ExtendedIntermediates.ErrorOf(argument.Pending) is not null
            || ExtendedIntermediates.Store(argument, out _) is not { } stored)
        {
            return null;
        }

        var given = new VBVariantValue(stored.Type.CreateValue(new ValueBindingHandle(stored.Box()))).RuntimeValue;
        return pipeline.Intercept(new ExternalCallRequest(function, [given], call.Expression.SourceLocation), session.Symbols.Resolver);
    }

    // the answer to a call that is an extended intermediate: let-coerced to the type of its expression, and an operand of that type from then on.
    private WideResult WidenedAnswer(IRuntimeSession session, BoundCall call, RuntimeSemanticsEvaluationResult decided)
    {
        if (!decided.IsSuccess)
        {
            return new WideResult(default, decided);
        }

        var type = WideTypeOf(call)!;
        var coerced = CoercedOperand(session, call, decided.Result!, type);
        return coerced.IsSuccess && ScalarPayload.TryOf(coerced.Result!.TypeInfo, coerced.Result.RuntimeValue, out var payload)
            ? new WideResult(ExtendedIntermediates.Widened(payload, type), null)
            : new WideResult(default, coerced.IsSuccess ? RuntimeSemanticsEvaluationResult.InternalError() : Unvalued(coerced));
    }

    // an operand of an extended operation: an extended intermediate itself, or a value of a declared type, let-coerced to the type the operation's operands
    // are - a String is a number (MS-VBAL §5.5.1.2.6), a Currency its ten-thousandths, exactly.
    private WideResult EvaluateWideOperand(IRuntimeSession session, BoundNode operand, OperationPlan plan, RuntimeEvaluationContext context)
    {
        if (IsWide(operand))
        {
            return EvaluateWide(session, operand, context);
        }

        var evaluated = EvaluateBoundNode(session, operand, context);
        if (!evaluated.IsSuccess)
        {
            return new WideResult(default, Unvalued(evaluated));
        }

        var value = evaluated.Result!;
        if (!ScalarPayload.TryOf(value.TypeInfo, value.RuntimeValue, out var payload))
        {
            var coerced = CoercedOperand(session, operand, value, plan.OperandDestination!);
            if (!coerced.IsSuccess || !ScalarPayload.TryOf(coerced.Result!.TypeInfo, coerced.Result.RuntimeValue, out payload))
            {
                return new WideResult(default, coerced.IsSuccess ? RuntimeSemanticsEvaluationResult.InternalError() : Unvalued(coerced));
            }
        }

        return new WideResult(ExtendedIntermediates.Widened(payload, plan.EffectiveType!), null);
    }

    private RuntimeSemanticsEvaluationResult CoercedOperand(IRuntimeSession session, BoundNode operand, VBTypedValue value, VBType destination)
    {
        if (TryConvertUnobserved(value, destination, out var planned))
        {
            return RuntimeSemanticsEvaluationResult.Success(planned);
        }

        var frame = new LetCoercionStackFrame(operand.Expression.Identity, InputIndex.CoercionSourceValue, value, new VBTypeDescValue(destination));
        var coerced = LetCoercionProvider!.EvaluateLetCoercionSemantics(session.Symbols.Resolver, operand.Expression, frame);
        return coerced.IsApplicable
            ? (coerced.IsSuccess ? RuntimeSemanticsEvaluationResult.Success(coerced.Result!) : RuntimeSemanticsEvaluationResult.Error(coerced.ErrorInfo!))
            : RuntimeSemanticsEvaluationResult.InternalError();
    }

    // an error raised on the way to a value is raised with no value: only the expression a variable is assigned carries what IEEE arithmetic made of it.
    private static RuntimeSemanticsEvaluationResult Unvalued(RuntimeSemanticsEvaluationResult failed)
        => failed is { IsError: true, Result: not null } ? RuntimeSemanticsEvaluationResult.Error(failed.ErrorInfo!) : failed;

    // a payload a wide value converted to, and the error converting it raised - which carries the payload, for a Single or a Double.
    private static RuntimeSemanticsEvaluationResult ResultOf(ScalarPayload? payload, VBRuntimeErrorId? error, BoundNode node)
    {
        var typed = payload is { } converted ? converted.Type.CreateValue(new ValueBindingHandle(converted.Box())) : null;
        if (error is not { } id)
        {
            return RuntimeSemanticsEvaluationResult.Success(typed!);
        }

        var verbose = id is VBRuntimeErrorId.DivisionByZero ? Exceptions.VBDivisionOp_DivisionByZero : Exceptions.VBRuntimeError_ArithmeticOverflow;
        return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(id, node.Expression.SourceLocation, verbose), typed);
    }

    // an extended intermediate taken by what does not let-coerce it to a numeric type: stored as the type of its expression.
    private RuntimeSemanticsEvaluationResult EvaluateStored(IRuntimeSession session, BoundNode node, RuntimeEvaluationContext context)
        => EvaluateStored(session, node, context, out _);

    // extended: the value before it is stored, when evaluating it did not fail.
    private RuntimeSemanticsEvaluationResult EvaluateStored(IRuntimeSession session, BoundNode node, RuntimeEvaluationContext context, out WideValue extended)
    {
        var wide = EvaluateWide(session, node, context);
        extended = wide.Value;
        return wide.Failed ?? ResultOf(ExtendedIntermediates.Store(wide.Value, out var error), error, node);
    }

    // an extended intermediate let-coerced to a numeric type - by an assignment, a parameter, an operator - converted to it from the extended value. One
    // that is let-coerced to any other is stored as the type of its expression, and coerced from that.
    private RuntimeSemanticsEvaluationResult EvaluateConverted(IRuntimeSession session, BoundNode node, VBType destination, RuntimeEvaluationContext context)
    {
        if (!ExtendedIntermediates.ConvertsDirectly(destination))
        {
            return EvaluateStored(session, node, context);
        }

        var wide = EvaluateWide(session, node, context);
        return wide.Failed ?? ResultOf(ExtendedIntermediates.Convert(wide.Value, destination, out var error), error, node);
    }

    /// <summary>
    /// Evaluates <paramref name="expression"/>, the value of a Let-assignment to <paramref name="target"/>: an extended intermediate is converted to the
    /// declared type of the target, or of the value parameter of a <c>Property Let</c> declared alone, once, from its 80 bits
    /// (<see cref="ExtendedIntermediates"/>). What raises an error in a <c>Single</c> or <c>Double</c> carries the value it rounds to.
    /// </summary>
    /// <param name="session">The session the value is evaluated in.</param>
    /// <param name="target">The target of the assignment.</param>
    /// <param name="expression">The value assigned.</param>
    /// <param name="context">The evaluation context of the assignment.</param>
    /// <param name="accessor">The call of an accessor the assignment is; <see langword="null"/> when it is none.</param>
    internal RuntimeSemanticsEvaluationResult EvaluateAssigned(IRuntimeSession session, ExpressionNode target, ExpressionNode expression,
        RuntimeEvaluationContext context, AccessorCall? accessor)
    {
        // a value evaluated ahead of the target (WithAccessorArgumentsFirst) is not evaluated again: the 80 bits kept of it are converted
        // (TryKnownExtended), and one known with none is what it was stored as.
        var node = BoundTreeOf(session, expression, context);
        return IsWide(node) && (TryKnownExtended(session, node, out _) || !(KnownOperands.AnyHeld && TryKnown(session, node, out _)))
            && LetTypeOf(session, target, context, accessor) is { } declared
                ? EvaluateConverted(session, node, declared, context)
                : EvaluateBoundNode(session, node, context);
    }

    // what a Let to the target converts its value to (MS-VBAL §5.4.3.8): the target's declared type - of a property with only a Property Let, which is
    // declared none, the type of the Let's value parameter.
    private VBType? LetTypeOf(IRuntimeSession session, ExpressionNode target, RuntimeEvaluationContext context, AccessorCall? accessor)
        => DeclaredTypeOf(session, target, context) is { } declared and not VBVoidType ? declared
            : accessor is not null ? ValueTypeOf(accessor)
            : LetValueTypeOf(session, target, context);

    // the type of the value parameter of the Property Let a target names, by its name or its module; null for a target that names none.
    private VBType? LetValueTypeOf(IRuntimeSession session, ExpressionNode target, RuntimeEvaluationContext context)
    {
        var named = target switch
        {
            SimpleNameExpressionNode name => session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope).Symbol,
            MemberAccessExpressionNode access => ResolveNamespaceQualified(session, context, access),
            _ => null,
        };

        return named is VBPropertyLetMemberSymbol { Parameters: [.., var value] } ? value.ResolvedType : null;
    }

    // the member a use of `owner.name` calls, or the variable it is, of the class the object is declared as; null when it is declared as no class. The
    // object is typed in the scope the access is written in (DeclaredTypeOf), which types Me: DeclaredTypeOfOwner does not.
    internal VBTypeMemberSymbol? MemberOfTheObject(IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode access, PropertyUse use)
        => ClassOf(session, context, ReachedThrough(access, context)) is { } declared
            ? MemberOf(session, context, declared, access.Member.IdentifierName, use)
            : null;

    // the member of a class a use of the name calls, or the one it is made through (MS-VBAL §5.4.3.8, §5.4.3.9).
    internal static VBTypeMemberSymbol? MemberOf(
        IRuntimeSession session, RuntimeEvaluationContext context, VBClassModuleSymbol declared, string name, PropertyUse use)
        => PropertyBinding.Bind(InterfaceSeenFrom(session, context, declared)
            .Where(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)), use);

    // the class an expression is declared as, as its declaration is now; null when it is declared as anything else.
    internal VBClassModuleSymbol? ClassOf(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? expression)
        => expression is not null && DeclaredTypeOf(session, expression, context) is VBClassType { Symbol: var snapshot }
            ? VBProjectSymbol.ResolveClass(session.Symbols.Resolver, snapshot) ?? snapshot
            : null;

    /// <summary>
    /// Evaluates <paramref name="expression"/>, let-coerced to <paramref name="destination"/> where it is taken - an argument of a parameter of that type,
    /// the bound of a <c>For</c> loop: an extended intermediate is converted to it from its 80 bits, and an error raised is raised with no value.
    /// </summary>
    internal RuntimeSemanticsEvaluationResult EvaluateLetCoercedTo(IRuntimeSession session, ExpressionNode expression, VBType destination, RuntimeEvaluationContext context)
        => EvaluateLetCoercedTo(session, BoundTreeOf(session, expression, context), destination, context);

    private RuntimeSemanticsEvaluationResult EvaluateLetCoercedTo(IRuntimeSession session, BoundNode node, VBType destination, RuntimeEvaluationContext context)
        => IsWide(node) ? Unvalued(EvaluateConverted(session, node, destination, context)) : EvaluateBoundNode(session, node, context);

    // an operation of another effective type, or a comparison, an operand of which is an extended intermediate: a comparison of a floating-point effective
    // type compares the extended values at its precision; any other operation is given each operand let-coerced to the type it coerces them to.
    private RuntimeSemanticsEvaluationResult EvaluateWithWideOperand(IRuntimeSession session, BoundBinary binary, OperationPlan plan, RuntimeEvaluationContext context)
    {
        if (ExtendedIntermediates.IsComparison(plan.Operator) && ExtendedIntermediates.IsFloating(plan.EffectiveType))
        {
            var (left, right) = EvaluateWideOperands(session, binary, plan, context);
            if ((left.Failed ?? right.Failed) is { } failed)
            {
                return failed;
            }

            var compared = ExtendedIntermediates.Compare(plan.Operator, left.Value, right.Value, plan.EffectiveType!, out var error);
            return ResultOf(compared is { } isTrue ? ScalarPayload.OfBoolean(isTrue) : null, error, binary);
        }

        var last = ReadsLeftLast(binary);
        var firstResult = EvaluateOperandOf(session, last ? binary.Right : binary.Left, plan.OperandDestination, context);
        if (!firstResult.IsSuccess)
        {
            return firstResult;
        }

        var secondResult = EvaluateOperandOf(session, last ? binary.Left : binary.Right, plan.OperandDestination, context);
        var (leftResult, rightResult) = last ? (secondResult, firstResult) : (firstResult, secondResult);
        return secondResult.IsSuccess
            ? OperatorProvider.EvaluateBinaryOperator(session, binary.Operation, leftResult.Result!, rightResult.Result!)
            : secondResult;
    }

    // the operands of an extended operation or comparison, each evaluated as an extended value: the left one last when ReadsLeftLast says so. When the one
    // evaluated first raises an error, the other is not evaluated, and both are that error.
    private (WideResult Left, WideResult Right) EvaluateWideOperands(IRuntimeSession session, BoundBinary binary, OperationPlan plan, RuntimeEvaluationContext context)
    {
        var last = ReadsLeftLast(binary);
        var first = EvaluateWideOperand(session, last ? binary.Right : binary.Left, plan, context);
        if (first.Failed is not null)
        {
            return (first, first);
        }

        var second = EvaluateWideOperand(session, last ? binary.Left : binary.Right, plan, context);
        return last ? (second, first) : (first, second);
    }

    // an operand of an operation that is not itself an extended one: an extended intermediate is converted to the type the operation coerces its operands
    // to, when that is a numeric one (MS-VBA: (2.5 + 2^-60) \ 1 is 3, (s + 1) ^ 1 is 16777217, observed in Excel), and stored as its own type otherwise.
    private RuntimeSemanticsEvaluationResult EvaluateOperandOf(IRuntimeSession session, BoundNode operand, VBType? destination, RuntimeEvaluationContext context)
        => !IsWide(operand) ? EvaluateBoundNode(session, operand, context)
            : destination is not null ? Unvalued(EvaluateConverted(session, operand, destination, context))
            : Unvalued(EvaluateStored(session, operand, context));

    // a call of CByte, CInt, CLng, CLngLng, CCur or CBool of an extended intermediate, which converts it from its 80 bits (observed in Excel), or of Sgn, which
    // gives its sign; null for any other call.
    private RuntimeSemanticsEvaluationResult? EvaluateWideConversion(IRuntimeSession session, BoundCall call, RuntimeEvaluationContext context)
    {
        if (WideFunctionOf(call) is not { } function || !IsWide(function.Argument))
        {
            return null;
        }

        var type = ExtendedIntermediates.ConversionOf(function.Key);
        if (type is null && function.Key != ExtendedIntermediates.SgnFunction)
        {
            return null;
        }

        var argument = EvaluateWide(session, function.Argument, context);
        if ((argument.Failed ?? Intercepted(session, call, argument.Value)) is { } decided)
        {
            return Unvalued(decided);
        }

        return type is not null
            ? Unvalued(ResultOf(ExtendedIntermediates.Convert(argument.Value, type, out var overflow), overflow, function.Argument))
            : ResultOf(ExtendedIntermediates.SignOf(argument.Value, out var error), error, call);
    }
}
