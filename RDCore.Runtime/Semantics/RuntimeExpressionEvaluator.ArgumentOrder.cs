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
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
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
                if (raisesEvent && values[i] is { } node && RunsCode(node, parameters[i]))
                {
                    map.LastToRunCode = i;
                }
            }

            return raisesEvent ? ArgumentOrder.LeftToRight(count)
                : IsLateBound(session, context, reachedThrough) ? ArgumentOrder.InWrittenOrder(values)
                : ArgumentOrder.Of(values, last);
        }
    }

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
    // (OrderOf). read: the member of an object a call reads. accessor: the call of an accessor an assignment is, whose arguments these are. They say what
    // takes an argument: what an index in parentheses is given to (EvaluateArgument), and a value past the type of its expression (Takes).
    private ArgumentCalls? EvaluateArgumentsFirst(IRuntimeSession session, RuntimeEvaluationContext context, BoundNode? target,
        ImmutableArray<BoundArgument> given, ImmutableArray<ExpressionNode> written, bool statement, bool lateBound,
        MemberAccessExpressionNode? read, out RuntimeSemanticsEvaluationResult? error, AccessorCall? accessor = null)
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
            // them here, calls among them or not. A variable in parentheses may hold an object, which a call bound late is given as it is, whatever its
            // parameter, which is not known before the object the member is called on (EvaluateArgument). Literals alone have no order.
            order = ArgumentOrder.InWrittenOrder(values);
            anyCall |= statement && values.Count(static value => value is { } && !ArgumentOrder.IsReference(value)) > 1
                    && values.Any(static value => value is { } and not BoundLiteral && !ArgumentOrder.IsReference(value))
                || values.Any(static value => value is not null && IsInParentheses(value) && EnclosedBy(value) is var enclosed
                    && ArgumentOrder.IsReference(enclosed) && !IsScalarVariable(enclosed));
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
                error = values[step.Index] is { } value
                    ? Evaluated(value, evaluation, byValue: false, new Taker(lateBound,
                        !lateBound && accessor is not null && IsInParentheses(value) ? IndexParameterOf(accessor, written[step.Index]) : null,
                        accessor, read, written, step.Index))
                    : null;
            }
            else if (given[step.Index] is { Value: { } bound } argument)
            {
                error = Evaluated(bound, evaluation, argument.Passing is ArgumentPassing.Value, new Taker(lateBound, argument.Parameter));
            }
            else
            {
                // the arguments a ParamArray collects are evaluated in place, left to right.
                foreach (var element in given[step.Index].Elements)
                {
                    var alone = ArgumentOrder.IsCall(element) ? Evaluation.Whole : Evaluation.Rest;
                    if ((error = Evaluated(element, alone, byValue: true, new Taker(lateBound, given[step.Index].Parameter))) is not null)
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

    // what takes an argument: whether its call is bound late, and the parameter it is given to - of a call bound with its arguments, or of an accessor given
    // it in parentheses. Of arguments that are only written, Written and Index say which one it is, of the accessor an assignment calls or of the member
    // of an object Read names, whose parameter Takes looks up. None for a call among the arguments, which nothing takes yet.
    private readonly record struct Taker(bool IsLate, VBParameterSymbol? Parameter, AccessorCall? Accessor = null, MemberAccessExpressionNode? Read = null,
        ImmutableArray<ExpressionNode> Written = default, int Index = 0);

    // MS-VBA raises the error of a value past the type of its expression as the argument is evaluated, before the object is (observed in Excel), unless what
    // takes it holds it: the call is bound early, and the type of the parameter, or of what an assignment's value is let to, is known, converts directly from
    // the 80 bits and holds the value.
    private bool Takes(IRuntimeSession session, RuntimeEvaluationContext context, in Taker taker, WideValue value)
    {
        if (taker.IsLate)
        {
            return false;
        }

        var type = taker.Accessor is { } accessor ? TypeTaking(accessor, taker.Written, taker.Index)
            : taker.Read is { } access ? ParameterTypeOf(session, context, access, taker.Written, taker.Index)
            : taker.Parameter?.ResolvedType;
        if (type is null || !ExtendedIntermediates.ConvertsDirectly(type))
        {
            return false;
        }

        _ = ExtendedIntermediates.Convert(value, type, out var error);
        return error is null;
    }

    // the declared type of what takes the argument written at index, of the member of the object an assignment names (AccessorCall.Member); null when it
    // names none, or none that is given it. What an assignment writes ends with its value.
    private VBType? TypeTaking(AccessorCall accessor, ImmutableArray<ExpressionNode> written, int index)
        => accessor.Member is null ? null
            : index == written.Length - 1 ? ValueTypeOf(accessor)
            : IndexParameterOf(accessor, written[index])?.ResolvedType;

    // the declared type an assignment's value is let to: that of the value parameter of the Property Let, or of the public variable assigned.
    private static VBType? ValueTypeOf(AccessorCall accessor) => accessor.Member switch
    {
        VBPropertyLetMemberSymbol { Parameters: [.., var value] } => value.ResolvedType,
        { Kind: SymbolKindExt.Field or SymbolKindExt.Variable } and ITypedSymbol { ResolvedType: var declared } => declared,
        _ => null,
    };

    // the declared type of the parameter that takes the argument written at index, of the member of the object's declared class a call reads; null when
    // there is none.
    private VBType? ParameterTypeOf(IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode access,
        ImmutableArray<ExpressionNode> written, int index)
    {
        if (MemberOfTheObject(session, context, access, PropertyUse.Read) is not { } member)
        {
            return null;
        }

        var parameters = MemberParameters.WithoutMe(MemberParameters.Of(member));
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

    private static bool IsInParentheses(BoundNode node)
        => node is BoundUnary { Operation.Token: OperatorSymbolNames.UnaryLetCoerceOp or OperatorSymbolNames.UnaryArithmeticPrecedenceOp };

    private static bool IsWrittenInParentheses(ExpressionNode argument)
        => WrittenValueOf(argument) is VBUnaryOperatorExpressionNode
        {
            Token: OperatorSymbolNames.UnaryLetCoerceOp or OperatorSymbolNames.UnaryArithmeticPrecedenceOp
        };

    // what is in the parentheses, however many pairs there are; the node itself when it is in none.
    private static BoundNode EnclosedBy(BoundNode node)
    {
        while (IsInParentheses(node))
        {
            node = ((BoundUnary)node).Operand;
        }

        return node;
    }

    // whether a call is given, as it is, the object an expression declared Variant holds in parentheses, where MS-VBAL §5.6.6 has its default member's value
    // (MS-VBA, observed in Excel). A call bound late is, whatever its parameter. One bound early is, to a Variant parameter: to one passed by value, and to
    // any when what is enclosed is a call, whose result is a value already, and not a variable - a function's own name in its body among them - an element
    // of an array or a field of a record. What a ParamArray collects is given as to a Variant passed by reference (MS-VBAL §5.3.1.5). A library's parameter
    // is passed by reference when its type library declares it so (Collection.Add's Item), whatever it is to the platform; one that reads the value of its
    // argument (CStr's) is not a Variant there. With neither a parameter nor a call bound late, the default member is read.
    private static bool GivesEnclosedObject(BoundNode enclosed, RuntimeEvaluationContext context, VBParameterSymbol? parameter, bool lateBound)
    {
        if (lateBound)
        {
            return true;
        }

        var isReturned = ArgumentOrder.IsCall(enclosed)
            && !(enclosed is BoundName { Symbol: var function } && IsResultVariable(function, context));
        if (parameter is ParamArrayParameterSymbol)
        {
            return isReturned;
        }

        return parameter is { ResolvedType: VBVariantType } && !parameter.TryGetProperty(SymbolProperties.ValueDestination, out _)
            && (isReturned
                || !BoundArgument.IsByRef(parameter) && !parameter.GetProperty(SymbolProperties.TypeLibraryByRef));
    }

    // an argument of a call, given to parameter when it is known, or the value a property reached late is assigned. In parentheses, an expression declared
    // Variant gives the object it holds as it is, Nothing too, where GivesEnclosedObject says so; one declared Object or as a class gives its default member's
    // value (MS-VBA, observed in Excel). The static evaluation of the declared type is only made for an object in parentheses.
    private RuntimeSemanticsEvaluationResult EvaluateArgument(IRuntimeSession session, BoundNode node, RuntimeEvaluationContext context,
        VBParameterSymbol? parameter, bool lateBound = false)
    {
        if (!IsInParentheses(node) || IsWide(node) || IsKnown(session, node))
        {
            return EvaluateBoundNode(session, node, context);
        }

        var enclosed = EnclosedBy(node);
        var evaluated = EvaluateBoundNode(session, enclosed, context);
        if (evaluated.IsSuccess && HeldObject(evaluated.Result) is not null && GivesEnclosedObject(enclosed, context, parameter, lateBound)
            && DeclaredTypeOf(session, enclosed.Expression, context) is VBVariantType)
        {
            // the argument is a copy of what the variable holds: an argument evaluated after it may let go of the object. What a call returned is held already.
            if (!ObjectReferences.IsLastTemporary(session, start: 0, evaluated.Result))
            {
                ObjectReferences.HoldTemporarily(session, evaluated.Result);
            }

            return evaluated;
        }

        return Parenthesized(node);

        // each pair of parentheses, innermost first, of what they enclose.
        RuntimeSemanticsEvaluationResult Parenthesized(BoundNode outer)
        {
            if (!IsInParentheses(outer))
            {
                return evaluated;
            }

            var pair = (BoundUnary)outer;
            var operand = Parenthesized(pair.Operand);
            return operand.IsSuccess ? OperatorProvider.EvaluateUnaryOperator(session, pair.Operation, operand.Result!) : operand;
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

        // the argument open, or the target, evaluated to value: when that is the temporary made last, the call is given it itself, and it is let go of
        // after what was made, and given, before it (ObjectReferences.SettleCall).
        public void Gives(VBTypedValue? value)
        {
            if (_open.Owner >= 0 && ObjectReferences.IsLastTemporary(_session, _open.Start, value))
            {
                _open.Given = _session.Objects.TemporaryCount - 1;
            }
        }

        // what an operation evaluates ahead of its operands (BoundBinary.Ahead), but for a call made already: itself, or as part of a call it is written in.
        public RuntimeSemanticsEvaluationResult? KnowAhead(RuntimeExpressionEvaluator evaluator, IRuntimeSession session, EvaluatedAhead ahead,
            RuntimeEvaluationContext context)
        {
            foreach (var call in ahead.Within)
            {
                if (Knows(call))
                {
                    return null;
                }
            }

            return Know(evaluator, session, ahead.Node, context);
        }

        // whether what the node evaluated to is known already.
        private bool Knows(BoundNode node)
            => _caller?.Known is { } known && (known.TryGet(node.Expression, out _) || known.TryGetObject(node.Expression, out _)
                || known.TryGetExtended(node.Expression, out _));

        // evaluates the node, and knows what it evaluated to until the call is bound; what was known of it already is not evaluated again. A whole
        // argument gives the call what it evaluated to, as what takes it takes it (EvaluateArgument). An extended intermediate is known with its 80 bits too,
        // which a call bound early converts. It is known by those alone when it was computed with no error but is past what its type holds, and what takes it
        // holds it (Takes). Everywhere else its error is raised at once.
        public RuntimeSemanticsEvaluationResult? Know(RuntimeExpressionEvaluator evaluator, IRuntimeSession session, BoundNode node,
            RuntimeEvaluationContext context, bool whole = false, Taker taker = default)
        {
            if (_caller is not { } caller || Knows(node))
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
                result = evaluator.EvaluateArgument(session, node, context, taker.Parameter, taker.IsLate);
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

                // an array in parentheses, in a Variant or not, is a copy already, which nothing else holds (MS-VBAL §5.6.6, §5.5.1.2.7).
                caller.Hoist(node.Expression, value.Unwrapped is VBArrayValue && IsInParentheses(node) ? value : DataValues.Copy(value),
                    extended);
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
