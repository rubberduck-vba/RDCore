using RDCore.Runtime.LanguageCore.Static.Abstract;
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
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Globalization;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.2.3.2: the constant binding of a constant is the data value of its constant expression, Let-coerced to its declared type. It is known here where
// the expression is a literal, a negated or parenthesized one, or the name of another constant whose binding is known, qualified or not; and where the
// Let-coercion is to Boolean (MS-VBAL §5.5.1.2.2), to a Byte, an Integer, a Long, a LongLong, a LongPtr, a Single, a Double or a Currency from a number that
// fits it (§5.5.1.2.1, rounding to even), or to the value's own type or a Variant. A member of an Enum (MS-VBAL §5.2.3.4) is known the same way, as a Long. A name in a value is
// looked up where the constant that has the value is declared, which need not be where it is read from.
// A size needs the number alone, and not its type: the operators of a constant expression are computed for it (LengthOf), in Double.
internal static class ConstantBindings
{
    // the most constants a binding is looked for through, each naming the next: past them, the binding is not known.
    private const int Depth = 64;

    // Live: what a name means where the symbol it resolves to is of a dead #If branch (MS-VBAL §3.4), or that symbol; none when nothing is known to be dead.
    private readonly record struct Reading(ISymbolResolver Resolver, bool Computes = false, Func<Symbol, Uri, Symbol?>? Live = null);

    public static VBTypedValue? Of(StaticEvaluationContext context, Symbol? constant) => Of(new Reading(context.Resolver), constant, 0);

    // MS-VBAL §5.2.3.1.4: the length of a String * n given by a constant, "the data value referenced by its <constant-name> Let-coerced to declared type
    // Long": a fraction rounds half to even, and a String that reads as a number is that number (observed in MS-VBA).
    public static long? LengthOf(ISymbolResolver resolver, Symbol? constant, Func<Symbol, Uri, Symbol?>? live = null)
        => NumberOf(Of(new Reading(resolver, Computes: true, live), constant, 0)) is { } number ? Integral(number) : null;

    // the text a constant is given, before its declared type: none where that is no String, or is not known.
    public static string? WrittenTextOf(ISymbolResolver resolver, Symbol? constant)
    {
        var context = new Reading(resolver, Computes: true);
        var value = constant switch
        {
            VBLocalConstantSymbol { Value: { } written } local => ValueOf(context, local.ParentUri, written, 0),
            VBConstantMemberSymbol { Value: { } written } member => ValueOf(context, member.ParentUri, written, 0),
            _ => null,
        };

        return value is VBStringValue text ? (string)text.RuntimeValue.BoxedValue : null;
    }

    private static VBTypedValue? Of(Reading context, Symbol? constant, int depth) => constant switch
    {
        VBLocalConstantSymbol { Value: { } value } local => LetCoerced(context, ValueOf(context, local.ParentUri, value, depth), local.ResolvedType),
        VBConstantMemberSymbol { Value: { } value } member => LetCoerced(context, ValueOf(context, member.ParentUri, value, depth), member.ResolvedType),
        VBEnumConstMemberSymbol library when library.TryGetProperty(SymbolProperties.EnumValue, out var stated) => new VBLongValue(unchecked((int)stated)),
        VBEnumConstMemberSymbol { DeclaredValue: { } declared } member => EnumMemberValueOf(context, member.ParentUri, declared, depth),
        _ => null,
    };

    // MS-VBAL §5.2.3.4: a member of a workspace Enum is the nearest expression at or before it, Let-coerced to Long, plus how far past that member it is, or
    // that distance alone.
    private static VBTypedValue? EnumMemberValueOf(Reading context, Uri declaredIn, EnumMemberValue declared, int depth)
    {
        Int128 value = declared.Offset;
        if (declared.BaseValue is { } expression)
        {
            if (LetCoerced(context, ValueOf(context, declaredIn, expression, depth), VBLongType.TypeInfo) is not VBLongValue folded)
            {
                return null;
            }

            value += folded.Value;
        }

        return value <= int.MaxValue ? new VBLongValue((int)value) : null;
    }

