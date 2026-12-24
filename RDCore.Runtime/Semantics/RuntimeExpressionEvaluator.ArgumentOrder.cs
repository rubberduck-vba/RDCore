using System.Runtime.InteropServices;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.Semantics.Operators;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Runtime.Shared;
using System.Collections.Immutable;

namespace RDCore.Runtime.Semantics;

public sealed partial class RuntimeExpressionEvaluator
{
    // MS-VBAL §5.3.1.11 does not say when an argument is evaluated: the order MS-VBA evaluates them in (ArgumentOrder), of the arguments as they are bound
    // with the call, or as they are mapped to the parameters. raisesEvent: they are a RaiseEvent's, which are mapped.
    private ArgumentOrder OrderOf(IRuntimeSession session, RuntimeEvaluationContext context, ImmutableArray<VBParameterSymbol> parameters,
        ImmutableArray<BoundArgument> given, ArgumentMapResult? map, ExpressionNode? reachedThrough, bool raisesEvent)
    {
        var count = parameters.Length;
        if (!given.IsDefault)
        {
            return ArgumentOrder.Of(given);
        }

        if (map?.Mapped is not { } mapped || count < 2)
        {
            return ArgumentOrder.InPlace(count);
        }

        // a call bound late is ordered by ArgumentOrder.InWrittenOrder. A map is one call site's, so whether it is late-bound is asked once, with the order.
        return map.Order ??= MappedOrder();

        ArgumentOrder MappedOrder()
        {
            var values = new BoundNode?[count];
            var isSetBack = raisesEvent ? new bool[count] : [];
            var last = map.ParamArrayArguments.IsDefaultOrEmpty ? -1 : count - 1;
            for (var i = 0; i < Math.Min(count, mapped.Length); i++)
            {
                if (mapped[i] is not ({ } argument and not MissingArgumentNode))
                {
                    continue;
                }

                last = Math.Max(last, i);
                var value = WrittenValueOf(argument);
                values[i] = value is AddressOfExpressionNode ? null : BoundTreeOf(session, value, context);
                if (raisesEvent && values[i] is { } node)
                {
                    isSetBack[i] = IsSetBack(session, context, parameters[i], value, node);
                    map.LastToRunCode = RunsCode(node, parameters[i]) ? i : map.LastToRunCode;
                }
            }

            return raisesEvent ? ArgumentOrder.LeftToRight(values, isSetBack)
                : IsLateBound(session, context, reachedThrough) ? ArgumentOrder.InWrittenOrder(values)
                : ArgumentOrder.Of(values, last);
        }
    }

