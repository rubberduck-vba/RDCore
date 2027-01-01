using System.Collections.Frozen;
using System.Collections.Immutable;
using RDCore.Runtime.LanguageCore.Plans;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;

namespace RDCore.Runtime.LanguageCore.Binding;

/// <summary>
/// The order the operands of a binary operator are evaluated in, as MS-VBA evaluates them (RD-VBAL §5.6.9.2).
/// </summary>
/// <remarks>
/// MS-VBAL §5.6.9.2 says that both operands are evaluated, and not in which order: it shows only when the right one runs code that changes what the left
/// one is made of, or when both run code. The type the operands are let-coerced to decides, and what the left one is
/// (<see cref="OperandOrders"/>).
/// </remarks>
public enum OperandOrder
{
    /// <summary>
    /// The left operand, then the right one: no other order would show.
    /// </summary>
    AsWritten,

    /// <summary>
    /// The left operand, whose value is taken; then the right one.
    /// </summary>
    LeftFirst,

    /// <summary>
    /// The place the left operand is read from, by the subscripts <see cref="BoundBinary.Ahead"/> ends with; then the right operand; then what the
    /// place holds.
    /// </summary>
    LeftPlaceFirst,

    /// <summary>
    /// The right operand, whole; then the whole of the left one, which changes nothing of it. A call in <see cref="BoundBinary.Ahead"/> is the first
    /// thing the right operand evaluates, and is not made ahead of it again.
    /// </summary>
    RightFirst,

    /// <summary>
    /// The right operand, whose value is taken; then the left one, which makes a call: of a comparison MS-VBA makes the other way round, as
    /// <c>G() &gt; F()</c> where <c>F() &lt; G()</c> is written.
    /// </summary>
    RightTaken,
}

/// <summary>
/// Decides the <see cref="OperandOrder"/> of an operation.
/// </summary>
/// <remarks>
/// Observed in MS-VBA, 64-bit:
/// <list type="bullet">
/// <item>A call that a value waits for is made ahead of the whole expression, in the order those calls are written. The left operand of an operation whose
/// operands are let-coerced to <c>Single</c> or <c>Double</c>, which those of a <c>Date</c> operation and of <c>/</c> and <c>^</c> are, waits for the calls
/// in the right one; and the last argument of a call waits for the calls in the others (<see cref="ArgumentOrder"/>). So <c>F() + G() + H()</c> of
/// <c>Double</c> calls <c>G</c>, <c>H</c>, then <c>F</c>; <c>J() + CLng(F() * G())</c> calls <c>G</c>, <c>J</c>, then <c>F</c>; and
/// <c>n - CLng(1.5 * B(n))</c> reads <c>n</c> after <c>B</c> changes it. Only the calls are: <c>1.5 * (n - B(n))</c> does too.</item>
/// <item>A variable-length <c>String</c> read from a place, in an operation of <c>String</c>, or of a <c>Variant</c> but for the logical ones, and a
/// <c>Variant</c> read from a place: the place is found, and read after the right operand.</item>
/// <item>A comparison of a <c>Byte</c>, <c>Integer</c>, <c>Long</c>, <c>Single</c> or <c>Double</c> on the left with a <c>Currency</c> on the right is made
/// the other way round, whatever it is inside: all that is said here of its left operand is true of its right one.</item>
/// <item>Any other left operand is evaluated, and its value taken, after those calls and before the rest of the right one.</item>
/// </list>
/// A place is a variable, a field of a record or an element of an array, in parentheses or not. A member of an object is none, nor is an element of the
/// array a <c>Variant</c> holds.
/// </remarks>
internal static class OperandOrders
{
    public static (OperandOrder Order, ImmutableArray<EvaluatedAhead> Ahead) Of(string @operator, OperationPlan? plan, BoundNode left, BoundNode right, VBType? withTarget)
    {
        if (IsMadeTheOtherWayRound(plan))
        {
            return OfTheOtherWayRound(left, right);
        }

        if (!ArgumentOrder.ContainsCall(right) && !ArgumentOrder.ContainsNew(right))
        {
            return (OperandOrder.AsWritten, []);
        }

        var ahead = ImmutableArray.CreateBuilder<EvaluatedAhead>();
        CollectWaited(right, WaitOf(plan), [], ahead);
        if (ahead.Count > 0 && (RunsCode(right) || RunsCode(left)))
        {
            return OfWaited(@operator, plan, left, right, ahead.ToImmutable(), withTarget);
        }

        return RunsCode(right) && !IsSettled(left, right) ? OfRest(@operator, plan, left, right, [], withTarget) : (OperandOrder.AsWritten, []);
    }