    private static VBTypedValue? ValueOf(Reading context, Uri declaredIn, ExpressionNode expression, int depth) => expression switch
    {
        LiteralExpressionNode literal => literal.StaticValue,
        VBUnaryOperatorExpressionNode { Token: OperatorSymbolNames.UnaryArithmeticPrecedenceOp or OperatorSymbolNames.UnaryLetCoerceOp } parentheses
            => ValueOf(context, declaredIn, parentheses.Operand, depth),
        VBUnaryOperatorExpressionNode { Token: Tokens.NegationOp } negation => Negated(ValueOf(context, declaredIn, negation.Operand, depth), context.Computes),
        SimpleNameExpressionNode name when depth < Depth
            => Of(context, Meant(context, context.Resolver.ResolveValue(name, ScopeKind.Local, declaredIn).Symbol, declaredIn), depth + 1),
        MemberAccessExpressionNode access when depth < Depth
            => Of(context, ConstantExpressionStaticSemantics.QualifiedConstantOf(context.Resolver, declaredIn, access), depth + 1),
        VBUnaryOperatorExpressionNode { Token: Tokens.Not } complement when context.Computes
            => NumberOf(ValueOf(context, declaredIn, complement.Operand, depth)) is { } number && Integral(number) is { } bits ? new VBDoubleValue(~bits) : null,
        VBBinaryOperatorExpressionNode binary when context.Computes && ValueOf(context, declaredIn, binary.Left, depth) is { } left
            && ValueOf(context, declaredIn, binary.Right, depth) is { } right => Computed(binary.Token, left, right),
        _ => null,
    };

    private static Symbol? Meant(Reading context, Symbol? found, Uri scope) => found is not null && context.Live is { } live ? live(found, scope) : found;

    // what an operator makes of two values, as a number: its type is not the one the operator has (MS-VBAL §5.6.9), which a length has no need of.
    private static VBTypedValue? Computed(string token, VBTypedValue left, VBTypedValue right)
    {
        if (token == Tokens.ConcatOp || token == Tokens.AdditionOp && left is VBStringValue && right is VBStringValue)
        {
            return TextOf(left) is { } first && TextOf(right) is { } second ? new VBStringValue(first + second) : null;
        }

        if (left is VBStringValue && right is VBStringValue || NumberOf(left) is not { } x || NumberOf(right) is not { } y)
        {
            return null;
        }

        return token switch
        {
            Tokens.AdditionOp => new VBDoubleValue(x + y),
            Tokens.SubtractionOp => new VBDoubleValue(x - y),
            Tokens.MultiplicationOp => new VBDoubleValue(x * y),
            Tokens.DivisionOp when y != 0 => new VBDoubleValue(x / y),
            Tokens.PowerOp => new VBDoubleValue(Math.Pow(x, y)),
            Tokens.CompareEqualOp => new VBBooleanValue(x == y),
            Tokens.CompareNotEqualOp => new VBBooleanValue(x != y),
            Tokens.CompareLessThanOp => new VBBooleanValue(x < y),
            Tokens.CompareLessThanOrEqualOp => new VBBooleanValue(x <= y),
            Tokens.CompareGreaterThanOp => new VBBooleanValue(x > y),
            Tokens.CompareGreaterThanOrEqualOp => new VBBooleanValue(x >= y),
            _ when Integral(x) is { } m && Integral(y) is { } n => token switch
            {
                Tokens.IntegerDivisionOp when n != 0 => new VBDoubleValue(m / n),
                Tokens.ModuloOp when n != 0 => new VBDoubleValue(m % n),
                Tokens.And => new VBDoubleValue(m & n),
                Tokens.Or => new VBDoubleValue(m | n),
                Tokens.XOr => new VBDoubleValue(m ^ n),
                Tokens.Eqv => new VBDoubleValue(~(m ^ n)),
                Tokens.Imp => new VBDoubleValue(~m | n),
                _ => null,
            },
            _ => null,
        };
    }

