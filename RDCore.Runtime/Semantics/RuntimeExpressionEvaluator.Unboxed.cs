using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics.Operators;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.Plans;

namespace RDCore.Runtime.Semantics;

// Expressions of numeric scalar variables evaluated on payloads (ScalarPayload), with no value made of what they evaluate to. A node the
// payload evaluation does not do - or one that would raise an error - declines it, and the boxed evaluation evaluates the expression as it always has: the
// nodes it does are literals, variables and operators, which can be evaluated again with no other effect, so the error the boxed evaluation raises is the
// one the expression raises.
public sealed partial class RuntimeExpressionEvaluator
{
    /// <summary>
    /// Let-assigns <paramref name="value"/> to <paramref name="target"/> on payloads, when the target is a variable that holds a payload and the value is an
    /// expression evaluated on them.
    /// </summary>
    /// <returns><see langword="false"/> when the assignment is not done here, and is to be done the way it always is.</returns>
    internal bool TryAssignUnboxed(IRuntimeSession session, ExpressionNode target, ExpressionNode value, RuntimeEvaluationContext context)
    {
        if (!UnboxedEvaluation.IsEnabled || Observation is not null || AssumesVariables || target is not (SimpleNameExpressionNode or IndexExpressionNode))
        {
            return false;
        }

        // MS-VBAL §5.3.1: the name of a function in its own body is its function result variable, which holds a payload of its scalar type.
        var bound = BoundTreeOf(session, target, context);
        if (bound is BoundName { Symbol: var function } && ResultFrameOf(session, function, context) is { } frame)
        {
            if (!TryEvaluatePayloadAs(session, BoundTreeOf(session, value, context), ((ITypedSymbol)function).ResolvedType, out var assigned))
            {
                return false;
            }

            frame.AssignResult(assigned);
            return true;
        }

        // an element of an array of a scalar type, written in the bytes it is held in.
        if (bound is BoundIndex index)
        {
            return ElementOf(session, index, out var flat) is { } array
                && TryEvaluatePayloadAs(session, BoundTreeOf(session, value, context), ScalarPayload.ElementTypeOf(array)!, out var written)
                && written.TryWriteElement(array, flat);
        }

        if (bound is not BoundVariable variable)
        {
            return false;
        }

        // MS-VBAL §5.6.9.3: a Single, Double or Date expression is converted to the type of a scalar variable from the extended format it is computed in,
        // and stored as its own type in a Variant (ExtendedIntermediates).
        var (cell, referenced) = BindingOf(session, variable);
        if (referenced is null && cell is ScalarCell scalar)
        {
            return TryEvaluatePayloadAs(session, BoundTreeOf(session, value, context), scalar.Type, out var converted) && TryWritePayload(cell, converted);
        }

        if (referenced is null && cell is VariantCell)
        {
            return TryEvaluatePayload(session, BoundTreeOf(session, value, context), out var payload) && TryWritePayload(cell, payload);
        }

        // a String variable - not a fixed-length one, which pads or truncates what it is assigned - is assigned the text as it is.
        if (referenced is null && cell is ValueBindingHandle text && variable.Variable is ITypedSymbol { ResolvedType: VBStringType and not VBFixedStringType })
        {
            if (!TryEvaluateText(session, BoundTreeOf(session, value, context), out var assigned))
            {
                return false;
            }

            text.Store(assigned, isKnown: true);
            return true;
        }

        return false;
    }

    // MS-VBAL §5.6.9.4, §5.6.5: an expression of Strings evaluated to the runtime value of the String it is, with no value made of it: a String
    // literal, a String variable, parentheses, and two of them joined by & (or by +, of two Strings). A String that ends with a lone byte is the boxed
    // evaluation's, which joins it byte by byte.
    private bool TryEvaluateText(IRuntimeSession session, BoundNode node, out VBRuntimeValue<string> text)
    {
        text = default;
        // a String compiled code evaluated before a call (TryKnownObject) is what Evaluate gives: it is not read here again.
        if (KnownOperands.AnyHeld && TryKnownObject(session, node, out _))
        {
            return false;
        }

        switch (node)
        {
            case BoundLiteral { Literal.StaticValue: VBStringValue { RuntimeValue: VBRuntimeValue<string> literal } }:
                text = literal;
                return true;
            case BoundVariable variable:
                if (BindingOf(session, variable) is (IKnowledgeBinding { IsKnown: true, Value: VBRuntimeValue<string> held }, null))
                {
                    text = held;
                    return true;
                }

                return false;
            case BoundUnary { Operation.Token: SDK.Model.Symbols.Operators.OperatorSymbolNames.UnaryArithmeticPrecedenceOp
                or SDK.Model.Symbols.Operators.OperatorSymbolNames.UnaryLetCoerceOp, Operand: var enclosed }:
                return TryEvaluateText(session, enclosed, out text);
            case BoundBinary { Plan: { IsDeferred: false, EffectiveType: VBStringType } plan, Left: var left, Right: var right }
                when plan.Operator is Tokens.ConcatOp or Tokens.AdditionOp:
                if (!TryEvaluateText(session, left, out var lhs) || !TryEvaluateText(session, right, out var rhs))
                {
                    return false;
                }

                // vbNullString joins as the zero-length string it reads as: what is joined is never vbNullString (VBStringValue.Concat).
                text = new VBRuntimeValue<string>(string.Concat(lhs.Value, rhs.Value));
                return true;
            default:
                return false;
        }
    }

    // MS-VBAL §5.6.9.5: two Strings compared under the comparison mode of the module, as the boxed relational operators compare them
    // (StringComparisonRules), to a Boolean.
    private bool TryCompareText(IRuntimeSession session, OperationPlan plan, BoundNode left, BoundNode right, out ScalarPayload result)
    {
        result = default;
        if (!TryEvaluateText(session, left, out var lhs) || !TryEvaluateText(session, right, out var rhs))
        {
            return false;
        }

        var order = session.CurrentStringComparison().Compare(lhs.Value.AsSpan(), rhs.Value.AsSpan());
        bool? isTrue = plan.Operator switch
        {
            Tokens.CompareEqualOp => order == 0,
            Tokens.CompareNotEqualOp => order != 0,
            Tokens.CompareLessThanOp => order < 0,
            Tokens.CompareLessThanOrEqualOp => order <= 0,
            Tokens.CompareGreaterThanOp => order > 0,
            Tokens.CompareGreaterThanOrEqualOp => order >= 0,
            _ => null,
        };

        result = isTrue is { } value ? ScalarPayload.OfBoolean(value) : default;
        return isTrue is not null;
    }