    private static bool IsFloating(OperationPlan? plan) => plan is { OperandDestination: VBSingleType or VBDoubleType };

    // what the left operand of the operation waits for in the right one.
    private static Waited WaitOf(OperationPlan? plan) => plan switch
    {
        _ when IsFloating(plan) => Waited.Calls,
        { IsDeferred: true, Operands: [VBSingleType or VBDoubleType or VBDateType, _] } => Waited.ArgumentsOfVariants,
        _ => Waited.Nothing,
    };

    private enum Waited
    {
        Nothing,

        // the calls in the arguments of a member of an object, of CDec, and of a library function whose last argument is left out.
        ArgumentsOfVariants,

        Calls,
    }

    private static bool IsMadeTheOtherWayRound(OperationPlan? plan) => plan is
    {
        OperandDestination: VBCurrencyType,
        Operator: Tokens.CompareEqualOp or Tokens.CompareNotEqualOp or Tokens.CompareLessThanOp or Tokens.CompareLessThanOrEqualOp
            or Tokens.CompareGreaterThanOp or Tokens.CompareGreaterThanOrEqualOp,
        Operands: [VBByteType or VBIntegerType or VBLongType or VBSingleType or VBDoubleType, VBCurrencyType],
    };

    // its operands are converted to Currency: neither waits for the calls of the other, and neither is read late.
    private static (OperandOrder, ImmutableArray<EvaluatedAhead>) OfTheOtherWayRound(BoundNode left, BoundNode right)
    {
        if (!RunsCode(left) && !RunsCode(right))
        {
            return (OperandOrder.AsWritten, []);
        }

        if (!ArgumentOrder.ContainsCall(left) && !ArgumentOrder.ContainsNew(left))
        {
            return (OperandOrder.RightFirst, []);
        }

        var ahead = ImmutableArray.CreateBuilder<EvaluatedAhead>();
        CollectWaited(right, Waited.Nothing, [], ahead);
        CollectWaited(left, Waited.Nothing, [], ahead);
        return (OperandOrder.RightTaken, ahead.ToImmutable());
    }

    // the order beside the calls of the right operand that are made ahead.
    private static (OperandOrder, ImmutableArray<EvaluatedAhead>) OfWaited(
        string @operator, OperationPlan? plan, BoundNode left, BoundNode right, ImmutableArray<EvaluatedAhead> ofRight, VBType? withTarget)
    {
        var ahead = ImmutableArray.CreateBuilder<EvaluatedAhead>();
        CollectWaited(left, Waited.Nothing, [], ahead);
        var ofLeft = ahead.Count;
        ahead.AddRange(ofRight);
        var rest = RunsCode(right, ofRight);
        if (ofLeft == 0 && !rest && ofRight is [{ Node: var only }] && IsEvaluatedFirst(only, right))
        {
            if (IsSettled(left, right))
            {
                return (OperandOrder.AsWritten, []);
            }

            // a left operand that can raise an error raises it before the rest of the right one does.
            if (EnclosedBy(left) is BoundVariable || ReferenceEquals(EnclosedBy(right), only))
            {
                return (OperandOrder.RightFirst, ofRight);
            }
        }

        // the right operand makes them ahead of itself.
        if (!IsFloating(plan) && IsSettled(left, right))
        {
            return (OperandOrder.AsWritten, []);
        }

        return rest ? OfRest(@operator, plan, left, right, ahead.ToImmutable(), withTarget) : (OperandOrder.AsWritten, ahead.ToImmutable());
    }