    // whether a parameter passed by reference is given a variable of its own, which the argument is set back from when the call returned: an object variable
    // of another declared type (TryPassObject), or a fixed-length String (TryPassFixedString).
    private bool IsSetBack(IRuntimeSession session, RuntimeEvaluationContext context, VBParameterSymbol parameter, ExpressionNode argument, BoundNode value)
        => RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind) && parameter.ResolvedType switch
        {
            VBClassType or VBObjectType => ObjectVariableTypeOf(session, context, argument, value, out _) is { } declared && !IsOfDeclaredType(parameter, declared),
            VBStringType and not VBFixedStringType => ArgumentOrder.IsReference(value) && DeclaredTypeOf(value) is VBFixedStringType,
            _ => false,
        };

    // whether giving a parameter an argument runs code, which can let go of an object: a call, the Class_Initialize of an object New makes, or the default
    // member of an object given to a parameter that takes a value.
    private static bool RunsCode(BoundNode value, VBParameterSymbol parameter)
        => ArgumentOrder.ContainsCall(value) || ArgumentOrder.ContainsNew(value)
            || DeclaredTypeOf(value) is VBClassType or VBObjectType && !ObjectReferences.CanHoldAnObject(parameter.ResolvedType);

    // MS-VBA evaluates the target of a member call after its arguments (observed in Excel): the calls among them are made, and the objects they make with
    // New are made, in the order the arguments are evaluated in, before the target is; what they evaluated to is known when they are bound. A target that
    // makes a call has every argument passed by value evaluated before it, as the call could change what the argument reads; and in a call statement, the
    // calls inside the arguments of the target's member calls are made before the last argument is evaluated (ArgumentOrder.TargetCallsIn). The arguments
    // are given as they are bound with the call, or as they are written. Null when the arguments call nothing and the target nothing either, or reads
    // nothing the target could change: the target is evaluated first. Otherwise what End lets go of. A call bound late is evaluated in the order
    // ArgumentOrder's remarks give (ArgumentOrder.InWrittenOrder); one in an expression whose arguments call nothing is ordered where it is bound
    // (OrderOf). access and use: the member of an object the call or the assignment names, and what for, which say what takes an argument past the type of
    // its expression (Takes).
    private ArgumentCalls? EvaluateArgumentsFirst(IRuntimeSession session, RuntimeEvaluationContext context, BoundNode? target,
        ImmutableArray<BoundArgument> given, ImmutableArray<ExpressionNode> written, bool statement, bool lateBound,
        MemberAccessExpressionNode? access, PropertyUse use, out RuntimeSemanticsEvaluationResult? error)
    {
        error = null;
        if (session.CallStack.Current is not CallStackFrame || given.IsDefault && written.IsDefaultOrEmpty || IsAnEvaluatedIndexList(written))
        {
            return null;
        }

        var values = given.IsDefault ? WrittenValues(session, context, written) : default;
        var order = given.IsDefault ? ArgumentOrder.Of(values, LastOf(values)) : ArgumentOrder.Of(given);
        var targetCalls = target is not null && (ArgumentOrder.ContainsCall(target) || ArgumentOrder.ContainsNew(target));
        var anyCall = order.AnyCall;
        if (lateBound)
        {
            // a call bound late has no bound arguments (ArgumentOrder.InWrittenOrder); a call statement with more than one argument to evaluate orders
            // them here, calls among them or not.
            order = ArgumentOrder.InWrittenOrder(values);
            anyCall |= statement && values.Count(static value => value is { } && !ArgumentOrder.IsReference(value)) > 1;
        }

        if (!anyCall && !(targetCalls && AnyRead()))
        {
            return null;
        }

        var calls = ArgumentCalls.Begin(session);
        var targetHoisted = !statement || target is null;
        foreach (var step in order)
        {
            if (!targetHoisted && step.AfterCalls)
            {
                targetHoisted = true;
                if ((error = HoistTargetCalls()) is not null)
                {
                    calls.End();
                    return null;
                }
            }

            calls.Open(step.Index);
            var evaluation = step.CallsOnly ? Evaluation.CallsOnly : order.IsCall(step.Index) ? Evaluation.Whole : Evaluation.Rest;
            if (given.IsDefault)
            {
                var taker = new Taker(!lateBound, null, access, use, written, step.Index);
                error = values[step.Index] is { } value ? Evaluated(value, evaluation, byValue: false, taker) : null;
            }
            else if (given[step.Index] is { Value: { } bound } argument)
            {
                error = Evaluated(bound, evaluation, argument.Passing is ArgumentPassing.Value,
                    new Taker(!lateBound, argument.Parameter.ResolvedType, null, use, default, step.Index));
            }
            else
            {
                // the arguments a ParamArray collects are evaluated in place, left to right.
                foreach (var element in given[step.Index].Elements)
                {
                    var alone = ArgumentOrder.IsCall(element) ? Evaluation.Whole : Evaluation.Rest;
                    if ((error = Evaluated(element, alone, byValue: true, taker: default)) is not null)
                    {
                        break;
                    }
                }
            }

            if (error is not null)
            {
                calls.End();
                return null;
            }
        }

        if (!targetHoisted && (error = HoistTargetCalls()) is not null)
        {
            calls.End();
            return null;
        }

        calls.Open(int.MaxValue);
        return calls;

        // a call, evaluated; the calls an argument that is none makes, ahead of the rest of it; or the rest of it, after the calls: evaluated where that
        // can be seen, which a reference passed as it is cannot be, but for the calls and the objects made with New in it - and before a target that makes
        // a call, a value read by an argument passed by value.
        RuntimeSemanticsEvaluationResult? Evaluated(BoundNode node, Evaluation evaluation, bool byValue, Taker taker)
        {
            if (evaluation is Evaluation.Whole
                || evaluation is Evaluation.Rest && !ArgumentOrder.IsReference(node) && (ArgumentOrder.ContainsCall(node) || ArgumentOrder.ContainsNew(node))
                || evaluation is Evaluation.Rest && targetCalls && node is not BoundLiteral
                    && (!ArgumentOrder.IsReference(node) || byValue && IsScalarVariable(node)))
            {
                return calls.Know(this, session, node, context, whole: true, taker);
            }

            if (calls.KnowCallsIn(this, session, context, node) is { } callFailed)
            {
                return callFailed;
            }

            if (evaluation is Evaluation.Rest && ArgumentOrder.ContainsNew(node))
            {
                foreach (var created in ArgumentOrder.NewIn(node))
                {
                    if (calls.Know(this, session, created, context) is { } failed)
                    {
                        return failed;
                    }
                }
            }

            return null;
        }

        // whether an argument reads what a call could change: one passed by value, or one that is not a reference and not a literal.
        bool AnyRead()
            => given.IsDefault
                ? values.Any(static value => value is not null and not BoundLiteral && !ArgumentOrder.IsReference(value))
                : given.Any(static argument => argument is { Passing: ArgumentPassing.Value, Value: not null and not BoundLiteral }
                    || argument.Elements.Any(static element => element is not BoundLiteral));

        // the calls inside the arguments of the target's member calls, made as the target's.
        RuntimeSemanticsEvaluationResult? HoistTargetCalls()
        {
            calls.Open(int.MaxValue);
            foreach (var member in ArgumentOrder.TargetCallsIn(target!))
            {
                foreach (var argument in ArgumentsOf(session, context, member))
                {
                    if (calls.KnowCallsIn(this, session, context, argument) is { } failed)
                    {
                        return failed;
                    }
                }
            }

            return null;
        }
    }

    // what takes an argument: whether its call is bound early, and the type of the parameter - of a call bound with its arguments, Declared; otherwise that of
    // the member of an object the expression names (Member), which Takes looks up. None for what a call bound with no parameter for it evaluates.
    private readonly record struct Taker(bool Early, VBType? Declared, MemberAccessExpressionNode? Member, PropertyUse Use,
        ImmutableArray<ExpressionNode> Written, int Index);

    // MS-VBA raises the error of a value past the type of its expression as the argument is evaluated, before the object is (observed in Excel), unless what
    // takes it holds it: the call is bound early, and the type of the parameter, or of what an assignment's value is let to, is known, converts directly from
    // the 80 bits and holds the value.
    private bool Takes(IRuntimeSession session, RuntimeEvaluationContext context, in Taker taker, WideValue value)
    {
        if (!taker.Early)
        {
            return false;
        }

        var type = taker.Declared ?? (taker.Member is { } access ? ParameterTypeOf(session, context, access, taker.Use, taker.Written, taker.Index) : null);
        if (type is null || !ExtendedIntermediates.ConvertsDirectly(type))
        {
            return false;
        }

        _ = ExtendedIntermediates.Convert(value, type, out var error);
        return error is null;
    }

    // the declared type of what takes the argument written at index, of the member the object's declared class has for the use; null when there is none. What
    // an assignment writes ends with its value, which the last parameter of the Property Let takes, or the public variable assigned.
    private VBType? ParameterTypeOf(IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode access, PropertyUse use,
        ImmutableArray<ExpressionNode> written, int index)
    {
        var named = MemberOfTheObject(session, context, access, use);
        if (use is not PropertyUse.Read && index == written.Length - 1)
        {
            return named is VBPropertyLetMemberSymbol { Parameters: [.., var value] } ? value.ResolvedType
                : named is ITypedSymbol { ResolvedType: var declared } && named.Kind is SymbolKindExt.Field or SymbolKindExt.Variable ? declared
                : null;
        }

        if (named is not VBTypeMemberSymbol member)
        {
            return null;
        }

        var parameters = MemberParameters.WithoutMe(MemberParameters.Of(member));
        if (use is not PropertyUse.Read)
        {
            written = written[..^1];
            if (member is VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol && !parameters.IsEmpty)
            {
                parameters = parameters[..^1];
            }
        }

        if (ArgumentMapping.Map(parameters, written).Mapped is not { } mapped)
        {
            return null;
        }

        var argument = written[index] is NamedArgumentNode byName ? byName.Value : written[index];
        var parameter = Array.FindIndex(mapped, candidate => ReferenceEquals(candidate, argument));
        return parameter >= 0 ? parameters[parameter].ResolvedType : null;
    }

    // the arguments of a member call of a target, left to right, as they are bound with it or as they are written.
    private IEnumerable<BoundNode> ArgumentsOf(IRuntimeSession session, RuntimeEvaluationContext context, BoundNode member)
    {
        switch (member)
        {
            case BoundIndex index:
                foreach (var argument in index.Arguments)
                {
                    yield return argument;
                }

                break;
            case BoundMember { BoundArguments: { } bound }:
                foreach (var argument in bound)
                {
                    if (argument.Value is { } value)
                    {
                        yield return value;
                    }

                    foreach (var element in argument.Elements)
                    {
                        yield return element;
                    }
                }

                break;
            case BoundMember { Arguments: { } index }:
                foreach (var value in WrittenValues(session, context, index.Arguments))
                {
                    if (value is not null)
                    {
                        yield return value;
                    }
                }

                break;
        }
    }

    // a variable of a scalar type or a String, which an argument passed by value reads.
    private static bool IsScalarVariable(BoundNode node)
        => node is BoundVariable { Variable: ITypedSymbol { ResolvedType: var type } } && (ScalarPayload.IsScalar(type) || type is VBStringType);

    private enum Evaluation
    {
        Whole,
        CallsOnly,
        Rest,
    }

    private ImmutableArray<BoundNode?> WrittenValues(IRuntimeSession session, RuntimeEvaluationContext context, ImmutableArray<ExpressionNode> written)
    {
        if (written.IsDefaultOrEmpty)
        {
            return [];
        }

        var values = new BoundNode?[written.Length];
        for (var i = 0; i < written.Length; i++)
        {
            var value = WrittenValueOf(written[i]);
            values[i] = value is MissingArgumentNode or AddressOfExpressionNode ? null : BoundTreeOf(session, value, context);
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(values);
    }

    // what an argument as it is written evaluates to: the value of a named one, and the operand of one written ByVal (MS-VBAL §5.6.13.1).
    private static ExpressionNode WrittenValueOf(ExpressionNode argument)
    {
        var value = argument is NamedArgumentNode named ? named.Value : argument;
        return value is ByValArgumentExpressionNode byVal ? byVal.Operand : value;
    }

    private static int LastOf(ImmutableArray<BoundNode?> values)
    {
        var last = values.Length - 1;
        while (last >= 0 && values[last] is null)
        {
            last--;
        }

        return last;
    }

    // what the arguments of a call made while they are evaluated in MS-VBA's order (ArgumentOrder): the values of the calls made ahead of the rest of their
    // argument, which the calling activation knows until the call is bound (CallStackFrame.Hoist), and the temporaries each argument and the target made,
    // which are put in the order they are let go of when the statement is over (ObjectReferences.SettleCall). Kept for the next call when it is over.
    private sealed class ArgumentCalls
    {
        [ThreadStatic]
        private static ArgumentCalls? t_free;

        private readonly List<SyntaxNode> _hoisted = [];
        private readonly List<TemporaryPiece> _pieces = [];
        private ArgumentCalls? _next;
        private IRuntimeSession _session = null!;
        private CallStackFrame? _caller;
        private int _start;
        private (int Owner, int Start, int Given) _open;

        public static ArgumentCalls Begin(IRuntimeSession session)
        {
            var calls = t_free ?? new ArgumentCalls();
            t_free = calls._next;
            calls._next = null;
            calls._session = session;
            calls._caller = session.CallStack.Current as CallStackFrame;
            calls._start = session.Objects.TemporaryCount;
            calls._open = (-1, 0, -1);
            return calls;
        }

        // whether a call can be made ahead of the rest of its argument: the activation that makes the call knows what it returned.
        public bool CanHoist => _caller is not null;

        // the temporaries made from now on are those of the argument given to the parameter at owner, or the target's (int.MaxValue).
        public void Open(int owner)
        {
            Close();
            _open = (owner, _session.Objects.TemporaryCount, -1);
        }

        // whether what the argument open evaluated to is a temporary (Gives), which the statement holds until it is over.
        public bool GivesTemporary => _open.Given >= 0;

        // the argument open, or the target, evaluated to value: when that is the temporary made last, the call is given it itself, and it is let go of
        // after what was made, and given, before it (ObjectReferences.SettleCall).
        public void Gives(VBTypedValue? value)
        {
            if (_open.Owner >= 0 && ObjectReferences.IsLastTemporary(_session, _open.Start, value))
            {
                _open.Given = _session.Objects.TemporaryCount - 1;
            }
        }

        // evaluates the node, and knows what it evaluated to until the call is bound; what was known of it already is not evaluated again. A whole
        // argument gives the call what it evaluated to. An extended intermediate is known with its 80 bits too, which a call bound early converts. It is known
        // by those alone when it was computed with no error but is past what its type holds, and what takes it holds it (Takes). Everywhere else its error is
        // raised at once.
        public RuntimeSemanticsEvaluationResult? Know(RuntimeExpressionEvaluator evaluator, IRuntimeSession session, BoundNode node,
            RuntimeEvaluationContext context, bool whole = false, Taker taker = default)
        {
            if (_caller is not { } caller || caller.Known is { } known && (known.TryGet(node.Expression, out _)
                || known.TryGetObject(node.Expression, out _) || known.TryGetExtended(node.Expression, out _)))
            {
                return null;
            }

            WideValue? extended = null;
            RuntimeSemanticsEvaluationResult result;
            if (evaluator.IsWide(node))
            {
                result = evaluator.EvaluateStored(session, node, context, out var wide);
                extended = wide;
            }
            else
            {
                result = evaluator.EvaluateBoundNode(session, node, context);
            }

            // the value of 80 bits is the default one when computing it failed, which has no type.
            if (!result.IsSuccess && extended is { Type: not null } computed && ExtendedIntermediates.ErrorOf(computed.Pending) is null
                && evaluator.Takes(session, context, taker, computed))
            {
                caller.Hoist(node.Expression, null, computed);
                _hoisted.Add(node.Expression);
                return null;
            }

            if (!result.IsSuccess)
            {
                return Unvalued(result);
            }

            if (result.Result is { } value)
            {
                if (whole)
                {
                    Gives(value);
                }

                caller.Hoist(node.Expression, DataValues.Copy(value), extended);
                _hoisted.Add(node.Expression);
            }

            return null;
        }

        // the calls inside an argument, made ahead of the rest of it: the argument as it is bound with the call, or as it is written.
        public RuntimeSemanticsEvaluationResult? KnowCallsIn(RuntimeExpressionEvaluator evaluator, IRuntimeSession session, RuntimeEvaluationContext context,
            BoundArgument? argument, ExpressionNode? written)
        {
            if (argument is not null)
            {
                return (argument.Value is { } value ? KnowCallsIn(evaluator, session, context, value) : null)
                    ?? argument.Elements.Select(element => KnowCallsIn(evaluator, session, context, element))
                        .FirstOrDefault(static failed => failed is not null);
            }

            var node = written is null ? null : WrittenValueOf(written);
            return node is null or MissingArgumentNode or AddressOfExpressionNode ? null
                : KnowCallsIn(evaluator, session, context, evaluator.BoundTreeOf(session, node, context));
        }

        public RuntimeSemanticsEvaluationResult? KnowCallsIn(RuntimeExpressionEvaluator evaluator, IRuntimeSession session, RuntimeEvaluationContext context,
            BoundNode node)
        {
            foreach (var call in ArgumentOrder.CallsIn(node))
            {
                if (Know(evaluator, session, call, context) is { } failed)
                {
                    return failed;
                }
            }

            return null;
        }

        // the temporaries made since the call began are put in the order they are let go of.
        public void Settle()
        {
            Close();
            ObjectReferences.SettleCall(_session, _start, CollectionsMarshal.AsSpan(_pieces));
            _pieces.Clear();
        }

        // lets go of what the activation knew, once the call is bound, and keeps this for the next call.
        public void End()
        {
            foreach (var node in _hoisted)
            {
                _caller?.Unhoist(node);
            }

            _hoisted.Clear();
            _pieces.Clear();
            (_session, _caller) = (null!, null);
            (_next, t_free) = (t_free, this);
        }

        private void Close()
        {
            if (_open.Owner < 0)
            {
                return;
            }

            _pieces.Add(new TemporaryPiece(_open.Owner, _open.Start, _session.Objects.TemporaryCount, _open.Given));
            _open = (-1, 0, -1);
        }
    }
}