    // a payload written to a cell that holds one: let-coerced exactly to the type of a scalar variable, and as it is to a Variant, which takes the value's
    // type (MS-VBAL §5.5.1.2.12).
    private static bool TryWritePayload(IBindingHandle cell, ScalarPayload payload)
    {
        switch (cell)
        {
            case ScalarCell scalar when TryConvertPayload(payload, scalar.Type, out var converted):
                scalar.Write(converted);
                return true;
            case VariantCell { HoldsNoObject: true } variant:
                variant.Write(payload);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Let-assigns <paramref name="value"/>, already evaluated, to <paramref name="target"/> on payloads, when the target is a variable that holds a payload
    /// and the value is a scalar that converts to its type exactly: what a call returned - or a Variant that holds one, whose value is
    /// what is let-assigned (MS-VBAL §5.5.1.2.12), and a String assigned to a String variable as it is.
    /// </summary>
    /// <returns><see langword="false"/> when the assignment is not done here, and is to be done the way it always is.</returns>
    internal bool TryAssignValueUnboxed(IRuntimeSession session, ExpressionNode target, VBTypedValue value, RuntimeEvaluationContext context)
    {
        if (value is VBVariantValue { IsIndeterminate: false, TypedValue: { } held } && (ScalarPayload.IsScalar(held.TypeInfo) || held is VBStringValue))
        {
            value = held;
        }

        if (!UnboxedEvaluation.IsEnabled || Observation is not null || AssumesVariables
            || value is not { IsIndeterminate: false, Handle: ValueBindingHandle boxed }
            || BoundVariableOf(session, target, context) is not { } variable)
        {
            return false;
        }

        // a String variable - not a fixed-length one, which pads or truncates what it is assigned - holds the String it is assigned.
        if (value is VBStringValue && boxed.Value is VBRuntimeValue<string> assigned)
        {
            if (BindingOf(session, variable) is (ValueBindingHandle text, null) && variable.Variable is ITypedSymbol { ResolvedType: VBStringType and not VBFixedStringType })
            {
                text.Store(assigned, isKnown: true);
                return true;
            }

            return false;
        }

        return ScalarPayload.IsScalar(value.TypeInfo) && ScalarPayload.TryOf(value.TypeInfo, boxed.Value, out var payload)
            && BindingOf(session, variable) is (ScalarCell or VariantCell, null) and var (cell, _) && TryWritePayload(cell, payload);
    }

    // a known value of a scalar type, or a String, let-assigned to a Variant (MS-VBAL §5.5.1.2.12): the Variant holds the very value, which nothing can change -
    // with no let-coercion made of it. Of a Variant, it is the value the Variant holds (whose type a VBVariantValue says is its own). An object, an
    // array, a record and what is not known are let-coerced as they always are.
    private bool TryHoldInVariant(VBTypedValue value, out IRuntimeValue held)
    {
        held = null!;
        if (value is VBVariantValue { IsIndeterminate: false, TypedValue: { } inner })
        {
            value = inner;
        }

        if (!UnboxedEvaluation.IsEnabled || Observation is not null || AssumesVariables || value is VBVariantValue || value.IsIndeterminate
            || !(value is VBStringValue { RuntimeValue: VBRuntimeValue<string> }
                || ScalarPayload.IsScalar(value.TypeInfo) && ScalarPayload.TryOf(value.TypeInfo, value.RuntimeValue, out _)))
        {
            return false;
        }

        held = VariantCell.Holding(value.TypeInfo, value.RuntimeValue);
        return true;
    }

    // the activation whose function result variable a name in the body of a function is (LetAssignmentEvaluator.Assign has the same test): a function of a
    // scalar type, whose body this is.
    private static CallStackFrame? ResultFrameOf(IRuntimeSession session, Symbol symbol, RuntimeEvaluationContext context)
        => symbol is ITypedSymbol { ResolvedType: var type } && ScalarPayload.IsScalar(type) && IsResultVariable(symbol, context)
            && session.CallStack.Current is CallStackFrame frame
                ? frame
                : null;

    // whether a name is the function result variable of the function, or of the Property Get, whose body it is in (MS-VBAL §5.3.1).
    private static bool IsResultVariable(Symbol symbol, RuntimeEvaluationContext context)
        => symbol is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol
            && (ReferenceEquals(symbol.Uri, context.Scope) || symbol.Uri.AbsoluteUri == context.Scope.AbsoluteUri);

    /// <summary>
    /// Steps a For loop whose counter holds a payload (MS-VBAL §5.4.2.3): the counter is given its value plus the step, and compared with the end - in
    /// the counter's type, which the end and the step are of.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="state">The loop.</param>
    /// <param name="context">Where the counter is resolved.</param>
    /// <param name="isOutOfRange">Whether the counter is past the end, and the loop ends.</param>
    /// <returns><see langword="false"/> when the loop is not stepped here - the sum would raise an error, or a value is not a payload - and is to be stepped the way it always is.</returns>
    internal bool TryStepForUnboxed(IRuntimeSession session, ForLoopState state, RuntimeEvaluationContext context, out bool isOutOfRange)
    {
        isOutOfRange = false;
        if (!UnboxedEvaluation.IsEnabled || Observation is not null || AssumesVariables
            || state.RuntimeState is not ForLoopPayloads loop || loop.IsDeclined
            || !(loop.IsReady && ReferenceEquals(loop.Scopes, session.Symbols.Scopes)) && !TryPrepareFor(session, state, context, loop))
        {
            return false;
        }

        switch (BindingOf(session, loop.Counter!))
        {
            // counter + step of a Single, Double or Date counter is computed in the extended format, and stored (MS-VBAL §5.6.9.3).
            case (ScalarCell cell, null) when cell.TryRead(out var value) && ReferenceEquals(cell.Type, loop.Step.Type)
                && (ExtendedIntermediates.IsFloating(cell.Type)
                    ? TryStored(ExtendedIntermediates.Operate(Tokens.AdditionOp, ExtendedIntermediates.Widened(value, cell.Type),
                        ExtendedIntermediates.Widened(loop.Step, cell.Type), cell.Type), cell.Type, out var sum)
                    : TryOperate(Tokens.AdditionOp, cell.Type, value, loop.Step, out sum)):
                cell.Write(sum);
                isOutOfRange = sum.IsIntegral
                    ? state.CountsDown ? sum.Integral < loop.End.Integral : sum.Integral > loop.End.Integral
                    : state.CountsDown ? sum.Floating < loop.End.Floating : sum.Floating > loop.End.Floating;
                return true;
            case (VariantCell variant, null):
                return TryStepVariantFor(variant, loop, state.CountsDown, out isOutOfRange);
            default:
                return false;
        }
    }

    // what every Next of the loop steps with, worked out by the first (S1): the counter as it is bound, and the step and the end as payloads - of the type
    // the loop counts in, which neither changes while the loop runs. A loop whose step or end is no payload is never stepped here.
    private bool TryPrepareFor(IRuntimeSession session, ForLoopState state, RuntimeEvaluationContext context, ForLoopPayloads loop)
    {
        if (state.Step.IsIndeterminate || state.End.IsIndeterminate
            || !ScalarPayload.IsScalar(state.Step.TypeInfo) || !ScalarPayload.IsScalar(state.End.TypeInfo)
            || !ScalarPayload.TryOf(state.Step.TypeInfo, state.Step.RuntimeValue, out loop.Step)
            || !ScalarPayload.TryOf(state.End.TypeInfo, state.End.RuntimeValue, out loop.End)
            || BoundVariableOf(session, state.ControlExpression, context) is not { } counter)
        {
            loop.IsDeclined = true;
            return false;
        }

        (loop.Counter, loop.Scopes, loop.IsReady) = (counter, session.Symbols.Scopes, true);
        return true;
    }

    /// <summary>
    /// The step and the end of a loop of a Variant counter held in <paramref name="cell"/>, converted to <paramref name="counterType"/>, when every Next
    /// of it that finds the counter holding a value of that type is stepped on payloads (<see cref="TryStepForUnboxed"/>) with these plans: counter + step
    /// done in the counter's type, and its comparison with the end too (compiled code's speculation of the counter's subtype).
    /// </summary>
    /// <param name="session">The session the loop runs in.</param>
    /// <param name="state">The state the loop's <c>For</c> statement gave the frame.</param>
    /// <param name="context">The context the loop's expressions are evaluated in.</param>
    /// <param name="cell">The cell of the counter.</param>
    /// <param name="counterType">The type compiled code speculates the counter holds.</param>
    /// <param name="step">The step, converted to <paramref name="counterType"/>.</param>
    /// <param name="end">The end, converted to <paramref name="counterType"/>.</param>
    /// <returns><see langword="false"/> when the loop is not stepped on payloads, or not in that type: each Next is then stepped as any is.</returns>
    internal bool TryVariantForBounds(IRuntimeSession session, ForLoopState state, RuntimeEvaluationContext context, VariantCell cell, VBType counterType,
        out ScalarPayload step, out ScalarPayload end)
    {
        step = end = default;
        if (!UnboxedEvaluation.IsEnabled || Observation is not null || AssumesVariables
            || state.RuntimeState is not ForLoopPayloads loop || loop.IsDeclined
            || !(loop.IsReady && ReferenceEquals(loop.Scopes, session.Symbols.Scopes)) && !TryPrepareFor(session, state, context, loop)
            || BindingOf(session, loop.Counter!) is not (VariantCell counter, null) || !ReferenceEquals(counter, cell))
        {
            return false;
        }

        var sum = OperationPlanner.ForValues(Tokens.AdditionOp, counterType, loop.Step.Type);
        if (sum.OperandDestination is not { } destination || !destination.Equals(counterType) || sum.EffectiveType is not { } summed || !summed.Equals(counterType))
        {
            return false;
        }

        var comparison = OperationPlanner.ForValues(state.CountsDown ? Tokens.CompareLessThanOp : Tokens.CompareGreaterThanOp, summed, loop.End.Type);
        return comparison.OperandDestination is { } compared && compared.Equals(counterType)
            && TryConvertPayload(loop.Step, counterType, out step) && TryConvertPayload(loop.End, counterType, out end);
    }

    // a Variant counter, which the loop gave a value of the type it counts in (ForLoopEvaluator.Operands): counter + step and the comparison with
    // the end are Variant operations, planned for what the counter holds - a sum that overflows declines, and the boxed loop widens the counter as MS-VBA
    // does. The plans are made again only when the counter's subtype changes.
    private static bool TryStepVariantFor(VariantCell cell, ForLoopPayloads loop, bool countsDown, out bool isOutOfRange)
    {
        isOutOfRange = false;
        if (!cell.HoldsNoObject || !cell.TryRead(out var value))
        {
            return false;
        }

        if (!ReferenceEquals(loop.PlannedFor, value.Type))
        {
            loop.Sum = OperationPlanner.ForValues(Tokens.AdditionOp, value.Type, loop.Step.Type);
            loop.Comparison = loop.Sum.EffectiveType is { } summed
                ? OperationPlanner.ForValues(countsDown ? Tokens.CompareLessThanOp : Tokens.CompareGreaterThanOp, summed, loop.End.Type)
                : null;
            loop.PlannedFor = value.Type;
        }

        if (loop.Comparison is null || !TryOperateBinary(loop.Sum!, value, loop.Step, out var sum) || !TryOperateBinary(loop.Comparison, sum, loop.End, out var past))
        {
            return false;
        }

        cell.Write(sum);
        isOutOfRange = past.IsTrue;
        return true;
    }

    private bool TryEvaluatePayload(IRuntimeSession session, BoundNode node, out ScalarPayload payload)
    {
        if (KnownOperands.AnyHeld && TryKnown(session, node, out payload))
        {
            return true;
        }

        payload = default;
        switch (node)
        {
            // MS-VBAL §5.6.9.3: a Single, Double or Date operation of operands of declared types is computed in the extended format and stored as its type
            // (ExtendedIntermediates); an operand of an operation that is not one is converted to the type the operation coerces it to. One that raises an
            // error declines.
            case BoundBinary or BoundUnary when IsWide(node):
                return (TryKnownExtended(session, node, out var wide) || TryEvaluateWide(session, node, out wide)) && TryStored(wide, wide.Type, out payload);
            case BoundBinary binary when PlanOf(binary) is { IsDeferred: false } plan && (IsWide(binary.Left) || IsWide(binary.Right)):
                return TryOperateWithWide(session, binary, plan, out payload);
            case BoundUnary { Plan: not null } unary when PlanOf(unary) is { IsDeferred: false, OperandDestination: { } destination } plan && IsWide(unary.Operand):
                return TryEvaluatePayloadAs(session, unary.Operand, destination, out var converted)
                    && TryOperateUnary(plan, converted, unary.NegatesAConstantExpression, out payload);
            case BoundLiteral literal:
                return ScalarPayload.TryOf(literal.Literal.StaticValue.TypeInfo, literal.Literal.StaticValue.RuntimeValue, out payload);
            case BoundVariable variable:
                return BindingOf(session, variable) switch
                {
                    (ScalarCell cell, null) => cell.TryRead(out payload),
                    // a Variant's payload is of its subtype.
                    (VariantCell cell, null) => cell.TryRead(out payload),
                    _ => false,
                };
            // a constant - a Const, a member of an enumeration - bare or qualified, folded once: the same value wherever it is read.
            case BoundName { Symbol: var symbol } when IsConstant(symbol):
                return TryReadConstant(session, node, symbol, out payload);
            case BoundQualifiedName { Member: var member } when IsConstant(member):
                return TryReadConstant(session, node, member, out payload);
            // MS-VBAL §5.6.6: what is in parentheses is a value - of a payload, the payload, whether the parentheses group an operand (the precedence
            // operator) or coerce what they enclose (the let-coercion operator, which converts nothing of a scalar).
            case BoundUnary { Operation.Token: SDK.Model.Symbols.Operators.OperatorSymbolNames.UnaryArithmeticPrecedenceOp
                or SDK.Model.Symbols.Operators.OperatorSymbolNames.UnaryLetCoerceOp, Operand: var enclosed }:
                return TryEvaluatePayload(session, enclosed, out payload);
            case BoundUnary { Plan: { } plan, Operand: var operand } unary when plan.Operator is Tokens.NegationOp or Tokens.LogicalNotOp:
                return TryEvaluatePayload(session, operand, out var value)
                    && TryOperateUnary(PlanFor(plan, value), value, unary.NegatesAConstantExpression, out payload);
            // two Strings compared.
            case BoundBinary { Plan: { IsDeferred: false, EffectiveType: VBStringType } plan, Left: var left, Right: var right }:
                return TryCompareText(session, plan, left, right, out payload);
            case BoundBinary { Plan: { } plan, Left: var left, Right: var right }:
                return TryEvaluatePayload(session, left, out var lhs) && TryEvaluatePayload(session, right, out var rhs)
                    && TryOperateBinary(PlanFor(plan, lhs, rhs), lhs, rhs, out payload);
            // an element of an array of a scalar type, read in the bytes it is held in.
            case BoundIndex index:
                return ElementOf(session, index, out var flat) is { } array && ScalarPayload.TryOfElement(array, flat, out payload);
            default:
                return false;
        }
    }

    // an extended intermediate on payloads (ExtendedIntermediates): operations and negations of them, in parentheses or not. Abs and the other functions
    // computed on one are calls, which are the boxed evaluation's.
    private bool TryEvaluateWide(IRuntimeSession session, BoundNode node, out WideValue value)
    {
        value = default;
        switch (node)
        {
            case BoundBinary binary when PlanOf(binary) is { } plan:
                if (!TryEvaluateWideOperand(session, binary.Left, plan, out var left) || !TryEvaluateWideOperand(session, binary.Right, plan, out var right))
                {
                    return false;
                }

                value = ExtendedIntermediates.Operate(plan.Operator, left, right, plan.EffectiveType!);
                return true;
            case BoundUnary { Plan: not null } unary when PlanOf(unary) is { } plan:
                if (!TryEvaluateWideOperand(session, unary.Operand, plan, out var operand))
                {
                    return false;
                }

                value = ExtendedIntermediates.Negate(operand, plan.EffectiveType!);
                return true;
            case BoundUnary { Plan: null } unary:
                return TryEvaluateWide(session, unary.Operand, out value);
            default:
                return false;
        }
    }

    private bool TryEvaluateWideOperand(IRuntimeSession session, BoundNode operand, OperationPlan plan, out WideValue value)
    {
        if (IsWide(operand))
        {
            return TryEvaluateWide(session, operand, out value);
        }

        value = default;
        if (!TryEvaluatePayload(session, operand, out var payload))
        {
            return false;
        }

        value = ExtendedIntermediates.Widened(payload, plan.EffectiveType!);
        return true;
    }

    // an extended value converted to destination - or stored, when that is its own type - when the conversion raises no error.
    private static bool TryStored(WideValue value, VBType destination, out ScalarPayload payload)
    {
        payload = default;
        if (ExtendedIntermediates.Convert(value, destination, out var error) is not { } converted || error is not null)
        {
            return false;
        }

        payload = converted;
        return true;
    }

    // a node evaluated on payloads and let-coerced to destination: an extended intermediate converted to it from its 80 bits, when that is a numeric type,
    // and anything else coerced from its payload.
    private bool TryEvaluatePayloadAs(IRuntimeSession session, BoundNode node, VBType destination, out ScalarPayload payload)
    {
        if (IsWide(node) && ExtendedIntermediates.ConvertsDirectly(destination))
        {
            payload = default;
            return TryEvaluateWide(session, node, out var wide) && TryStored(wide, destination, out payload);
        }

        payload = default;
        return TryEvaluatePayload(session, node, out var evaluated) && TryConvertPayload(evaluated, destination, out payload);
    }

    // an operation an operand of which is an extended intermediate (EvaluateWithWideOperand): a comparison of a floating-point effective type compares the
    // extended values at its precision; any other operation is given each operand let-coerced to the type it coerces them to.
    private bool TryOperateWithWide(IRuntimeSession session, BoundBinary binary, OperationPlan plan, out ScalarPayload payload)
    {
        payload = default;
        if (ExtendedIntermediates.IsComparison(plan.Operator) && ExtendedIntermediates.IsFloating(plan.EffectiveType))
        {
            if (!TryEvaluateWideOperand(session, binary.Left, plan, out var left) || !TryEvaluateWideOperand(session, binary.Right, plan, out var right)
                || ExtendedIntermediates.Compare(plan.Operator, left, right, plan.EffectiveType!, out _) is not { } isTrue)
            {
                return false;
            }

            payload = ScalarPayload.OfBoolean(isTrue);
            return true;
        }

        if (plan.OperandDestination is not { } destination)
        {
            return false;
        }

        return TryEvaluatePayloadAs(session, binary.Left, destination, out var lhs) && TryEvaluatePayloadAs(session, binary.Right, destination, out var rhs)
            && TryOperateBinary(plan, lhs, rhs, out payload);
    }

    /// <summary>Whether <paramref name="symbol"/> is a constant: a <c>Const</c>, a member of an enumeration.</summary>
    internal static bool IsConstant(Symbol symbol) => symbol is VBConstantMemberSymbol or VBLocalConstantSymbol or VBEnumConstMemberSymbol;

    /// <summary>
    /// The value of a constant named at <paramref name="node"/>, folded, when it is of a scalar type: what compiled code reads it as.
    /// </summary>
    internal bool TryFoldConstant(IRuntimeSession session, BoundNode node, Symbol constant, out ScalarPayload payload)
        => TryReadConstant(session, node, constant, out payload);

    /// <summary>
    /// The value of a constant named at <paramref name="node"/>, folded, when it is a <c>String</c> with no lone byte at its end: what compiled code reads
    /// it as (MS-VBAL §5.2.3.2).
    /// </summary>
    /// <param name="session">The session the constant is read in.</param>
    /// <param name="node">The place the constant is named, for which it is read once.</param>
    /// <param name="constant">The constant.</param>
    /// <param name="text">The text of the value; <see langword="null"/> for a null string (<c>vbNullString</c>).</param>
    /// <returns>Whether the constant's value is such a <c>String</c>.</returns>
    internal bool TryFoldTextConstant(IRuntimeSession session, BoundNode node, Symbol constant, out string? text)
    {
        // read as TryReadConstant reads a constant of a scalar type.
        if (!_constantTexts.TryGetValue(node, out var known))
        {
            var read = ReadSymbol(session, new RuntimeEvaluationContext(constant.ParentUri), constant, nameOfEnclosingFunctionIsItsResult: false);
            known = read is { IsSuccess: true, Result: VBStringValue { TrailingByte: null } folded }
                ? new ConstantText(true, folded.IsNullString ? null : folded.Value)
                : default;
            _constantTexts[node] = known;
        }

        text = known.Text;
        return known.IsText;
    }

    private readonly record struct ConstantText(bool IsText, string? Text);

    private readonly ConcurrentDictionary<BoundNode, ConstantText> _constantTexts = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Whether <paramref name="node"/> is an extended intermediate (<c>ExtendedIntermediates</c>), and the type of its expression: what compiled code
    /// computes in the extended format, as this evaluation does.
    /// </summary>
    internal static VBType? ExtendedTypeOf(BoundNode node) => WideTypeOf(node);

    // MS-VBAL §5.2.3.2, §5.2.3.4: a constant's value is its expression folded, which does not change for as long as the declaration does - and a name
    // bound to it is bound again when it changes. So it is read as the boxed evaluation reads it, once for each place it is named, and kept as a payload.
    // A constant that is not of a scalar type, or whose value could not be folded, is the boxed evaluation's every time.
    private bool TryReadConstant(IRuntimeSession session, BoundNode node, Symbol constant, out ScalarPayload payload)
    {
        if (!_constantPayloads.TryGetValue(node, out var known))
        {
            var read = ReadSymbol(session, new RuntimeEvaluationContext(constant.ParentUri), constant, nameOfEnclosingFunctionIsItsResult: false);
            known = read is { IsSuccess: true, Result: { IsIndeterminate: false } value }
                && ScalarPayload.TryOf(value.TypeInfo, value.RuntimeValue, out var folded)
                    ? new ConstantPayload(true, folded)
                    : default;
            _constantPayloads[node] = known;
        }

        payload = known.Payload;
        return known.IsScalar;
    }

    private readonly record struct ConstantPayload(bool IsScalar, ScalarPayload Payload);

    private readonly ConcurrentDictionary<BoundNode, ConstantPayload> _constantPayloads = new(ReferenceEqualityComparer.Instance);

    // the array of a scalar type a variable holds, whose elements it holds as bytes, and the flat index of an element of it - a(i, j) - when each subscript
    // is evaluated on payloads and selects an element. A subscript is let-coerced to a Long, as the boxed evaluation coerces it (EvaluateSubscripts): one
    // that would raise an error - past the range of a Long, outside its dimension - is that evaluation's to raise, and so is an array that is not known, or
    // one whose elements are kept in cells.
    private VBArrayValue? ElementOf(IRuntimeSession session, BoundIndex index, out int flat)
    {
        flat = -1;
        if (index.Callee is not BoundVariable variable || PayloadArrayOf(BindingOf(session, variable).Handle) is not { } array
            || index.Arguments.Length != array.Rank || ScalarPayload.ElementTypeOf(array) is null)
        {
            return null;
        }

        Span<int> subscripts = stackalloc int[MaxPayloadRank];
        for (var k = 0; k < index.Arguments.Length; k++)
        {
            if (!TryEvaluatePayloadAs(session, index.Arguments[k], VBLongType.TypeInfo, out var integral))
            {
                return null;
            }

            subscripts[k] = (int)integral.Integral;
        }

        flat = array.IndexOf(subscripts[..index.Arguments.Length]);
        return flat < 0 ? null : array;
    }

    // MS-VBAL §5.6.13 sets no limit on the rank of an array; MS-VBA's is 60. An element of more dimensions than this is read boxed.
    private const int MaxPayloadRank = 8;

    /// <summary>
    /// The array the cell of an array variable holds, known, whose elements are read and written on payloads: what an element of it is found in
    /// (<see cref="ElementOf"/>), and what compiled code finds one in too.
    /// </summary>
    /// <returns><see langword="null"/> when the cell holds no array, one that is not known, or one of more dimensions than are read on payloads.</returns>
    internal static VBArrayValue? PayloadArrayOf(IBindingHandle? handle)
        => KnownArrayOf(handle) is { Rank: <= MaxPayloadRank } array ? array : null;

    /// <summary>
    /// The array the cell of an array variable holds, when it is known: whose bounds <c>LBound</c> and <c>UBound</c> read.
    /// </summary>
    internal static VBArrayValue? KnownArrayOf(IBindingHandle? handle)
        => handle is ValueBindingHandle { Value: VBRuntimeValue<VBRuntimeArrayValue> { Value.Array: { IsIndeterminate: false } array } } ? array : null;

    // MS-VBAL §5.6.9: a plan that depends on what a Variant operand holds is made again for the types of the payloads - the value types the
    // boxed evaluation makes it for (PlanExecutor); any other plan is final.
    private static OperationPlan PlanFor(OperationPlan plan, ScalarPayload operand)
        => plan.IsDeferred ? OperationPlanner.ForValue(plan.Operator, operand.Type) : plan;

    private static OperationPlan PlanFor(OperationPlan plan, ScalarPayload left, ScalarPayload right)
        => plan.IsDeferred ? OperationPlanner.ForValues(plan.Operator, left.Type, right.Type) : plan;

    /// <summary>
    /// An operation of a <c>Variant</c> operand, on the payloads of its operands, as a deferred plan is made again here: what compiled code evaluates one
    /// with. It is planned once for each pair of kinds of the payloads, with the plan <see cref="OperationPlanner"/> makes for the types of those kinds
    /// (MS-VBAL §5.6.9), and done on the kinds that plan converts the operands to. A payload of another type of its kind (an enumeration's, a
    /// <c>LongPtr</c>) is done with the plan made for its own type.
    /// </summary>
    /// <param name="operator">The operator.</param>
    /// <param name="lhs">The payload of the left operand.</param>
    /// <param name="rhs">The payload of the right operand.</param>
    /// <param name="result">The operation's result.</param>
    /// <returns><see langword="false"/> when the operation is not done on payloads: it raises an error, or its result is not a payload.</returns>
    internal static bool TryOperateDeferred(VariantOperator @operator, in ScalarPayload lhs, in ScalarPayload rhs, out ScalarPayload result)
    {
        if (ScalarKinds.OfShared(lhs.Type) is { } left && ScalarKinds.OfShared(rhs.Type) is { } right)
        {
            var plan = KindPlan.Of(@operator, left, right);

            // the operation on two whole numbers is done in the wider of their kinds (MS-VBAL §5.6.9.3), which holds both as they are: V(I) * 2.
            if (plan.IsOfWholeNumbers)
            {
                var status = PayloadOperations.OperateIntegral(@operator, plan.EffectiveKind.GetValueOrDefault(), lhs.Integral, rhs.Integral, out var whole);
                result = new ScalarPayload(plan.Effective!, whole, 0);
                return status is PayloadStatus.Ok;
            }

            return TryOperateBinary(@operator, plan.Destination, plan.DestinationKind, plan.Effective, plan.EffectiveKind, lhs, rhs, out result);
        }

        return TryOperateBinary(OperationPlanner.ForValues(VariantOperators.TokenOf(@operator), lhs.Type, rhs.Type), lhs, rhs, out result);
    }

    // the plan of an operator for a pair of kinds, made once from the plan OperationPlanner makes for the types of the kinds: the type each operand is
    // converted to and the effective type, each with its kind; and whether it is arithmetic on two whole numbers that gives one.
    private sealed record class KindPlan(VBType? Destination, ScalarKind? DestinationKind, VBType? Effective, ScalarKind? EffectiveKind, bool IsOfWholeNumbers)
    {
        private const int Kinds = (int)ScalarKind.Date + 1;

        private static readonly KindPlan?[] _plans = new KindPlan?[VariantOperators.Count * Kinds * Kinds];

        public static KindPlan Of(VariantOperator @operator, ScalarKind left, ScalarKind right)
            => _plans[((int)@operator * Kinds + (int)left) * Kinds + (int)right]
                ??= Made(@operator, left, right);

        private static KindPlan Made(VariantOperator @operator, ScalarKind left, ScalarKind right)
        {
            var plan = OperationPlanner.ForValues(VariantOperators.TokenOf(@operator), ScalarKinds.TypeOf(left), ScalarKinds.TypeOf(right));
            var effective = ScalarKinds.Of(plan.EffectiveType);
            return new(plan.OperandDestination, ScalarKinds.Of(plan.OperandDestination), plan.EffectiveType, effective,
                effective is { } kind && PayloadOperations.IsWholeKind(kind) && PayloadOperations.IsWholeKind(left) && PayloadOperations.IsWholeKind(right)
                    && !VariantOperators.IsComparison(@operator) && !VariantOperators.IsLogical(@operator));
        }
    }

    /// <summary>
    /// A negation or a <c>Not</c> of a <c>Variant</c> operand, on its payload (<see cref="TryOperateDeferred"/>).
    /// </summary>
    /// <param name="token">The operator's token.</param>
    /// <param name="operand">The payload of the operand.</param>
    /// <param name="ofAConstantExpression">Whether the operation is part of a constant expression.</param>
    /// <param name="result">The operation's result.</param>
    /// <returns><see langword="false"/> when the operation is not done on payloads.</returns>
    internal static bool TryOperateDeferred(string token, ScalarPayload operand, bool ofAConstantExpression, out ScalarPayload result)
        => TryOperateUnary(OperationPlanner.ForValue(token, operand.Type), operand, ofAConstantExpression, out result);

    /// <summary>
    /// A payload let-coerced to <paramref name="destination"/> when the conversion is exact, or a floating-point number's to an integer type
    /// (<strong>MS-VBAL §5.5.1.2.1</strong>), as an expression evaluated on payloads is.
    /// </summary>
    /// <param name="payload">The payload converted.</param>
    /// <param name="destination">The type it is converted to.</param>
    /// <param name="converted">The converted payload.</param>
    /// <returns>Whether the conversion was made on the payload.</returns>
    internal static bool TryConvertExactly(ScalarPayload payload, VBType destination, out ScalarPayload converted)
        => TryConvertPayload(payload, destination, out converted);

    /// <summary>
    /// A payload let-assigned to a <c>Variant</c>'s cell, as an assignment on payloads writes it (MS-VBAL §5.5.1.2.12): not over an object.
    /// </summary>
    /// <param name="cell">The cell of the Variant.</param>
    /// <param name="payload">The payload assigned.</param>
    /// <returns>Whether the payload was assigned.</returns>
    internal static bool TryWriteVariant(VariantCell cell, ScalarPayload payload) => TryWritePayload(cell, payload);

    private static bool TryOperateUnary(OperationPlan plan, ScalarPayload operand, bool ofAConstantExpression, out ScalarPayload result)
    {
        result = default;
        return plan.EffectiveType is { } effective && TryConvertPayload(operand, effective, out var converted)
            && (plan.Operator == Tokens.NegationOp ? TryNegate(converted, ofAConstantExpression, out result) : TryNot(converted, out result));
    }

    // an operator that is none of the arithmetic, comparison and logical operators is not done on payloads.
    private static bool TryOperateBinary(OperationPlan plan, ScalarPayload lhs, ScalarPayload rhs, out ScalarPayload result)
    {
        result = default;
        return VariantOperators.Of(plan.Operator) is { } @operator
            && TryOperateBinary(@operator, plan.OperandDestination, ScalarKinds.Of(plan.OperandDestination), plan.EffectiveType, ScalarKinds.Of(plan.EffectiveType),
                lhs, rhs, out result);
    }

    // MS-VBAL §5.6.9: each operand let-coerced to the plan's destination, then the operator done in the effective type: an arithmetic operator (TryOperate),
    // a comparison (TryCompare) or a logical operator (TryLogical).
    private static bool TryOperateBinary(VariantOperator @operator, VBType? destination, ScalarKind? destinationKind, VBType? effective,
        ScalarKind? effectiveKind, ScalarPayload lhs, ScalarPayload rhs, out ScalarPayload result)
    {
        result = default;
        return destination is not null
            && TryConvertPayload(lhs, destination, destinationKind, out var l) && TryConvertPayload(rhs, destination, destinationKind, out var r)
            && (VariantOperators.IsComparison(@operator) ? TryCompare(VariantOperators.ComparisonOf(@operator), l, r, out result)
                : VariantOperators.IsLogical(@operator) ? TryLogical(VariantOperators.LogicalOf(@operator), effective!, effectiveKind, l, r, out result)
                : TryOperate(@operator, effective!, effectiveKind, l, r, out result));
    }

    /// <summary>
    /// Calls <paramref name="procedure"/>, a procedure of the workspace every parameter of which is a scalar passed by value, with its arguments evaluated
    /// on payloads and let-coerced to the parameters' types: each is what the parameter's cell is made of, and no value is made of any.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the call is not made here - before any argument is evaluated with an effect, so it is to be made the way it always is.
    /// <see langword="true"/> when it was made: <paramref name="result"/> is what it returned, or the error it raised.
    /// </returns>
    /// <param name="boundArguments">How each argument is passed, bound with the call: an argument named or written in any order is given to its
    /// parameter. <see langword="null"/> takes <paramref name="argumentNodes"/> as they are written, one positional argument for each parameter.</param>
    internal bool TryInvokeScalars(IRuntimeSession session, RuntimeEvaluationContext context, VBTypeMemberSymbol procedure,
        ImmutableArray<VBParameterSymbol> parameters, ImmutableArray<ExpressionNode> argumentNodes, ImmutableArray<BoundArgument>? boundArguments,
        out RuntimeSemanticsEvaluationResult result)
    {
        result = default;
        var given = boundArguments ?? default;
        if (!UnboxedEvaluation.IsEnabled || Observation is not null || AssumesVariables
            || parameters.IsDefaultOrEmpty || given.IsDefault && (argumentNodes.IsDefault || argumentNodes.Length != parameters.Length)
            || InvokerOf(procedure) is not { } invoker)
        {
            return false;
        }

        var arguments = ArrayPool<ScalarPayload>.Shared.Rent(parameters.Length);
        try
        {
            // evaluating on payloads makes no call: the arguments are evaluated in any order, and an argument that makes one is the boxed evaluation's.
            for (var i = 0; i < parameters.Length; i++)
            {
                var parameter = parameters[i];
                // a Variant parameter holds a scalar as it is, of its own type (MS-VBAL §5.5.1.2.12): its payload, which is not converted.
                // any other is let-coerced to the parameter's type - an extended intermediate from its 80 bits (MS-VBAL §5.6.9.3).
                var isVariant = parameter.ResolvedType is VBVariantType;
                if (RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind) || parameter is ParamArrayParameterSymbol
                    || !(isVariant || ScalarPayload.IsScalar(parameter.ResolvedType))
                    || ArgumentOf(i) is not { } argument
                    || !(isVariant ? TryEvaluatePayload(session, argument, out arguments[i]) : TryEvaluatePayloadAs(session, argument, parameter.ResolvedType, out arguments[i])))
                {
                    return false;
                }
            }

            result = invoker.InvokeScalars(procedure, arguments.AsSpan(0, parameters.Length));
            return true;
        }
        finally
        {
            ArrayPool<ScalarPayload>.Shared.Return(arguments);
        }

        // the node of the argument parameter i is given: of a call bound with its arguments, the one passed by value; of any other, the positional one
        // written at i. An omitted argument has none.
        BoundNode? ArgumentOf(int i)
            => !given.IsDefault
                ? given[i] is { Passing: ArgumentPassing.Value, Value: { } value } ? value : null
                : argumentNodes[i] is NamedArgumentNode or MissingArgumentNode ? null : BoundTreeOf(session, argumentNodes[i], context);
    }

    /// <summary>
    /// The invoker a call of <paramref name="procedure"/> on nothing is made with when its arguments are payloads (<see cref="RuntimeProcedureInvoker.InvokeScalars"/>):
    /// what compiled code calls a procedure of the workspace with. None when it is not run by one - when it is something else's to call.
    /// </summary>
    internal RuntimeProcedureInvoker? ScalarInvokerOf(VBTypeMemberSymbol procedure) => InvokerOf(procedure);

    // the invoker that runs a procedure of the workspace, called on nothing: the one the binding factory binds it to (a member of anything else is bound
    // to something else, which is the factory's decision), or the evaluator's own when there is no factory.
    private RuntimeProcedureInvoker? InvokerOf(VBTypeMemberSymbol procedure)
        => Bindings is { } bindings
            ? bindings.ForMember(procedure) is CallableBindingHandle { Invoker: RuntimeProcedureInvoker invoker, Receiver: null } ? invoker : null
            : ProcedureInvoker as RuntimeProcedureInvoker;

    /// <summary>
    /// The argument of a <c>ByRef</c> parameter of a scalar type that is a variable of the caller held in a cell of its activation, of the parameter's very
    /// type: the cell, which the parameter's slot is to hold too (<see cref="CellReference"/>).
    /// </summary>
    /// <returns><see langword="false"/> when the argument is not passed this way, and is to be passed the way it always is.</returns>
    internal bool TryReferenceCell(IRuntimeSession session, ExpressionNode argument, VBParameterSymbol parameter, RuntimeEvaluationContext context, out IRuntimeValue reference)
    {
        reference = null!;
        if (!UnboxedEvaluation.IsEnabled || Observation is not null || AssumesVariables || parameter is ParamArrayParameterSymbol
            || BoundVariableOf(session, argument, context) is not { } variable
            || BindingOf(session, variable) is not (ScalarCell cell, null)
            || !cell.Type.Equals(parameter.ResolvedType))
        {
            return false;
        }

        reference = new CellReference(cell);
        return true;
    }

    /// <summary>
    /// Evaluates the argument a parameter is passed by value on payloads (MS-VBAL §5.3.1.11), let-coerced to the parameter's type, with no value made of it
    /// before: a scalar to a parameter of a scalar type, which its cell is made of; a scalar or a String to a <c>Variant</c>, which holds
    /// it as it is, of its own type (§5.5.1.2.12); and a String to a <c>String</c>, as it is.
    /// </summary>
    /// <param name="bound">The argument's node, bound with the call; <see langword="null"/> binds <paramref name="argument"/> here.</param>
    /// <param name="takenThrough">The expression the object called was reached through, for a member of an object with no bound arguments.</param>
    /// <returns><see langword="false"/> when the argument is not evaluated here, and is to be evaluated the way it always is.</returns>
    internal bool TryEvaluateArgumentUnboxed(
        IRuntimeSession session, ExpressionNode argument, BoundNode? bound, VBType parameterType, RuntimeEvaluationContext context, out IRuntimeValue value,
        ExpressionNode? takenThrough = null)
    {
        value = null!;
        var isVariant = parameterType is VBVariantType;
        var isText = parameterType is VBStringType and not VBFixedStringType;
        if (!UnboxedEvaluation.IsEnabled || Observation is not null || AssumesVariables || !(isVariant || isText || ScalarPayload.IsScalar(parameterType)))
        {
            return false;
        }

        var node = bound ?? BoundTreeOf(session, argument, context);

        // what was evaluated ahead of the call, and is known as no payload, is what it was then: a variable in it may have been assigned since.
        if (KnownOperands.AnyHeld && TryKnownObject(session, node, out _))
        {
            return false;
        }

        // a String is evaluated with no effect, so one that is not evaluated here is evaluated as a scalar next, or as it always is.
        if ((isText || isVariant) && TryEvaluateText(session, node, out var text))
        {
            value = isVariant ? VariantCell.Holding(VBStringType.TypeInfo, text) : text;
            return true;
        }

        if (isText)
        {
            return false;
        }

        if (isVariant)
        {
            if (!TryEvaluatePayload(session, node, out var payload))
            {
                return false;
            }

            value = VariantCell.Holding(payload.Type, payload.Box());
            return true;
        }

        // a call bound late is given an argument as a Variant holds it: stored in the type of its expression - or what that was stored as ahead of the call -
        // and converted from that, never from the 80 bits (observed in Excel).
        if (takenThrough is not null && IsWide(node) && IsTakenLate(session, context, argument, takenThrough))
        {
            if (!TryEvaluatePayload(session, node, out var stored) || !TryConvertPayload(stored, parameterType, out var taken))
            {
                return false;
            }

            value = taken.Box();
            return true;
        }

        // an extended intermediate evaluated ahead of the call of a procedure bound early (ArgumentCalls.Know) is not evaluated again: its 80 bits are
        // converted to the type of the parameter.
        if (TryKnownExtended(session, node, out var known) && ExtendedIntermediates.ConvertsDirectly(parameterType))
        {
            if (!TryStored(known, parameterType, out var kept))
            {
                return false;
            }

            value = kept.Box();
            return true;
        }

        if (!TryEvaluatePayloadAs(session, node, parameterType, out var converted))
        {
            return false;
        }

        value = converted.Box();
        return true;
    }

    // whether the call an argument is written in is bound late, asked once for each argument.
    private readonly ConcurrentDictionary<ExpressionNode, bool> _takenLate = new(ReferenceEqualityComparer.Instance);

    private bool IsTakenLate(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode argument, ExpressionNode takenThrough)
        => _takenLate.TryGetValue(argument, out var late) ? late : _takenLate[argument] = IsLateBound(session, context, takenThrough);

    /// <summary>
    /// Evaluates a condition on payloads - of <c>If</c>, a loop, <c>Debug.Assert</c> - when it is an expression evaluated on them: its value let-coerced to a
    /// <c>Boolean</c> is whether it is not zero (MS-VBAL §5.5.1.2.2).
    /// </summary>
    /// <returns><see langword="false"/> when the condition is not evaluated here, and is to be evaluated the way it always is.</returns>
    internal bool TryEvaluateConditionUnboxed(IRuntimeSession session, ExpressionNode condition, RuntimeEvaluationContext context, out bool isTrue)
    {
        isTrue = false;
        if (!UnboxedEvaluation.IsEnabled || Observation is not null || AssumesVariables)
        {
            return false;
        }

        // an extended intermediate is converted to a Boolean from its 80 bits (MS-VBAL §5.6.9.3).
        var node = BoundTreeOf(session, condition, context);
        if (IsWide(node))
        {
            if (!TryEvaluatePayloadAs(session, node, VBBooleanType.TypeInfo, out var converted))
            {
                return false;
            }

            isTrue = converted.IsTrue;
            return true;
        }

        if (!TryEvaluatePayload(session, node, out var payload))
        {
            return false;
        }

        isTrue = payload.IsTrue;
        return true;
    }

    /// <summary>
    /// Evaluates the selector of a <c>Select Case</c> on payloads (MS-VBAL §5.4.2.10's select-expression, evaluated once), when it is an expression
    /// evaluated on them: what each <c>Case</c> compares, with no value made of it. A selector declared <c>Variant</c> is not: the value of a
    /// <c>Case</c> is compared with it as it is, where it is converted to the type of a selector of a scalar type (RD-VBAL §5.4.2.10), the payload's.
    /// </summary>
    /// <returns><see langword="false"/> when the selector is not evaluated here, and is to be evaluated the way it always is.</returns>
    internal bool TryEvaluateSelectorUnboxed(IRuntimeSession session, ExpressionNode selector, RuntimeEvaluationContext context, out ScalarPayload payload)
    {
        payload = default;
        return UnboxedEvaluation.IsEnabled && Observation is null && !AssumesVariables
            && BoundTreeOf(session, selector, context) is var node && !IsDeclaredVariant(node)
            && TryEvaluatePayload(session, node, out payload);
    }

    // whether an expression evaluated on payloads is declared Variant: a Variant variable or constant, what parentheses enclose of one, and an operation of a
    // Variant operand, whose plan is deferred - the payload of each being of the subtype of the value. A selector compiled code compares is none. An Is
    // of an operand declared Object is deferred too, but is a Boolean whatever its operands hold (MS-VBAL §5.6.9.7).
    internal static bool IsDeclaredVariant(BoundNode node) => node switch
    {
        BoundVariable { Variable: ITypedSymbol { ResolvedType: VBVariantType } } => true,
        BoundName { Symbol: ITypedSymbol { ResolvedType: VBVariantType } } or BoundQualifiedName { Member: ITypedSymbol { ResolvedType: VBVariantType } } => true,
        BoundUnary { Operation.Token: SDK.Model.Symbols.Operators.OperatorSymbolNames.UnaryArithmeticPrecedenceOp
            or SDK.Model.Symbols.Operators.OperatorSymbolNames.UnaryLetCoerceOp, Operand: var enclosed } => IsDeclaredVariant(enclosed),
        BoundIndex index => DeclaredTypeOf(index) is VBVariantType,
        BoundBinary { Operation.Token: Tokens.CompareIsOp } => false,
        BoundBinary { Plan: not { IsDeferred: false } } or BoundUnary { Plan: not { IsDeferred: false } } => true,
        _ => false,
    };

    /// <summary>
    /// Compares the selector of a <c>Select Case</c> with the value of a <c>Case</c> on payloads (MS-VBAL §5.4.2.10): <c>selector operator value</c>, the value
    /// converted to the type of the selector (RD-VBAL §5.4.2.10), when the selector is a payload, the value an expression evaluated on them, and the conversion
    /// one that is exact.
    /// </summary>
    /// <returns><see langword="false"/> when the comparison is not made here, and is to be made the way it always is.</returns>
    internal bool TryCompareUnboxed(IRuntimeSession session, string comparisonOperator, VBTypedValue selector, ExpressionNode value, RuntimeEvaluationContext context, out bool isMatch)
    {
        isMatch = false;
        return selector is not VBVariantValue && !selector.IsIndeterminate && ScalarPayload.TryOf(selector, out var lhs)
            && TryCompareUnboxed(session, comparisonOperator, lhs, value, context, out isMatch);
    }

    /// <inheritdoc cref="TryCompareUnboxed(IRuntimeSession, string, VBTypedValue, ExpressionNode, RuntimeEvaluationContext, out bool)"/>
    /// <remarks>The selector evaluated on payloads itself (<see cref="TryEvaluateSelectorUnboxed"/>).</remarks>
    internal bool TryCompareUnboxed(IRuntimeSession session, string comparisonOperator, ScalarPayload lhs, ExpressionNode value, RuntimeEvaluationContext context, out bool isMatch)
    {
        isMatch = false;
        if (!UnboxedEvaluation.IsEnabled || Observation is not null || AssumesVariables
            || !TryEvaluatePayload(session, BoundTreeOf(session, value, context), out var evaluated)
            || !TryConvertPayload(evaluated, CaseValueTypeOf(lhs.Type, evaluated.Type), out var rhs)
            || OperationPlanner.ForValues(comparisonOperator, lhs.Type, rhs.Type) is not { OperandDestination: { } destination }
            || !TryConvertPayload(lhs, destination, out var l) || !TryConvertPayload(rhs, destination, out var r)
            || !TryCompare(comparisonOperator, l, r, out var result))
        {
            return false;
        }

        isMatch = result.IsTrue;
        return true;
    }

    // the type the value of a Case is converted to, for a selector of a type (RD-VBAL 5.4.2.10): the selector's, but for an integer and a Single selector,
    // where the integer is compared at its exact value, as CaseMatchEvaluator converts a value that is no payload, and compiled code does.
    internal static VBType CaseValueTypeOf(VBType selector, VBType value)
        => selector is VBSingleType && value is VBByteType or VBIntegerType or VBLongType or VBLongLongType ? value : selector;

    // the conversions that are exact - what a value of one numeric scalar type is in another, with no rounding to decide: an integer in the range of an
    // integer type, an integer as a floating-point value, a Single as a Double; a Single or a Double made an integer by Banker's rounding, and a Double (or a
    // Date's serial) made the nearest Single, as the boxed coercion makes them (PayloadOperations.Convert). Anything else is the boxed coercion's (MS-VBAL
    // §5.5.1.2.1), which rounds.
    private static bool TryConvertPayload(ScalarPayload payload, VBType destination, out ScalarPayload converted)
        => TryConvertPayload(payload, destination, ScalarKinds.Of(destination), out converted);

    // the same, the kind of the destination found before.
    private static bool TryConvertPayload(ScalarPayload payload, VBType destination, ScalarKind? to, out ScalarPayload converted)
    {
        converted = payload;
        if (ReferenceEquals(payload.Type, destination) || payload.Type.Equals(destination))
        {
            return true;
        }

        if (payload.Kind is not { } from || to is not { } kind
            || PayloadOperations.Convert(from, payload.Integral, payload.Floating, kind, out var integral, out var floating) is not PayloadStatus.Ok)
        {
            return false;
        }

        converted = ScalarKinds.IsIntegral(kind) ? new ScalarPayload(destination, integral, 0) : new ScalarPayload(destination, 0, floating);
        return true;
    }

    // the arithmetic operation of a token (TryOperate below); the operation of any other is not done on payloads.
    private static bool TryOperate(string token, VBType effective, ScalarPayload l, ScalarPayload r, out ScalarPayload result)
    {
        result = default;
        return VariantOperators.Of(token) is { } @operator && TryOperate(@operator, effective, ScalarKinds.Of(effective), l, r, out result);
    }

    // MS-VBAL §5.6.9.3: the operators on their effective type, as the boxed evaluation does them (checked, in the type's own width); a result that does not
    // fit, a division by zero and a result that is not finite are errors, which the boxed evaluation raises. The integral ones are PayloadOperations', which
    // compiled code calls too. A comparison or a logical operator is none of these.
    private static bool TryOperate(VariantOperator @operator, VBType effective, ScalarKind? kind, ScalarPayload l, ScalarPayload r, out ScalarPayload result)
    {
        result = default;
        if (kind is { } integral && integral is not ScalarKind.Boolean && ScalarKinds.IsIntegral(integral))
        {
            if (PayloadOperations.OperateIntegral(@operator, integral, l.Integral, r.Integral, out var value) is not PayloadStatus.Ok)
            {
                return false;
            }

            result = new ScalarPayload(effective, value, 0);
            return true;
        }

        // a Date operation is evaluated in Double (OperationPlan.OperandDestination), and is a Date when it is a date's serial; a Single one in Single. What
        // the result is of its kind, compiled code checks too (PayloadOperations.Floating).
        double? operated = (kind, @operator) switch
        {
            (ScalarKind.Date or ScalarKind.Double, VariantOperator.Add) => l.Floating + r.Floating,
            (ScalarKind.Date or ScalarKind.Double, VariantOperator.Subtract) => l.Floating - r.Floating,
            (ScalarKind.Single, VariantOperator.Add) => (float)l.Floating + (float)r.Floating,
            (ScalarKind.Single, VariantOperator.Subtract) => (float)l.Floating - (float)r.Floating,
            (ScalarKind.Single, VariantOperator.Multiply) => (float)l.Floating * (float)r.Floating,
            (ScalarKind.Single, VariantOperator.Divide) when r.Floating != 0 => (float)l.Floating / (float)r.Floating,
            (ScalarKind.Double, VariantOperator.Multiply) => l.Floating * r.Floating,
            (ScalarKind.Double, VariantOperator.Divide) when r.Floating != 0 => l.Floating / r.Floating,
            _ => null,
        };

        if (operated is not { } evaluated || PayloadOperations.Floating(kind!.Value, evaluated, out var floating) is not PayloadStatus.Ok)
        {
            return false;
        }

        result = new ScalarPayload(effective, 0, floating);
        return true;
    }

    // §5.6.9.8: the bits of the operands, in the effective type (a Boolean's -1 or 0 giving -1 or 0), which no operation takes out of its range.
    private static bool TryLogical(LogicalOperator @operator, VBType effective, ScalarKind? kind, ScalarPayload l, ScalarPayload r, out ScalarPayload result)
    {
        result = default;
        if (!l.IsIntegral || kind is not { } of || PayloadOperations.Logical(@operator, of, l.Integral, r.Integral, out var bits) is not PayloadStatus.Ok)
        {
            return false;
        }

        result = new ScalarPayload(effective, bits, 0);
        return true;
    }

    // the comparison of a token (TryCompare below); any other token is none.
    private static bool TryCompare(string token, ScalarPayload l, ScalarPayload r, out ScalarPayload result)
    {
        result = default;
        return VariantOperators.ComparisonOf(token) is { } comparison && TryCompare(comparison, l, r, out result);
    }

    // MS-VBAL §5.6.9.5: a comparison of two operands of its effective type, which they were let-coerced to, is a Boolean: the payloads are finite, so any
    // two compare.
    private static bool TryCompare(ComparisonOperator comparison, ScalarPayload l, ScalarPayload r, out ScalarPayload result)
    {
        result = ScalarPayload.OfBoolean(l.IsIntegral ? PayloadOperations.Compare(comparison, l.Integral, r.Integral) : PayloadOperations.Compare(comparison, l.Floating, r.Floating));
        return true;
    }

    // §5.6.9.8.1: the bits of the operand inverted, in its type - the 8 bits of a Byte, a Boolean's -1 or 0 giving 0 or -1.
    private static bool TryNot(ScalarPayload operand, out ScalarPayload result)
    {
        result = default;
        if (!operand.IsIntegral || ScalarKinds.Of(operand.Type) is not { } kind || PayloadOperations.Not(kind, operand.Integral, out var bits) is not PayloadStatus.Ok)
        {
            return false;
        }

        result = new ScalarPayload(operand.Type, bits, 0);
        return true;
    }

    // the negation of the least value of an integer type is not in its range (MS-VBA: Overflow), which the boxed evaluation raises - but the least Long of a
    // constant expression, which MS-VBA negates as itself (BoundUnary.NegatesAConstantExpression).
    private static bool TryNegate(ScalarPayload operand, bool ofAConstantExpression, out ScalarPayload result)
    {
        result = default;
        if (ScalarKinds.Of(operand.Type) is not { } kind)
        {
            return false;
        }

        if (!operand.IsIntegral)
        {
            if (PayloadOperations.Negate(kind, operand.Floating, out var negated) is not PayloadStatus.Ok)
            {
                return false;
            }

            result = new ScalarPayload(operand.Type, 0, negated);
            return true;
        }

        if ((ofAConstantExpression
                ? PayloadOperations.NegateConstant(kind, operand.Integral, out var integral)
                : PayloadOperations.Negate(kind, operand.Integral, out integral)) is not PayloadStatus.Ok)
        {
            return false;
        }

        result = new ScalarPayload(operand.Type, integral, 0);
        return true;
    }
}
