using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Numerics;
using RDCore.Runtime.Semantics.Operators;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Types;
using System.Runtime.CompilerServices;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Compiled;

/// <summary>
/// The value of a <c>Single</c>, <c>Double</c> or <c>Date</c> operation as MS-VBA computes it, in the 80-bit extended format, before it is stored
/// (<strong>MS-VBAL §5.6.9.3</strong>): what compiled code computes an extended intermediate in, as the interpreter does (its <c>ExtendedIntermediates</c>).
/// </summary>
/// <remarks>
/// <para>
/// A value that is a <c>Double</c> exactly - which every operand of a <c>Single</c>, <c>Double</c> or <c>Date</c> operation is, and every integer up to
/// 2<sup>53</sup> - is kept as one, and an operation of two of them is computed in <c>Double</c> when its result is exact: the extended format would compute
/// the same value, which rounds to itself where it is stored. An operation whose result is not exact, or is past the range or the precision a
/// <c>Double</c> holds exactly, is computed in the extended format (<see cref="Float80"/>), and so is everything computed from it.
/// </para>
/// <para>
/// A sum, a difference or a product of two of them that is not exact is kept as the <c>Double</c> nearest it and the error of that <c>Double</c>, which
/// add up to it exactly (Knuth's two-sum, the fused multiply-add). Its value is that sum rounded to the 64 bits of the extended format, and stored as a
/// <c>Double</c> or a <c>Date</c> it is rounded a second time, to 53 bits: that gives the nearest <c>Double</c> unless the first rounding lands on a
/// midpoint between two <c>Double</c>s, which the second rounds to even. So it is stored as the nearest <c>Double</c> when the result is farther from such
/// a midpoint than the first rounding can move it, and that <c>Double</c> is a normal number whose neighbors are as far from it on either side (no power
/// of two); any other store, and anything computed from it, goes through the extended format.
/// </para>
/// <para>
/// The exceptions the operations signal are pending until the value is stored, as they are of an x87's: storing it then raises the error they are.
/// </para>
/// </remarks>
public readonly struct Extended
{
    // 2^-968: past this, the error of a product or the remainder of a quotient may be no Double, and an exact result is not told from an inexact one.
    private const double LeastCheckedMagnitude = 4.0083367200179456e-292;

    // 2^53: every integer of this magnitude or less is a Double.
    private const long GreatestExactInteger = 1L << 53;

    // the biased exponents of the Doubles a sum of the nearest Double and its error is stored as without the extended format: 2^-968 (whose half unit is
    // a normal Double) to under 2^1023.
    private const int LeastStoredExponent = 55;
    private const int GreatestStoredExponent = 2045;

    private const long FractionBits = (1L << 52) - 1;

    // a value is one of three: a Double exactly (_isDouble); the sum of a Double and its error, which is not zero (_low); or a value of the extended format.
    private readonly double _double;
    private readonly double _low;
    private readonly Float80 _value;
    private readonly bool _isDouble;
    private readonly FloatingPointExceptions _pending;

    private Extended(double value, FloatingPointExceptions pending)
    {
        _double = value;
        _isDouble = true;
        _pending = pending;
    }

    private Extended(double nearest, double error, FloatingPointExceptions pending)
    {
        _double = nearest;
        _low = error;
        _pending = pending;
    }

    private Extended(Float80 value, FloatingPointExceptions pending)
    {
        _value = value;
        _pending = pending;
    }

    // the value, in the extended format: the sum of a Double and its error rounded to 64 bits, as the operation that gave them would have.
    private Float80 Wide => _isDouble ? Float80.FromDouble(_double) : _low != 0 ? WideSum(_double, _low) : _value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Float80 WideSum(double nearest, double error) => Float80.Add(Float80.FromDouble(nearest), Float80.FromDouble(error), out _);

    /// <summary>
    /// The value of a payload of an integral kind, exactly: a <c>Currency</c> is its ten-thousandths divided by 10,000, rounded once.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended OfIntegral(ScalarKind kind, long value)
        => kind is not ScalarKind.Currency && value is >= -GreatestExactInteger and <= GreatestExactInteger
            ? new Extended(value, FloatingPointExceptions.None)
            : OfIntegralWide(kind, value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Extended OfIntegralWide(ScalarKind kind, long value)
        => new(kind is ScalarKind.Currency ? Float80.FromCurrency(value) : Float80.FromInt64(value), FloatingPointExceptions.None);

    /// <summary>The value of a payload of a floating-point kind, exactly.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended OfFloating(double value)
        => double.IsFinite(value) ? new Extended(value, FloatingPointExceptions.None) : new Extended(Float80.FromDouble(value), FloatingPointExceptions.None);

    /// <summary><c>left + right</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended Add(Extended left, Extended right)
    {
        if (left._isDouble && right._isDouble)
        {
            // Knuth's two-sum: the error of the rounded sum, which is exact when it is zero. It is not a number only when one of its operations overflowed.
            var sum = left._double + right._double;
            var virtualRight = sum - left._double;
            var error = (left._double - (sum - virtualRight)) + (right._double - virtualRight);
            if (double.IsFinite(sum) && double.IsFinite(error))
            {
                return error == 0 ? new Extended(sum, left._pending | right._pending) : new Extended(sum, error, left._pending | right._pending);
            }
        }

        return AddWide(left, right);
    }

    /// <summary><c>left - right</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended Subtract(Extended left, Extended right)
    {
        if (left._isDouble && right._isDouble)
        {
            // the two-sum of left and -right: the rounded difference and its error.
            var negated = -right._double;
            var difference = left._double + negated;
            var virtualRight = difference - left._double;
            var error = (left._double - (difference - virtualRight)) + (negated - virtualRight);
            if (double.IsFinite(difference) && double.IsFinite(error))
            {
                return error == 0 ? new Extended(difference, left._pending | right._pending)
                    : new Extended(difference, error, left._pending | right._pending);
            }
        }

        return SubtractWide(left, right);
    }

    /// <summary><c>left * right</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended Multiply(Extended left, Extended right)
    {
        if (left._isDouble && right._isDouble)
        {
            var product = left._double * right._double;
            if (product == 0 ? left._double == 0 || right._double == 0 : double.IsFinite(product) && Math.Abs(product) >= LeastCheckedMagnitude)
            {
                // the error of the rounded product, exactly: a Double at this magnitude.
                var error = product == 0 ? 0 : Math.FusedMultiplyAdd(left._double, right._double, -product);
                return error == 0 ? new Extended(product, left._pending | right._pending) : new Extended(product, error, left._pending | right._pending);
            }
        }

        return MultiplyWide(left, right);
    }

    /// <summary><c>left / right</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended Divide(Extended left, Extended right)
    {
        if (left._isDouble && right._isDouble && right._double != 0)
        {
            var quotient = left._double / right._double;
            if (quotient == 0 ? left._double == 0
                : double.IsFinite(quotient) && Math.Abs(quotient) >= LeastCheckedMagnitude && Math.Abs(left._double) >= LeastCheckedMagnitude
                    && Math.FusedMultiplyAdd(-quotient, right._double, left._double) == 0)
            {
                return new Extended(quotient, left._pending | right._pending);
            }
        }

        return DivideWide(left, right);
    }

    /// <summary>
    /// <c>left + right</c> of two values that are <c>Double</c>s exactly, stored as a <c>Double</c> or a <c>Date</c>'s serial
    /// (<strong>MS-VBAL §5.6.9.3</strong>). <see langword="true"/> with <paramref name="stored"/> the <c>Double</c> nearest the sum, when the sum is
    /// exact or the extended format's two roundings (to 64 bits, then to a <c>Double</c>) give that same <c>Double</c>, as <see cref="Add"/> and
    /// <see cref="ToFloating"/> store it. <see langword="false"/> when the sum is not finite or may round to the other neighbour, and the sum is to be
    /// computed in the extended format (<see cref="Add"/>). Not for a <c>Single</c>, which the second rounding takes to 24 bits.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryAddStored(double left, double right, out double stored)
    {
        // Knuth's two-sum, as Add computes it: the nearest Double and its error. The error of a sum that is not finite is NaN, which passes neither test.
        stored = left + right;
        var virtualRight = stored - left;
        var error = (left - (stored - virtualRight)) + (right - virtualRight);
        return error == 0 || IsStoredAsNearest(stored, error);
    }

    /// <summary>
    /// <c>left - right</c>, as <see cref="TryAddStored"/> stores the sum of <c>left</c> and <c>-right</c>, which is how <see cref="Subtract"/> computes it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TrySubtractStored(double left, double right, out double stored) => TryAddStored(left, -right, out stored);

    /// <summary>
    /// <c>left * right</c>, as <see cref="TryAddStored"/> stores a sum: of a finite product of a magnitude its error is a <c>Double</c> at.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryMultiplyStored(double left, double right, out double stored)
    {
        stored = left * right;
        if (stored == 0)
        {
            return left == 0 || right == 0;
        }

        if (!double.IsFinite(stored) || Math.Abs(stored) < LeastCheckedMagnitude)
        {
            return false;
        }

        var error = Math.FusedMultiplyAdd(left, right, -stored);
        return error == 0 || IsStoredAsNearest(stored, error);
    }

    /// <summary>
    /// <c>left / right</c>, as <see cref="TryAddStored"/> stores a sum: of a finite quotient of a magnitude its remainder is a <c>Double</c> at.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryDivideStored(double left, double right, out double stored)
    {
        stored = right == 0 ? 0 : left / right;
        if (stored == 0)
        {
            return right != 0 && left == 0;
        }

        if (!double.IsFinite(stored) || Math.Abs(stored) < LeastCheckedMagnitude || Math.Abs(left) < LeastCheckedMagnitude)
        {
            return false;
        }

        // the remainder is exact; the error is the remainder divided by right, which its rounding moves by 2^-53 of itself: far less than what
        // IsStoredAsNearest leaves between the error and the midpoint.
        var remainder = Math.FusedMultiplyAdd(-stored, right, left);
        return remainder == 0 || IsStoredAsNearest(stored, remainder / right);
    }

    /// <summary><c>-operand</c>, which signals nothing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended Negate(Extended operand)
        => operand._isDouble ? new Extended(-operand._double, operand._pending)
            : operand._low != 0 ? new Extended(-operand._double, -operand._low, operand._pending)
            : new Extended(operand._value.Negate(), operand._pending);

    /// <summary>
    /// <c>Abs</c>, <c>Int</c>, <c>Fix</c>, <c>CDbl</c> or <c>CSng</c> of an extended value, computed on its 80 bits as MS-VBA computes them
    /// (<strong>MS-VBAL §6.1.2.10.1.1</strong>, <strong>§6.1.2.3.1.18</strong>, <strong>§6.1.2.3.1.16</strong>, <strong>§6.1.2.3.1.5</strong>,
    /// <strong>§6.1.2.3.1.11</strong>): <c>CDbl</c> and <c>CSng</c> round it to their type.
    /// </summary>
    /// <param name="function">The function, by the key its implementation is found by (<c>IStdConversionModule.Int/1</c>).</param>
    /// <param name="argument">The value it is given.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Extended Apply(string function, Extended argument)
    {
        var applied = ExtendedIntermediates.Apply(function, argument.AsWide(ScalarKind.Double))!.Value;
        return new Extended(applied.Value, applied.Pending);
    }

    /// <summary>
    /// <c>Sgn</c> of an extended value (<strong>MS-VBAL §6.1.2.10.1.8</strong>): -1, 0 or 1, the sign of its 80 bits as MS-VBA gives it, so a product too
    /// small for a <c>Double</c> is not 0. The value is not stored. An error the value holds pending, or a NaN (an invalid operation), is the status it
    /// returns.
    /// </summary>
    /// <param name="value">The value it is given.</param>
    /// <param name="result">The sign; 0 when the status is an error.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static PayloadStatus Sign(Extended value, out long result)
    {
        var sign = ExtendedIntermediates.SignOf(new WideValue(value.Wide, VBDoubleType.TypeInfo, value._pending), out var error);
        result = sign?.Integral ?? 0;
        return error switch
        {
            null => PayloadStatus.Ok,
            VBRuntimeErrorId.DivisionByZero => PayloadStatus.DivisionByZero,
            _ => PayloadStatus.Overflow,
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Extended AddWide(Extended left, Extended right)
        => new(Float80.Add(left.Wide, right.Wide, out var raised), left._pending | right._pending | raised);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Extended SubtractWide(Extended left, Extended right)
        => new(Float80.Subtract(left.Wide, right.Wide, out var raised), left._pending | right._pending | raised);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Extended MultiplyWide(Extended left, Extended right)
        => new(Float80.Multiply(left.Wide, right.Wide, out var raised), left._pending | right._pending | raised);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Extended DivideWide(Extended left, Extended right)
        => new(Float80.Divide(left.Wide, right.Wide, out var raised), left._pending | right._pending | raised);

    /// <summary>
    /// The value converted to a floating-point kind - stored as it, when that is the type of its expression: rounded to a <c>Double</c> or a
    /// <c>Single</c>, or a <c>Date</c>'s serial. What is pending, or the rounding signals, is the error it raises.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PayloadStatus ToFloating(Extended value, ScalarKind kind, out double result)
    {
        if (value._pending is FloatingPointExceptions.None
            && (value._isDouble || value._low != 0 && kind is not ScalarKind.Single && IsStoredAsNearest(value._double, value._low)))
        {
            result = value._double;
            switch (kind)
            {
                case ScalarKind.Double:
                    return PayloadStatus.Ok;
                case ScalarKind.Date when VBDateType.IsValidSerial(result):
                    return PayloadStatus.Ok;
                case ScalarKind.Single when IsSingleExact(result):
                    result = (float)result;
                    return PayloadStatus.Ok;
            }
        }

        return Converted(value, kind, out _, out result);
    }

    // whether the sum of nearest (the Double nearest an operation's result) and its error, rounded to the 64 bits of the extended format and then to a
    // Double, is nearest. The Doubles either side of nearest are a unit u from it, and the midpoints a half unit; the result is within a half unit of
    // nearest, and the first rounding moves it by u / 2^12 at most. So a result more than twice that from the midpoint (|error| < u/2 - u/2^11) is rounded
    // to a value on nearest's side of it, which the second rounding takes to nearest. A power of two has a unit under it half the one over it, and is told
    // apart; so are values whose half unit is not a normal Double, and those whose rounding to 64 bits may reach past the greatest Double.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStoredAsNearest(double nearest, double error)
    {
        var bits = BitConverter.DoubleToInt64Bits(nearest) & long.MaxValue;
        var exponent = (int)(bits >> 52);
        if (exponent is < LeastStoredExponent or > GreatestStoredExponent || (bits & FractionBits) == 0)
        {
            return false;
        }

        // half a unit of nearest, 2^(exponent - 1076): a Double whose biased exponent is exponent - 53, and its product with 1 - 2^-10 exact.
        var halfUnit = BitConverter.Int64BitsToDouble((long)(exponent - 53) << 52);
        return Math.Abs(error) < halfUnit * (1 - 1.0 / 1024);
    }

    /// <summary>
    /// The value converted to an integral kind (<strong>MS-VBAL §5.5.1.2.1</strong>): rounded to the nearest whole number, ties to even, and a
    /// <c>Currency</c>'s ten-thousandths so. What is no number, or is past the range of the kind, is an overflow.
    /// </summary>
    public static PayloadStatus ToIntegral(Extended value, ScalarKind kind, out long result) => Converted(value, kind, out result, out _);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PayloadStatus Converted(Extended value, ScalarKind kind, out long integral, out double floating)
    {
        (integral, floating) = (0, 0);
        var converted = ExtendedIntermediates.Convert(new WideValue(value.Wide, VBDoubleType.TypeInfo, value._pending), ScalarKinds.TypeOf(kind), out var error);
        if (error is { } raised)
        {
            // what IEEE 754 arithmetic made of the value, of a Single or a Double: what a Let of a variable of the kind assigns before raising the error.
            if (converted is { } ieee)
            {
                (integral, floating) = (ieee.Integral, ieee.Floating);
            }

            return raised is VBRuntimeErrorId.DivisionByZero ? PayloadStatus.DivisionByZero : PayloadStatus.Overflow;
        }

        if (converted is not { } payload)
        {
            return PayloadStatus.Decline;
        }

        (integral, floating) = (payload.Integral, payload.Floating);
        return PayloadStatus.Ok;
    }

    /// <summary>
    /// A comparison of two values of a floating-point effective type (<strong>MS-VBAL §5.6.9.5</strong>): each rounded to that type's precision - not its
    /// range - and a NaN, ordered with nothing, an invalid operation. What is pending is the error it raises.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PayloadStatus Compare(ComparisonOperator @operator, Extended left, Extended right, ScalarKind effective, out bool result)
    {
        if (left._isDouble && right._isDouble && (left._pending | right._pending) is FloatingPointExceptions.None
            && (effective is not ScalarKind.Single || IsSingleExact(left._double) && IsSingleExact(right._double)))
        {
            result = effective is ScalarKind.Single
                ? PayloadOperations.Compare(@operator, (double)(float)left._double, (float)right._double)
                : PayloadOperations.Compare(@operator, left._double, right._double);
            return PayloadStatus.Ok;
        }

        return CompareWide(@operator, left, right, effective, out result);
    }

    // 2^-126, the least normal Single.
    private const double LeastNormalSingle = 1.1754943508222875e-38;

    // a value whose rounding to a Single's precision is its conversion to a Single: zero, or in the range of a normal Single.
    private static bool IsSingleExact(double value) => value == 0 || Math.Abs(value) >= LeastNormalSingle && Math.Abs(value) <= float.MaxValue;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PayloadStatus CompareWide(ComparisonOperator @operator, Extended left, Extended right, ScalarKind effective, out bool result)
    {
        result = false;
        var type = ScalarKinds.TypeOf(effective);
        var compared = ExtendedIntermediates.Compare(TokenOf(@operator), new WideValue(left.Wide, type, left._pending), new WideValue(right.Wide, type, right._pending),
            type, out var error);
        if (error is { } raised)
        {
            return raised is VBRuntimeErrorId.DivisionByZero ? PayloadStatus.DivisionByZero : PayloadStatus.Overflow;
        }

        if (compared is not { } isTrue)
        {
            return PayloadStatus.Decline;
        }

        result = isTrue;
        return PayloadStatus.Ok;
    }

    private static string TokenOf(ComparisonOperator @operator) => VariantOperators.TokenOf(VariantOperators.OperatorOf(@operator));

    /// <summary>The value, as the interpreter computes with it: what a test compares the two with.</summary>
    internal WideValue AsWide(ScalarKind type) => new(Wide, ScalarKinds.TypeOf(type), _pending);
}