    // the order beside a right operand that runs code in its place, after the calls made ahead.
    private static (OperandOrder, ImmutableArray<EvaluatedAhead>) OfRest(
        string @operator, OperationPlan? plan, BoundNode left, BoundNode right, ImmutableArray<EvaluatedAhead> ahead, VBType? withTarget)
    {
        if (!IsReadLate(@operator, plan, PlaceTypeOf(left, withTarget)))
        {
            return (OperandOrder.LeftFirst, ahead);
        }

        // a place found by nothing the right operand changes is found after it: the right operand makes the calls ahead of itself.
        var subscripts = ImmutableArray.CreateBuilder<BoundNode>();
        CollectSubscripts(left, right, subscripts);
        return (OperandOrder.LeftPlaceFirst, subscripts.Count == 0 ? [] : [.. ahead, .. subscripts.Select(static subscript => new EvaluatedAhead(subscript, []))]);
    }

    // the calls of an expression that a value of it waits for, in the order they are written: every node that can make one is walked. within: the calls the
    // node is written in.
    private static void CollectWaited(BoundNode node, Waited waited, ImmutableArray<BoundNode> within, ImmutableArray<EvaluatedAhead>.Builder calls)
    {
        var isCall = ArgumentOrder.IsCall(node);
        if (waited is Waited.Calls && (isCall && !IsOfAReturnedArray(node) || node is BoundNew))
        {
            calls.Add(new EvaluatedAhead(node, within));
            return;
        }

        within = isCall ? within.Add(node) : within;

        switch (node)
        {
            // nothing waits for an element of the array a function returns, whatever its type.
            case var _ when IsOfAReturnedArray(node):
                foreach (var operand in ArgumentOrder.OperandsOf(node))
                {
                    CollectWaited(operand, Waited.Nothing, within, calls);
                }

                break;

            case BoundBinary { Order: not OperandOrder.RightTaken } binary:
                CollectWaited(binary.Left, waited, within, calls);
                CollectWaited(binary.Right, WaitOf(binary.Plan) is var ofRight && ofRight > waited ? ofRight : waited, within, calls);
                break;

            case BoundCall { Procedure: var function, BoundArguments: { } arguments }
                when waited is Waited.ArgumentsOfVariants && (IsCDec(function) || isCall && IsOfTheLibrary(function) && arguments is [.., { Passing: ArgumentPassing.Omitted }]):
                foreach (var argument in arguments)
                {
                    CollectArgument(argument, isWaited: true, within, calls);
                }

                break;

            case BoundCall { BoundArguments: { } arguments } when isCall:
                var order = ArgumentOrder.Of(arguments);
                for (var i = 0; i < arguments.Length; i++)
                {
                    CollectArgument(arguments[i], order.IsCall(i) || order.Hoists(i), within, calls);
                }

                break;

            // a member of an object declared as its class: every argument waits for the object, when there is more than one.
            case BoundMember { BoundArguments: { } arguments } member:
                if (member.Owner is { } owner)
                {
                    CollectWaited(owner, Waited.Nothing, within, calls);
                }

                var isOne = arguments.Count(static argument => argument.Passing is not ArgumentPassing.Omitted) < 2;
                foreach (var argument in arguments)
                {
                    CollectArgument(argument, (!isOne || waited is Waited.ArgumentsOfVariants) && argument.Passing is not ArgumentPassing.ParamArray, within, calls);
                }

                break;

            // the default member of an object, or a member with no declaration.
            case BoundIndex { Callee: var callee, Arguments: var given } when isCall:
                CollectCallOf(callee, given, waited, within, calls);
                break;

            case BoundMember { Owner: var target, Subscripts: var given, IsLateBound: false } when isCall:
                CollectCallOf(target, given, waited, within, calls);
                break;

            default:
                foreach (var operand in ArgumentOrder.OperandsOf(node))
                {
                    CollectWaited(operand, waited, within, calls);
                }

                break;
        }
    }

