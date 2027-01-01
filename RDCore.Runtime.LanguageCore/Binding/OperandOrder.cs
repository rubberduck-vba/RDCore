using System.Collections.Frozen;
using System.Collections.Immutable;
using RDCore.Runtime.LanguageCore.Plans;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.Operators;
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
    /// <summary>The left operand, then the right one: no other order would show.</summary>
    AsWritten,

    /// <summary>The left operand, whose value is taken; then the right one.</summary>
    LeftFirst,

    /// <summary>The place the left operand is read from, which <see cref="BoundBinary.Ahead"/> finds; then the right operand; then what the place
    /// holds.</summary>
    LeftPlaceFirst,

    /// <summary>The right operand, then the whole of the left one.</summary>
    RightFirst,

    /// <summary>The calls in <see cref="BoundBinary.Ahead"/>, then the rest of both operands, as written.</summary>
    CallsFirst,
}

/// <summary>
/// Decides the <see cref="OperandOrder"/> of an operation.
/// </summary>
/// <remarks>
/// Measured in Excel 16.0, 64-bit:
/// <list type="bullet">
/// <item>Operands let-coerced to <c>Single</c> or <c>Double</c>, which those of a <c>Date</c> operation and of <c>/</c> and <c>^</c> are: a call made while
/// a value of the operation waits for it is made ahead, in the order the calls are written. Only what comes before every value is evaluated in its place,
/// after those calls: <c>F() + G() + H()</c> calls <c>G</c>, <c>H</c>, then <c>F</c>, and <c>F(a) - Sqr(a)</c> reads <c>a</c> for <c>Sqr</c> before
/// <c>F</c> changes it.</item>
/// <item>A variable-length <c>String</c> read from a place, in an operation of <c>String</c>, or of a <c>Variant</c> but for the logical ones, and a
/// <c>Variant</c> read from a place: the place is found, and read after the right operand.</item>
/// <item>Any other left operand is evaluated, and its value taken, before the right one.</item>
/// </list>
/// A place is a variable, a field of a record or an element of an array, in parentheses or not. A member of an object is none, nor is an element of the
/// array a <c>Variant</c> holds.
/// </remarks>
internal static class OperandOrders
{
    public static (OperandOrder Order, ImmutableArray<BoundNode> Ahead) Of(string @operator, OperationPlan? plan, BoundNode left, BoundNode right, VBType? withTarget)
    {
        var isFloating = IsFloating(plan);
        if (!RunsCode(right) && !(isFloating && RunsCode(left) && ArgumentOrder.CallsIn(right).Any()))
        {
            return (OperandOrder.AsWritten, []);
        }

        if (isFloating)
        {
            return OfFloating(left, right);
        }

        if (left is BoundLiteral)
        {
            return (OperandOrder.AsWritten, []);
        }

        if (!IsReadLate(@operator, plan, PlaceTypeOf(left, withTarget)))
        {
            return (OperandOrder.LeftFirst, []);
        }

        var ahead = ImmutableArray.CreateBuilder<BoundNode>();
        CollectSubscripts(left, ahead);
        return (OperandOrder.LeftPlaceFirst, ahead.ToImmutable());
    }

    private static bool IsFloating(OperationPlan? plan) => plan is { OperandDestination: VBSingleType or VBDoubleType };

    private static (OperandOrder, ImmutableArray<BoundNode>) OfFloating(BoundNode left, BoundNode right)
    {
        var ahead = ImmutableArray.CreateBuilder<BoundNode>();
        CollectWaiting(left, isWaited: false, ahead);
        var ofLeft = ahead.Count;
        CollectWaiting(right, isWaited: true, ahead);
        return ofLeft > 0 || ahead is not [var only] || !IsEvaluatedFirst(only, right) ? (OperandOrder.CallsFirst, ahead.ToImmutable())
            : left is BoundLiteral ? (OperandOrder.AsWritten, [])
            : (OperandOrder.RightFirst, [only]);
    }

    // the calls of a floating-point operation made while a value of it waits, in the order they are written.
    private static void CollectWaiting(BoundNode node, bool isWaited, ImmutableArray<BoundNode>.Builder calls)
    {
        if (isWaited && (ArgumentOrder.IsCall(node) || node is BoundNew))
        {
            calls.Add(node);
            return;
        }

        switch (node)
        {
            case BoundBinary binary:
                CollectWaiting(binary.Left, isWaited, calls);
                CollectWaiting(binary.Right, isWaited || IsFloating(binary.Plan), calls);
                break;
            case BoundUnary unary:
                CollectWaiting(unary.Operand, isWaited, calls);
                break;
            case BoundCall { BoundArguments: [{ Value: { } argument }] }:
                CollectWaiting(argument, isWaited, calls);
                break;
            case BoundIndex index:
                foreach (var subscript in index.Arguments)
                {
                    CollectWaiting(subscript, isWaited, calls);
                }

                break;
        }
    }

    // whether evaluating the node evaluates the call, which is the only one in it, before anything else it reads.
    private static bool IsEvaluatedFirst(BoundNode call, BoundNode node) => node switch
    {
        _ when ReferenceEquals(call, node) => true,
        BoundBinary { Order: OperandOrder.RightFirst, Right: var right } => IsEvaluatedFirst(call, right),
        BoundBinary { Left: BoundLiteral, Right: var right } => IsEvaluatedFirst(call, right),
        BoundBinary { Order: OperandOrder.AsWritten, Left: var left } => IsEvaluatedFirst(call, left),
        BoundUnary { Operand: var operand } => IsEvaluatedFirst(call, operand),
        BoundCall { BoundArguments: [{ Value: { } argument }] } => IsEvaluatedFirst(call, argument),
        _ => false,
    };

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

    // the subscripts a place is found by, which are evaluated as it is.
    private static void CollectSubscripts(BoundNode? place, ImmutableArray<BoundNode>.Builder subscripts)
    {
        switch (place)
        {
            case BoundUnary unary:
                CollectSubscripts(unary.Operand, subscripts);
                break;
            case BoundMember member:
                CollectSubscripts(member.Owner, subscripts);
                break;
            case BoundIndex index:
                CollectSubscripts(index.Callee, subscripts);
                subscripts.AddRange(index.Arguments.Where(static subscript => subscript is not BoundLiteral));
                break;
        }
    }

    // whether evaluating the node runs code that can change what is beside it, or show when it runs: any call but one of a function that only computes.
    private static bool RunsCode(BoundNode node) => ArgumentOrder.ContainsNew(node) || ArgumentOrder.CallsIn(node).Any(static call => call is not BoundCall
    {
        Procedure: var function, BoundArguments: [{ Value: { } argument }]
    } || !IsComputed(function) || RunsCode(argument));

    // the functions of the library's Math module, but Rnd, which draws a number.
    private static readonly Lazy<FrozenSet<string>> Computed = new(static () => typeof(IStdMathModule).GetMethods()
        .Where(static method => method.Name is not (nameof(IStdMathModule.Rnd) or nameof(IStdMathModule.Randomize)))
        .Select(static method => StdLibSymbolReader.ExternalTargetOf(typeof(IStdMathModule), method)).ToFrozenSet(StringComparer.Ordinal));

    private static bool IsComputed(Symbol function)
        => function.GetProperty(SymbolProperties.ExternalTarget) is { } target && Computed.Value.Contains(target);
}