    // a value as a number, as a Let-coercion to one reads it (MS-VBAL §5.5.1.2.1): a String that reads as a number is that number.
    private static double? NumberOf(VBTypedValue? value) => value switch
    {
        VBNumericTypedValue number => number.AsDouble,
        VBBooleanValue boolean => boolean.Value.StoredValue != 0 ? -1 : 0,
        VBDateValue date => date.SerialValue,
        VBStringValue text when double.TryParse((string)text.RuntimeValue.BoxedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => number,
        _ => null,
    };

    // the text of a String, or of a number.
    private static string? TextOf(VBTypedValue value) => value switch
    {
        VBStringValue text => (string)text.RuntimeValue.BoxedValue,
        VBNumericTypedValue number => number.AsDouble.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };

    private static long? Integral(double number)
        => Math.Round(number, MidpointRounding.ToEven) is >= long.MinValue and < 9.2233720368547758E18 and var rounded ? (long)rounded : null;

    // the negation of a number is of its type, where the type holds it.
    private static VBTypedValue? Negated(VBTypedValue? value, bool computes) => value switch
    {
        _ when computes => NumberOf(value) is { } read ? new VBDoubleValue(-read) : null,
        VBNumericTypedValue number => LetCoerced(-number.AsDouble, number.TypeInfo),
        _ => null,
    };

    // a constant declared with no As clause and no type character has the declared type of its constant expression, the type of the value (MS-VBAL §5.2.3.2).
    private static VBTypedValue? LetCoerced(Reading context, VBTypedValue? value, VBType? type) => (value, type) switch
    {
        (_, VBEnumType) => LetCoerced(context, value, VBLongType.TypeInfo),
        (null, _) => null,
        (_, null or VBUnknownType or VBVariantType) => value,
        // a String and a Date come before the numbers' arms, which know neither. A length reads the number of a Date alone, so it stays a number.
        (_, VBStringType) when context.Computes => TextOf(value) is { } text ? new VBStringValue(text) : null,
        (_, VBDateType) when context.Computes => NumberOf(value) is { } serial ? new VBDoubleValue(serial) : null,
        (VBBooleanValue, VBBooleanType) => value,
        (VBNumericTypedValue number, VBBooleanType) => new VBBooleanValue(number.AsDouble != 0),
        (_, VBBooleanType) when context.Computes => NumberOf(value) is { } truth ? new VBBooleanValue(truth != 0) : null,
        // MS-VBAL §5.5.1.2.2: True is 255 as a Byte.
        (VBBooleanValue, VBByteType) when context.Computes => new VBByteValue(NumberOf(value) == 0 ? byte.MinValue : byte.MaxValue),
        (VBNumericTypedValue number, _) => LetCoerced(number.AsDouble, type),
        _ when value.TypeInfo.Name == type.Name => value,
        (not VBNumericTypedValue, _) when context.Computes && NumberOf(value) is { } read => LetCoerced(read, type),
        _ => null,
    };

    private static VBTypedValue? LetCoerced(double number, VBType type)
    {
        var integral = Math.Round(number, MidpointRounding.ToEven);
        return type switch
        {
            VBByteType when integral is >= byte.MinValue and <= byte.MaxValue => new VBByteValue((byte)integral),
            VBIntegerType when integral is >= short.MinValue and <= short.MaxValue => new VBIntegerValue((short)integral),
            VBLongType when integral is >= int.MinValue and <= int.MaxValue => new VBLongValue((int)integral),
            VBLongLongType when integral is >= long.MinValue and < 9.2233720368547758E18 => new VBLongLongValue((long)integral),
            VBSingleType when Math.Abs(number) <= float.MaxValue => new VBSingleValue((float)number),
            VBDoubleType => new VBDoubleValue(number),
            VBCurrencyType when Math.Abs(number) < 9E14 => new VBCurrencyValue(Math.Round((decimal)number, 4, MidpointRounding.ToEven)),
            _ => null,
        };
    }
}