    private static void CollectCallOf(
        BoundNode? target, ImmutableArray<BoundNode> given, Waited waited, ImmutableArray<BoundNode> within, ImmutableArray<EvaluatedAhead>.Builder calls)
    {
        if (target is not null)
        {
            CollectWaited(target, Waited.Nothing, within, calls);
        }

        foreach (var argument in given)
        {
            CollectWaited(argument, waited is Waited.ArgumentsOfVariants ? Waited.Calls : waited, within, calls);
        }
    }

    private static bool IsOfAReturnedArray(BoundNode node)
        => node is BoundIndex { Callee: BoundCall { Procedure: ITypedSymbol { ResolvedType: VBArrayType } } };

    private static void CollectArgument(
        BoundArgument argument, bool isWaited, ImmutableArray<BoundNode> within, ImmutableArray<EvaluatedAhead>.Builder calls)
    {
        if (argument.Value is { } value)
        {
            CollectWaited(value, isWaited ? Waited.Calls : Waited.Nothing, within, calls);
        }

        foreach (var element in argument.Elements)
        {
            CollectWaited(element, isWaited ? Waited.Calls : Waited.Nothing, within, calls);
        }
    }

    // whether evaluating the node evaluates the call, which is the only one of it that is waited for, before anything that shows it.
    private static bool IsEvaluatedFirst(BoundNode call, BoundNode node) => node switch
    {
        _ when ReferenceEquals(call, node) => true,
        BoundBinary { Ahead: [{ Node: var first }, ..] } => ReferenceEquals(call, first),
        BoundBinary { Left: var left, Right: var right } when IsSettled(left, right) => IsEvaluatedFirst(call, right),
        BoundBinary { Order: OperandOrder.AsWritten, Left: var left } => IsEvaluatedFirst(call, left),
        BoundUnary { Operand: var operand } => IsEvaluatedFirst(call, operand),
        BoundCall { BoundArguments: [{ Value: { } argument }] } => IsEvaluatedFirst(call, argument),
        _ => false,
    };

    // whether nothing the code beside it runs can change the node, nor can reading it raise an error: a literal, or a variable of the activation that holds a
    // value of its own and is given to no call by reference.
    private static bool IsSettled(BoundNode node, BoundNode beside) => EnclosedBy(node) switch
    {
        BoundLiteral => true,
        BoundVariable { Slot: not null, Variable: ITypedSymbol { ResolvedType: VBNumericType or VBBooleanType or VBDateType or VBStringType } and Symbol variable }
            => !(variable is VBParameterSymbol parameter && BoundArgument.IsByRef(parameter)) && !MayBeGiven(variable, beside),
        _ => false,
    };

    // whether a call the node makes may be given the variable itself: one of the standard library that takes values alone is not.
    private static bool MayBeGiven(Symbol variable, BoundNode node)
        => ArgumentOrder.CallsIn(node).Any(call => call is BoundCall { Procedure: var function, BoundArguments: { } arguments } && IsOfTheLibrary(function)
                && arguments.All(static argument => argument.Passing is ArgumentPassing.Value or ArgumentPassing.Omitted)
            ? arguments.Any(argument => argument.Value is { } value && MayBeGiven(variable, value))
            : call.Expression.Descendants().Prepend(call.Expression).OfType<SimpleNameExpressionNode>()
                .Any(name => string.Equals(name.IdentifierName, variable.Name, StringComparison.OrdinalIgnoreCase)));

    private static BoundNode EnclosedBy(BoundNode node)
    {
        while (node is BoundUnary { Plan: null, Operation.Token: OperatorSymbolNames.UnaryArithmeticPrecedenceOp, Operand: var enclosed })
        {
            node = enclosed;
        }

        return node;
    }

    private static bool IsReadLate(string @operator, OperationPlan? plan, VBType? place) => plan switch
    {
        { OperandDestination: VBStringType } => place is VBStringType and not VBFixedStringType,
        // an operation of operands bound late has no plan.
        null or { IsDeferred: true } when @operator is not Tokens.CompareIsOp => place is VBVariantType
            || place is VBStringType and not VBFixedStringType && @operator is not (Tokens.LogicalAndOp or Tokens.LogicalOrOp or Tokens.LogicalXOrOp
                or Tokens.LogicalEqvOp or Tokens.LogicalImpOp),
        _ => false,
    };

