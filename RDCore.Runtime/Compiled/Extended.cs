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
/// A value of the extended format is the sum of two <c>Double</c>s: the <c>Double</c> nearest it, and what is left, which has 12 bits at most. It is kept so
/// when its magnitude is from 2<sup>-900</sup> to 2<sup>1023</sup>, or when nothing is left, and as a <see cref="Float80"/> otherwise. An operation of two
/// such values is computed in <c>Double</c>, with the errors of its own roundings (Knuth's two-sum, the fused multiply-add), then rounded to the 64 bits of
/// the extended format, as an x87 rounds it. When the errors left do not tell which way it rounds, and when its result is out of that range, the operation
/// is computed by <see cref="Float80"/>, from the same two values.
/// </para>
/// <para>
/// Stored as a <c>Double</c> or a <c>Date</c>, the value is rounded a second time, to 53 bits: that is the first of the two <c>Double</c>s.
/// </para>
/// <para>
/// The exceptions the operations signal are pending until the value is stored, as they are of an x87's: storing it then raises the error they are.
/// </para>
/// </remarks>
public readonly struct Extended
{
    // 2^-968: past this, the error of a product or the remainder of a quotient may be no Double, and an exact result is not told from an inexact one.
    private const double LeastCheckedMagnitude = 4.0083367200179456e-292;

    // the biased exponent of 2^-900, and 2^-900 itself: under this, an inexact result is the extended format's to compute. A product of two values of 64
    // bits has an error of its error that is a Double down to there.
    private const int LeastPairExponent = 123;
    private const double LeastPairMagnitude = 1.1830521861667747e-271;

    // 2^53: every integer of this magnitude or less is a Double.
    private const long GreatestExactInteger = 1L << 53;

    // 2^52: every half of an odd integer under this is a Double.
    private const double GreatestHalves = 1L << 52;

    // the biased exponents of the Doubles a sum of the nearest Double and its error is stored as without the extended format: 2^-968 (whose half unit is
    // a normal Double) to under 2^1023.
    private const int LeastStoredExponent = 55;
    private const int GreatestStoredExponent = 2045;

    // 2^1023, the greatest magnitude of a pair, and 2^-102, the bound on the error of a quotient, as a part of it.
    private const double GreatestPairMagnitude = 8.98846567431158e307;
    private const double QuotientBound = 1.9721522630525295e-31;

    private const long FractionBits = (1L << 52) - 1;

    // the value: the Double nearest it and what is left of it, which add up to it; or, when it is wide, the encoding of a Float80 (the bits of its
    // significand, and of its sign and exponent), which a Double of each holds so that the structure has 24 bytes.
    private readonly double _high;
    private readonly double _low;
    private readonly FloatingPointExceptions _pending;
    private readonly bool _isWide;

    private Extended(double high, double low, FloatingPointExceptions pending)
    {
        _high = high;
        _low = low;
        _pending = pending;
    }

    private Extended(Float80 value, FloatingPointExceptions pending)
    {
        _high = BitConverter.UInt64BitsToDouble(value.Significand);
        _low = BitConverter.UInt64BitsToDouble(value.SignAndExponent);
        _pending = pending;
        _isWide = true;
    }

    // a value the extended format computed: the two Doubles that add up to it, when it has them.
    private static Extended Of(Float80 value, FloatingPointExceptions pending)
    {
        var high = value.ToDouble(out _);
        if (double.IsFinite(high))
        {
            var left = Float80.Subtract(value, Float80.FromDouble(high), out _);
            if (left.IsZero || Math.Abs(high) is >= LeastPairMagnitude and <= GreatestPairMagnitude)
            {
                return new Extended(high, left.ToDouble(out _), pending);
            }
        }

        return new Extended(value, pending);
    }

    // the value, in the extended format.
    private Float80 Wide => _isWide
        ? new Float80((ushort)BitConverter.DoubleToUInt64Bits(_low), BitConverter.DoubleToUInt64Bits(_high))
        : _low == 0 ? Float80.FromDouble(_high) : Float80.Add(Float80.FromDouble(_high), Float80.FromDouble(_low), out _);

    // nearest + error + what is under rest, rounded to the 64 bits of the extended format, then to the Double nearest that (high) and what is left (low).
    // nearest is the Double nearest nearest + error; rest is 0 when nothing is left out. False when the rounding is not certain, or out of range.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryRound(double nearest, double error, double rest, out double high, out double low)
    {
        (high, low) = (nearest, 0);
        if (error == 0 && rest == 0)
        {
            return double.IsFinite(nearest);
        }

        var bits = BitConverter.DoubleToInt64Bits(nearest) & long.MaxValue;
        var exponent = (int)(bits >> 52);
        if (exponent is < LeastPairExponent or > GreatestStoredExponent)
        {
            return false;
        }

        // a power of two has a unit under it half the one over it: the sign of the error says the side, when rest can't change it.
        if ((bits & FractionBits) == 0)
        {
            if (Math.Abs(error) <= 2 * rest)
            {
                return false;
            }

            exponent -= error < 0 == nearest < 0 ? 0 : 1;
        }

        // the unit of the 64th bit, and 3 * 2^51 of them: a Double that large has that unit, so adding it to the error rounds the error to a whole number
        // of units, ties to even - and nearest is an even number of them.
        var unit = BitConverter.Int64BitsToDouble((long)(exponent - 63) << 52);
        var anchor = unit * (3L << 51);
        var rounded = (error + anchor) - anchor;
        if (rest != 0 && !(Math.Abs(error - rounded) + rest < unit * (0.5 - 1.0 / (1 << 21))))
        {
            return false;
        }

        high = nearest + rounded;
        low = rounded - (high - nearest);
        return true;
    }

    // Knuth's two-sum: the Double nearest left + right, and its error, exactly.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (double Sum, double Error) SumOf(double left, double right)
    {
        var sum = left + right;
        var virtualRight = sum - left;
        return (sum, (left - (sum - virtualRight)) + (right - virtualRight));
    }

    // whether nothing is left of either under the Double nearest it.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AreDoubles(Extended left, Extended right) => !left._isWide && !right._isWide && left._low == 0 && right._low == 0;

    /// <summary>
    /// The value of a payload of an integral kind, exactly: a <c>Currency</c> is its ten-thousandths divided by 10,000, rounded once.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended OfIntegral(ScalarKind kind, long value)
        => kind is not ScalarKind.Currency && value is >= -GreatestExactInteger and <= GreatestExactInteger
            ? new Extended(value, 0, FloatingPointExceptions.None)
            : OfScaledOrLarge(kind, value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Extended OfScaledOrLarge(ScalarKind kind, long value)
        => kind is not ScalarKind.Currency ? Of(Float80.FromInt64(value), FloatingPointExceptions.None)
            : value is >= -GreatestExactInteger and <= GreatestExactInteger
                ? Divide(new Extended(value, 0, FloatingPointExceptions.None), new Extended(ScalarPayload.CurrencyScale, 0, FloatingPointExceptions.None))
                : Of(Float80.FromCurrency(value), FloatingPointExceptions.None);

    /// <summary>The value of a payload of a floating-point kind, exactly.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended OfFloating(double value)
        => double.IsFinite(value) ? new Extended(value, 0, FloatingPointExceptions.None) : new Extended(Float80.FromDouble(value), FloatingPointExceptions.None);

    /// <summary><c>left + right</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended Add(Extended left, Extended right)
    {
        // two Doubles whose result is one need none of the work below.
        if (AreDoubles(left, right))
        {
            var (exact, missed) = SumOf(left._high, right._high);
            if (missed == 0)
            {
                return new Extended(exact, 0, left._pending | right._pending);
            }
        }

        if (left._isWide || right._isWide)
        {
            return AddWide(left, right);
        }

        // every sum is exact: the three errors are all there is left out.
        var (sum, error) = SumOf(left._high, right._high);
        var rest = 0.0;
        if (left._low != 0 || right._low != 0)
        {
            var (lows, lowsError) = SumOf(left._low, right._low);
            (error, var errorsError) = SumOf(error, lows);
            (sum, error) = SumOf(sum, error);
            rest = Math.Abs(lowsError) + Math.Abs(errorsError);
        }

        return TryRound(sum, error, rest, out var high, out var low) ? new Extended(high, low, left._pending | right._pending) : AddWide(left, right);
    }

    /// <summary>
    /// <c>left - right</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended Subtract(Extended left, Extended right) => left._isWide || right._isWide ? SubtractWide(left, right) : Add(left, Negate(right));

    /// <summary><c>left * right</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended Multiply(Extended left, Extended right)
    {
        // two Doubles whose result is one need none of the work below.
        if (AreDoubles(left, right))
        {
            var exact = left._high * right._high;
            if (double.IsFinite(exact) && Math.Abs(exact) >= LeastPairMagnitude && Math.FusedMultiplyAdd(left._high, right._high, -exact) == 0)
            {
                return new Extended(exact, 0, left._pending | right._pending);
            }
        }

        if (left._isWide || right._isWide)
        {
            return MultiplyWide(left, right);
        }

        var product = left._high * right._high;
        if (left._high == 0 || right._high == 0)
        {
            return new Extended(product, 0, left._pending | right._pending);
        }

        if (!double.IsFinite(product) || Math.Abs(product) < LeastPairMagnitude)
        {
            return MultiplyWide(left, right);
        }

        // the product of the nearest Doubles and its error; then those of each with what is left of the other, and of what is left, which is exact.
        var error = Math.FusedMultiplyAdd(left._high, right._high, -product);
        var rest = 0.0;
        if (left._low != 0 || right._low != 0)
        {
            var leftCross = left._low * right._high;
            var rightCross = left._high * right._low;
            var (crosses, crossesError) = SumOf(leftCross, rightCross);
            (error, var errorsError) = SumOf(error, crosses);
            rest = Math.Abs(crossesError) + Math.Abs(errorsError) + Math.Abs(Math.FusedMultiplyAdd(left._low, right._high, -leftCross))
                + Math.Abs(Math.FusedMultiplyAdd(left._high, right._low, -rightCross)) + Math.Abs(left._low * right._low);
            var nearest = product + error;
            (product, error) = (nearest, error - (nearest - product));
        }

        return TryRound(product, error, rest, out var high, out var low) ? new Extended(high, low, left._pending | right._pending) : MultiplyWide(left, right);
    }

    /// <summary><c>left / right</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Extended Divide(Extended left, Extended right)
    {
        if (left._isWide || right._isWide || right._high == 0)
        {
            return DivideWide(left, right);
        }

        var quotient = left._high / right._high;
        if (left._high == 0)
        {
            return new Extended(quotient, 0, left._pending | right._pending);
        }

        if (!double.IsFinite(quotient) || Math.Abs(quotient) < LeastPairMagnitude || Math.Abs(left._high) < LeastPairMagnitude)
        {
            return DivideWide(left, right);
        }

        // the remainder is exact when nothing is left of either. The quotient's error is the remainder divided by right, within 2^-102 of the quotient.
        var remainder = Math.FusedMultiplyAdd(-quotient, right._high, left._high);
        if (left._low != 0 || right._low != 0)
        {
            remainder = Math.FusedMultiplyAdd(-quotient, right._low, remainder + left._low);
        }
        else if (remainder == 0)
        {
            return new Extended(quotient, 0, left._pending | right._pending);
        }

        var correction = remainder / right._high;
        var nearest = quotient + correction;
        return TryRound(nearest, correction - (nearest - quotient), Math.Abs(quotient) * QuotientBound, out var high, out var low)
            ? new Extended(high, low, left._pending | right._pending)
            : DivideWide(left, right);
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
        (stored, var error) = SumOf(left, right);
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
    /// <param name="left">The multiplicand.</param>
    /// <param name="right">The multiplier.</param>
    /// <param name="stored">The <c>Double</c> nearest the product, which is what is stored when the result is <see langword="true"/>.</param>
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
    /// <param name="left">The dividend.</param>
    /// <param name="right">The divisor.</param>
    /// <param name="stored">The <c>Double</c> nearest the quotient, which is what is stored when the result is <see langword="true"/>.</param>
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
        => operand._isWide ? new Extended(operand.Wide.Negate(), operand._pending) : new Extended(-operand._high, -operand._low, operand._pending);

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
        if (!argument._isWide)
        {
            if (function == ExtendedIntermediates.IntFunction && Math.Abs(argument._high) < GreatestHalves)
            {
                return Floor(argument);
            }

            if (function == ExtendedIntermediates.FixFunction && Math.Abs(argument._high) < GreatestHalves)
            {
                return argument._high < 0 ? Negate(Floor(Negate(argument))) : Floor(argument);
            }

            if (function == ExtendedIntermediates.CDblFunction)
            {
                return new Extended(argument._high, 0, argument._pending);
            }

            if (function == ExtendedIntermediates.AbsFunction)
            {
                return new Extended(Math.Abs(argument._high), argument._high < 0 ? -argument._low : argument._low, argument._pending);
            }
        }

        var applied = ExtendedIntermediates.Apply(function, argument.AsWide(ScalarKind.Double))!.Value;
        return Of(applied.Value, applied.Pending);
    }

    // the greatest integer that is not greater: every integer under 2^52 is a Double, so the value is on the side of it the Double nearest it is on, or that
    // Double is the integer and what is left says the side.
    private static Extended Floor(Extended value)
    {
        var floor = Math.Floor(value._high);
        return new Extended(floor == value._high && value._low < 0 ? floor - 1 : floor, 0, value._pending);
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
        => Of(Float80.Add(left.Wide, right.Wide, out var raised), left._pending | right._pending | raised);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Extended SubtractWide(Extended left, Extended right)
        => Of(Float80.Subtract(left.Wide, right.Wide, out var raised), left._pending | right._pending | raised);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Extended MultiplyWide(Extended left, Extended right)
        => Of(Float80.Multiply(left.Wide, right.Wide, out var raised), left._pending | right._pending | raised);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Extended DivideWide(Extended left, Extended right)
        => Of(Float80.Divide(left.Wide, right.Wide, out var raised), left._pending | right._pending | raised);

    /// <summary>
    /// The value converted to a floating-point kind - stored as it, when that is the type of its expression: rounded to a <c>Double</c> or a
    /// <c>Single</c>, or a <c>Date</c>'s serial. What is pending, or the rounding signals, is the error it raises.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PayloadStatus ToFloating(Extended value, ScalarKind kind, out double result)
    {
        if (value._pending is FloatingPointExceptions.None && !value._isWide)
        {
            result = value._high;
            switch (kind)
            {
                case ScalarKind.Double:
                    return PayloadStatus.Ok;
                case ScalarKind.Date when VBDateType.IsValidSerial(result):
                    return PayloadStatus.Ok;
                case ScalarKind.Single when RoundsAsASingle(value):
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
    public static PayloadStatus ToIntegral(Extended value, ScalarKind kind, out long result)
    {
        if (value._pending is FloatingPointExceptions.None && !value._isWide && (kind is ScalarKind.Currency || PayloadOperations.IsWholeKind(kind)))
        {
            var scaled = kind is ScalarKind.Currency ? Multiply(value, new Extended(ScalarPayload.CurrencyScale, 0, FloatingPointExceptions.None)) : value;
            if (!scaled._isWide && Math.Abs(scaled._high) < GreatestHalves)
            {
                // the value rounds to the integer the Double nearest it rounds to, unless that Double is half-way between two and something is left.
                var nearest = Math.Round(scaled._high);
                if ((scaled._low == 0 || Math.Abs(scaled._high - nearest) != 0.5) && (kind is ScalarKind.Currency || PayloadOperations.IsInRange(kind, (long)nearest)))
                {
                    result = (long)nearest;
                    return PayloadStatus.Ok;
                }
            }
        }

        return Converted(value, kind, out result, out _);
    }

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
        if (!left._isWide && !right._isWide && (left._pending | right._pending) is FloatingPointExceptions.None
            && (effective is not ScalarKind.Single || RoundsAsASingle(left) && RoundsAsASingle(right)))
        {
            result = effective is ScalarKind.Single
                ? PayloadOperations.Compare(@operator, (double)(float)left._high, (float)right._high)
                : PayloadOperations.Compare(@operator, left._high, right._high);
            return PayloadStatus.Ok;
        }

        return CompareWide(@operator, left, right, effective, out result);
    }

    // 2^-126, the least normal Single.
    private const double LeastNormalSingle = 1.1754943508222875e-38;

    // a value whose rounding to a Single's precision is the conversion to a Single of the Double nearest it: zero, or in the range of a normal Single - and,
    // when something is left of it, not half-way between two Singles, where what is left decides.
    private static bool RoundsAsASingle(Extended value)
        => value._high == 0 || Math.Abs(value._high) is >= LeastNormalSingle and <= float.MaxValue
            && (value._low == 0 || (BitConverter.DoubleToInt64Bits(value._high) & ((1L << 29) - 1)) != 1L << 28);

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