    // the declared type of what is read from a place; null for what is not. The target of the enclosing With block is the owner of a field written with
    // none.
    private static VBType? PlaceTypeOf(BoundNode? node, VBType? withTarget) => node switch
    {
        null => withTarget,
        BoundVariable { Variable: ITypedSymbol { ResolvedType: var type } } => type,
        BoundQualifiedName { Member: ITypedSymbol { ResolvedType: var type } and Symbol member } when ExpressionBindings.IsVariable(member) => type,
        BoundIndex { Callee: var callee } => ElementTypeOf(PlaceTypeOf(callee, withTarget)),
        BoundMember { Owner: var owner, Access.Member.IdentifierName: var name, Arguments: var subscripts } when !ArgumentOrder.IsCall(node)
            => (PlaceTypeOf(owner, withTarget) as VBUserDefinedType)?.Field(name)?.ResolvedType is var field && subscripts is null ? field : ElementTypeOf(field),
        BoundUnary { Plan: null, Operation.Token: OperatorSymbolNames.UnaryArithmeticPrecedenceOp, Operand: var enclosed } => PlaceTypeOf(enclosed, withTarget),
        _ => null,
    };

    private static VBType? ElementTypeOf(VBType? array) => (array as VBArrayType)?.ItemType;

    // the subscripts a place is found by, which are evaluated as it is, but those nothing beside it can change.
    private static void CollectSubscripts(BoundNode? place, BoundNode beside, ImmutableArray<BoundNode>.Builder subscripts)
    {
        switch (place)
        {
            case BoundUnary unary:
                CollectSubscripts(unary.Operand, beside, subscripts);
                break;
            case BoundMember member:
                CollectSubscripts(member.Owner, beside, subscripts);
                subscripts.AddRange(member.Subscripts.Where(subscript => !IsSettled(subscript, beside)));
                break;
            case BoundIndex index:
                CollectSubscripts(index.Callee, beside, subscripts);
                subscripts.AddRange(index.Arguments.Where(subscript => !IsSettled(subscript, beside)));
                break;
        }
    }

    // whether evaluating the node runs code that can change what is beside it, or show when it runs: any call but one of a function that only computes, and
    // but those already made.
    private static bool RunsCode(BoundNode node, ImmutableArray<EvaluatedAhead> made = default)
        => ArgumentOrder.NewIn(node).Any(created => !IsMade(created, made)) || ArgumentOrder.CallsIn(node).Any(call => !IsMade(call, made) && (call is not BoundCall
        {
            Procedure: var function, BoundArguments: [{ Value: { } argument }]
        } || !IsComputed(function) || RunsCode(argument, made)));

    private static bool IsMade(BoundNode call, ImmutableArray<EvaluatedAhead> made) => !made.IsDefault && made.Any(each => ReferenceEquals(each.Node, call));

    private static bool IsCDec(Symbol function) => function.GetProperty(SymbolProperties.ExternalTarget) is { } target && target == CDec;

    private static readonly string CDec
        = StdLibSymbolReader.ExternalTargetOf(typeof(IStdConversionModule), nameof(IStdConversionModule.CDec), 1);

    private static bool IsOfTheLibrary(Symbol function) => function.GetProperty(SymbolProperties.ExternalTarget) is not null;

    // the functions of the library's Math module, but Rnd, which draws a number.
    private static readonly Lazy<FrozenSet<string>> Computed = new(static () => typeof(IStdMathModule).GetMethods()
        .Where(static method => method.Name is not (nameof(IStdMathModule.Rnd) or nameof(IStdMathModule.Randomize)))
        .Select(static method => StdLibSymbolReader.ExternalTargetOf(typeof(IStdMathModule), method)).ToFrozenSet(StringComparer.Ordinal));

    private static bool IsComputed(Symbol function)
        => function.GetProperty(SymbolProperties.ExternalTarget) is { } target && Computed.Value.Contains(target);
}
