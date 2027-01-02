using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using System.Globalization;
using System.Text.RegularExpressions;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Semantics.Conversion;

/// <summary>
/// The outcome of converting one value to another type: the converted value, the run-time error the
/// conversion raises, or the fact that the two types have no conversion between them.
/// </summary>
/// <remarks>
/// It names the error by its id rather than building it, because building one takes what a conversion does not
/// have: where it happened, and the verbose message a particular caller wants to give. Each caller — the
/// Let-coercion of an assignment, an explicit-conversion function — attaches its own.
/// </remarks>
/// <param name="Value">The converted value, when the conversion succeeded.</param>
/// <param name="Error">The run-time error the conversion raises, when it failed.</param>
/// <param name="IsApplicable"><see langword="false"/> when the types have no conversion between them.</param>
public readonly record struct ValueConversionResult(VBTypedValue? Value, VBRuntimeErrorId? Error, bool IsApplicable = true)
{
    /// <summary>Whether the conversion produced <see cref="Value"/>.</summary>
    public bool IsSuccess => IsApplicable && Error is null && Value is not null;

    /// <summary>A conversion that succeeded.</summary>
    public static ValueConversionResult Success(VBTypedValue value) => new(value, null);

    /// <summary>A conversion that raises <paramref name="error"/>.</summary>
    public static ValueConversionResult Failure(VBRuntimeErrorId error) => new(null, error);

    /// <summary>A pair of types with no conversion between them.</summary>
    public static ValueConversionResult NotApplicable => new(null, null, false);
}

/// <summary>
/// The value-to-value conversions <strong>MS-VBAL §5.5.1.2</strong> defines between the intrinsic types: what
/// a value of one type <em>is</em>, expressed in another.
/// </summary>
/// <remarks>
/// A conversion is a function of a value and a destination type — and, to <c>String</c>, of the regional settings
/// it writes in — and nothing else: it needs no expression to be evaluating, no stack to recurse on, and no symbol
/// to resolve. Let-coercion is the implicit use of it — an assignment, an operand, an argument — and the
/// explicit-conversion functions of the standard library (<c>CInt</c>, <c>CDbl</c>, …) are the other; both are
/// defined by the specification as "Let-coerced to <em>Type</em>", and both therefore get their value from here
/// rather than one being built on the other, which would make a conversion function report itself as a coercion.
/// <para>
/// All of it is pure, so it is static — the same as <c>VBNumericType.BankersRounding</c>, which it uses.
/// </para>
/// <para>
/// 👉 The regional settings are an argument rather than something read, so that a conversion stays a function of
/// what it is given: <see cref="ToText"/> takes a culture, and is invariant when it is given none. Let-coercion
/// passes the session environment's, and so does <c>CStr</c>; the functions whose text the specification fixes
/// pass the invariant culture themselves.
/// </para>
/// <para>
/// 👉 A <c>Null</c> converts to no type that cannot hold it (<strong>MS-VBAL §5.5.1.2.10</strong>), so every
/// conversion here raises error 94 for one. Let-coercion dispatches on the destination type, and so never
/// reached a rule keyed on a <c>Null</c> <em>source</em>: a <c>Null</c> assigned to a <c>Long</c> was an
/// internal error instead.
/// </para>
/// <para>
/// 👉 The same goes for an <c>Error</c> value, the other source the specification keys a rule on
/// (<strong>MS-VBAL §5.5.1.2.9</strong>): it converts to none of these types, so every conversion here raises
/// error 13 for one. The explicit-conversion functions that read an Error as its error code swap the code in
/// before they convert.
/// </para>
/// </remarks>
public static partial class ValueConversions
{
    /// <summary>
    /// Converts <paramref name="source"/> to a declared type (<strong>MS-VBAL §5.5.1.2</strong>), by the conversion of that type: a numeric type
    /// (<see cref="ToNumeric"/>), <c>String</c> (<see cref="ToText"/>), <c>Boolean</c> (<see cref="ToBoolean"/>) or <c>Date</c> (<see cref="ToDate"/>).
    /// </summary>
    /// <param name="source">The value, unwrapped from any <c>Variant</c> that held it.</param>
    /// <param name="declared">The declared type to convert to; there is no conversion to any other type than these.</param>
    /// <param name="regional">The regional settings a <c>String</c> is read by, and a number or a date is written in.</param>
    internal static ValueConversionResult ToDeclared(VBTypedValue source, VBType declared, RegionalSettings regional) => declared switch
    {
        VBNumericType numeric => ToNumeric(source, numeric, regional),
        VBStringType => ToText(source, regional: regional),
        VBBooleanType => ToBoolean(source, regional),
        VBDateType => ToDate(source, regional),
        _ => ValueConversionResult.NotApplicable,
    };

    /// <summary>
    /// Whether <paramref name="error"/> is that of a number no <c>Date</c> holds (<strong>MS-VBAL §5.5.1.2.3</strong>), which is a type mismatch when a
    /// <c>Variant</c> holds the number, and an overflow when it is of a declared type, as MS-VBA has it.
    /// </summary>
    internal static bool IsNumberPastTheDates(VBTypedValue source, VBType declared, VBRuntimeErrorId? error)
        => error is VBRuntimeErrorId.Overflow && source is VBNumericTypedValue && declared is VBDateType;

    /// <summary>
    /// Converts what a <c>Variant</c> holds to a declared type, as <see cref="ToDeclared"/> does but for the error of a number that no <c>Date</c> holds
    /// (<see cref="IsNumberPastTheDates"/>).
    /// </summary>
    /// <param name="held">The value the <c>Variant</c> holds.</param>
    /// <param name="declared">The declared type to convert to; there is no conversion to any other type than those of <see cref="ToDeclared"/>.</param>
    /// <param name="regional">The regional settings a <c>String</c> is read by, and a number or a date is written in.</param>
    internal static ValueConversionResult VariantToDeclared(VBTypedValue held, VBType declared, RegionalSettings regional)
    {
        if (held.TypeInfo.Equals(declared))
        {
            return ValueConversionResult.Success(held);
        }

        var converted = ToDeclared(held, declared, regional);
        return IsNumberPastTheDates(held, declared, converted.Error) ? ValueConversionResult.Failure(VBRuntimeErrorId.TypeMismatch) : converted;
    }

    /// <summary>
    /// Converts <paramref name="source"/> to the numeric type <paramref name="destination"/>
    /// (<strong>MS-VBAL §5.5.1.2.1</strong>), and from a <c>String</c>, <c>Boolean</c>, <c>Date</c> or
    /// <c>Empty</c> (<strong>§5.5.1.2.2</strong>, <strong>§5.5.1.2.3</strong>, <strong>§5.5.1.2.4</strong>,
    /// <strong>§5.5.1.2.11</strong>).
    /// </summary>
    /// <param name="source">The value, unwrapped from any <c>Variant</c> that held it.</param>
    /// <param name="destination">The numeric type to convert to.</param>
    /// <param name="regional">The regional settings a <c>String</c> is read by; en-US when none are given.</param>
    public static ValueConversionResult ToNumeric(VBTypedValue source, VBNumericType destination, RegionalSettings? regional = null) => source.TypeInfo switch
    {
        VBStringType => StringToNumeric(((VBStringValue)source).Value, destination, regional),

        // if the source value is within the range of the destination type, the result is a copy of the value: a whole number is converted as the whole
        // number it is, which a LongLong past 2^53 is not as a Double.
        IIntegralNumericType when WholeValueOf(source) is { } whole => FromWhole(whole, destination),

        IFixedPointNumericType when FloatingOf(source, destination) is { } floating => ValueConversionResult.Success(floating),

        // a Decimal with decimal places is made a whole number of the Double it makes, by Banker's rounding, and one without them as the whole number it is
        // (observed in Excel): CLng(CDec("2.50000000000000000000000001")) is 2, and CLngLng(CDec("1234567890123456789.4")) is 1234567890123457024. A
        // Currency is rounded as the decimal number it is, below. That Double is a LongLong only below 2^62 in magnitude: CLngLng(CDec("4611686018427387903.5"))
        // overflows, where CLngLng of the Double 2^62 does not.
        VBDecimalType when destination is IIntegralNumericType && source is VBDecimalValue { Value.Scale: > 0 } decimalValue
            => Ranged(decimalValue.AsDouble, destination)
                && (destination is not VBLongLongType || decimalValue.AsDouble is >= -LongLongOfADecimalBound and < LongLongOfADecimalBound)
                ? ValueConversionResult.Success(destination.CreateValue(VBNumericType.BankersRounding(decimalValue)))
                : Overflow,

        // a Currency or a Decimal is converted as the decimal number it is, which has digits a Double does not.
        IFixedPointNumericType when FixedValueOf(source) is { } fixedPoint => FromFixed(fixedPoint, destination),

        // if the source value is finite and within the range of the destination type, the result is the value
        // converted to an integer using Banker's Rounding.
        IFloatingPointNumericType when destination is IIntegralNumericType
            => Ranged(((VBNumericTypedValue)source).AsDouble, destination)
                ? ValueConversionResult.Success(destination.CreateValue(VBNumericType.BankersRounding((VBNumericTypedValue)source)))
                : ValueConversionResult.Failure(VBRuntimeErrorId.Overflow),

        // MS-VBAL §2.4: an infinity and a NaN are values of a Single and of a Double, and one is the other's as it is (Single inf -> Double, no error;
        // observed in Excel). Of any other type it is no value: an overflow, below.
        IFloatingPointNumericType when destination is VBSingleType or VBDoubleType && !double.IsFinite(((VBNumericTypedValue)source).AsDouble)
            => ValueConversionResult.Success(destination.CreateValue(((VBNumericTypedValue)source).AsDouble)),

        // a Single made a Decimal is its value to 7 significant digits, ties to even, as MS-VBA has it: CDec(CSng(0.1)) is 0.1, and a Single of 16777217
        // is 16777220. A Double keeps 15 digits, as the type's own conversion below does (observed in MS-VBA).
        VBSingleType when destination is VBDecimalType
            => Ranged(((VBSingleValue)source).Value, destination)
                ? ValueConversionResult.Success(new VBDecimalValue(VBDecimalType.FromSingle(((VBSingleValue)source).Value)))
                : ValueConversionResult.Failure(VBRuntimeErrorId.Overflow),

        // Double -> Single, Single -> Currency, and so on.
        IFloatingPointNumericType
            => Ranged(((VBNumericTypedValue)source).AsDouble, destination)
                ? ValueConversionResult.Success(destination.CreateValue(((VBNumericTypedValue)source).AsDouble))
                : ValueConversionResult.Failure(VBRuntimeErrorId.Overflow),

        // MS-VBAL 5.5.1.2.2: Byte is the one destination-type exception: True -> 255, not -1.
        VBBooleanType when destination is VBByteType
            => ValueConversionResult.Success(new VBByteValue((byte)((bool)((VBBooleanValue)source).Value ? 255 : 0))),

        VBBooleanType => ValueConversionResult.Success(destination.CreateValue((bool)((VBBooleanValue)source).Value ? -1d : 0d)),

        // MS-VBAL 5.5.1.2.3: a Date source converts via its standard Double (serial value) representation.
        VBDateType => Ranged(((VBDateValue)source).SerialValue, destination)
            ? ValueConversionResult.Success(destination.CreateValue(((VBDateValue)source).SerialValue))
            : ValueConversionResult.Failure(VBRuntimeErrorId.Overflow),

        // MS-VBAL 5.5.1.2.11: "The result is 0."
        VBEmptyType => ValueConversionResult.Success(destination.CreateValue(0d)),

        // MS-VBAL 5.5.1.2.10: Null converts to no type that cannot hold it.
        VBNullType => ValueConversionResult.Failure(VBRuntimeErrorId.InvalidUseOfNull),

        // MS-VBAL 5.5.1.2.9: an Error converts to nothing but a Variant or an Error.
        VBErrorType => ValueConversionResult.Failure(VBRuntimeErrorId.TypeMismatch),

        _ => ValueConversionResult.NotApplicable,
    };

    private static bool Ranged(double value, VBNumericType destination) => VBNumericType.IsWithinRange(value, destination);

    /// <summary>
    /// Converts a whole number to the numeric type <paramref name="destination"/> (<strong>MS-VBAL §5.5.1.2.1</strong>): if it is within the range of the
    /// type, the result is a copy of the value - exactly, in an integral or fixed-point type, and rounded to the nearest value a floating-point type holds.
    /// </summary>
    /// <param name="value">The whole number.</param>
    /// <param name="destination">The numeric type to convert to.</param>
    public static ValueConversionResult FromWhole(long value, VBNumericType destination)
        => destination is VBDecimalType
            ? ValueConversionResult.Success(new VBDecimalValue(value))
            : ValueOfPayload(WholeTo(value, destination, out var integral, out var floating), destination, integral, floating);

    // a decimal number to a numeric type (FixedTo); a Decimal is the number itself.
    private static ValueConversionResult FromFixed(decimal value, VBNumericType destination)
        => destination is VBDecimalType
            ? ValueConversionResult.Success(new VBDecimalValue(value))
            : ValueOfPayload(FixedTo(value, destination, out var integral, out var floating), destination, integral, floating);

    // The conversions to a numeric type other than a Decimal are made as the payload of the value (ScalarPayload): an integral type's and a Currency's in
    // integral, a Currency as its ten-thousandths, and a Single's and a Double's in floating, a Single as the Double it is made of; or as the error the
    // conversion raises. The interpreter makes the value of the payload (ValueOfPayload); compiled code holds the payload as it is, a Single's made one
    // (StdConversion's typed forms).

    // a whole number (FromWhole): an integral type's when its range holds it, a Currency's as a decimal number (FixedTo), and a floating-point type's when it
    // is within its range.
    private static VBRuntimeErrorId? WholeTo(long value, VBNumericType destination, out long integral, out double floating)
    {
        (integral, floating) = (value, 0);
        return destination switch
        {
            VBByteType => value is >= byte.MinValue and <= byte.MaxValue ? null : VBRuntimeErrorId.Overflow,
            VBIntegerType => value is >= short.MinValue and <= short.MaxValue ? null : VBRuntimeErrorId.Overflow,
            VBLongType => value is >= int.MinValue and <= int.MaxValue ? null : VBRuntimeErrorId.Overflow,
            VBLongLongType => null,
            VBCurrencyType => FixedTo(value, destination, out integral, out floating),
            _ => FloatingTo(value, destination, out integral, out floating),
        };
    }

    // a decimal number: for an integral type, it is rounded to a whole number by Banker's rounding, and that is the number that must be within the range (a
    // Currency of -32768.5 is the Integer -32768, observed in Excel). A Currency is its ten-thousandths, rounded half to even, and the
    // rounded number is the one that must be within the range too (922337203685477.58074 is the greatest Currency, observed in Excel).
    private static VBRuntimeErrorId? FixedTo(decimal value, VBNumericType destination, out long integral, out double floating)
    {
        (integral, floating) = (0, 0);
        switch (destination)
        {
            case IIntegralNumericType:
                var (lowest, highest) = WholeRangeOf(destination);
                var whole = Math.Round(value, MidpointRounding.ToEven);
                return whole >= lowest && whole <= highest ? WholeTo((long)whole, destination, out integral, out floating) : VBRuntimeErrorId.Overflow;
            case VBCurrencyType:
                var rounded = Math.Round(value, 4, MidpointRounding.ToEven);
                if (rounded < CurrencyMinValue || rounded > CurrencyMaxValue)
                {
                    return VBRuntimeErrorId.Overflow;
                }

                integral = new VBRuntimeCurrencyValue(rounded).StoredValue;
                return null;
            default:
                return FloatingTo((double)value, destination, out integral, out floating);
        }
    }

    // a number read as a Double, with its exponent: within the range of the type, an integral type's is the whole number it rounds to by Banker's
    // rounding, a Currency's the ten-thousandths the type makes of it (VBCurrencyType), and a floating-point type's the value; a NaN is an overflow.
    private static VBRuntimeErrorId? ScaledTo(double value, VBNumericType destination, out long integral, out double floating)
    {
        (integral, floating) = (0, 0);
        if (double.IsNaN(value) || !Ranged(value, destination))
        {
            return VBRuntimeErrorId.Overflow;
        }

        if (destination is VBCurrencyType)
        {
            integral = ((VBCurrencyValue)destination.CreateValue(value)).Value.StoredValue;
            return null;
        }

        return destination is IIntegralNumericType ? WholeTo((long)VBNumericType.BankersRounding(value), destination, out integral, out floating)
            : FloatingTo(value, destination, out integral, out floating);
    }

    // a number to a Single or a Double, when it is within the type's range: the Double, which the type makes its value of.
    private static VBRuntimeErrorId? FloatingTo(double value, VBNumericType destination, out long integral, out double floating)
    {
        integral = 0;
        floating = value;
        return Ranged(value, destination) ? null : VBRuntimeErrorId.Overflow;
    }

    // the value of the numeric type a payload is, made as the type's constructor makes it; or the error.
    private static ValueConversionResult ValueOfPayload(VBRuntimeErrorId? error, VBNumericType destination, long integral, double floating)
        => error is { } failed ? ValueConversionResult.Failure(failed) : ValueConversionResult.Success(destination switch
        {
            VBByteType => new VBByteValue((byte)integral),
            VBIntegerType => new VBIntegerValue((short)integral),
            VBLongType => new VBLongValue((int)integral),
            VBLongLongType => new VBLongLongValue(integral),
            VBCurrencyType => new VBCurrencyValue(new ValueBindingHandle(new VBRuntimeValue<VBRuntimeCurrencyValue>(new VBRuntimeCurrencyValue(integral)))),
            _ => destination.CreateValue(floating),
        });

    private static ValueConversionResult Overflow => ValueConversionResult.Failure(VBRuntimeErrorId.Overflow);

    // 2^62: the magnitude from which the Double a Decimal with decimal places makes is no LongLong (observed in Excel).
    private const double LongLongOfADecimalBound = 4611686018427387904d;

    // the smallest and largest whole numbers of an integral type.
    private static (long Lowest, long Highest) WholeRangeOf(VBNumericType integral) => integral switch
    {
        VBByteType => (byte.MinValue, byte.MaxValue),
        VBIntegerType => (short.MinValue, short.MaxValue),
        VBLongType => (int.MinValue, int.MaxValue),
        _ => (long.MinValue, long.MaxValue),
    };

    private static decimal CurrencyMinValue => VBRuntimeValue<VBRuntimeCurrencyValue>.CurrencyMinValue.Value.Value;
    private static decimal CurrencyMaxValue => VBRuntimeValue<VBRuntimeCurrencyValue>.CurrencyMaxValue.Value.Value;

    /// <summary>
    /// The whole number an integral value (a Byte, an Integer, a Long or a LongLong) is, exactly; <see langword="null"/> for any other value.
    /// </summary>
    /// <param name="value">The value.</param>
    public static long? WholeValueOf(VBTypedValue value) => value switch
    {
        VBByteValue byteValue => byteValue.Value,
        VBIntegerValue integer => integer.Value,
        VBLongValue longValue => longValue.Value,
        VBLongLongValue longLong => longLong.Value,
        _ => null,
    };

    // the decimal number a fixed-point value is; null for one that is not one of the fixed-point types.
    internal static decimal? FixedValueOf(VBTypedValue value) => value switch
    {
        VBCurrencyValue currency => currency.Value.Value,
        VBDecimalValue decimalValue => decimalValue.Value,
        _ => null,
    };

    // a fixed-point value made a Single or a Double, as MS-VBA makes it: a Decimal's Double is rounded twice, and its Single is that Double rounded; a
    // Currency is rounded once to either (observed in Excel). Every Currency and Decimal is within the range of a Single. Null for any other destination.
    private static VBNumericTypedValue? FloatingOf(VBTypedValue value, VBNumericType destination) => (value, destination) switch
    {
        (VBDecimalValue decimalValue, VBDoubleType) => new VBDoubleValue(VBDecimalType.ToDouble(decimalValue.Value)),
        (VBDecimalValue decimalValue, VBSingleType) => new VBSingleValue(VBDecimalType.ToSingle(decimalValue.Value)),
        (VBCurrencyValue currency, VBDoubleType) => new VBDoubleValue(VBCurrencyType.ToDouble(currency.Value)),
        (VBCurrencyValue currency, VBSingleType) => new VBSingleValue(VBCurrencyType.ToSingle(currency.Value)),
        _ => null,
    };

    // MS-VBAL 5.5.1.2.4, as MS-VBA reads it (NumberGrammar): a Decimal, the number read as it is; any other numeric type, the payload compiled code reads
    // the text as too (TextToNumber), made a value.
    private static ValueConversionResult StringToNumeric(string? text, VBNumericType destination, RegionalSettings? regional = null)
    {
        if (destination is not VBDecimalType)
        {
            var error = TextToNumber(text, destination, regional ?? RegionalSettings.Default, out var integral, out var floating);
            return ValueOfPayload(error, destination, integral, floating);
        }

        return ReadNumber(text, destination, regional ?? RegionalSettings.Default, out var bits, out _, out var writtenValue, out var scaledValue) switch
        {
            NumberRead.None => ValueConversionResult.Failure(VBRuntimeErrorId.TypeMismatch),
            NumberRead.Overflow => Overflow,
            NumberRead.Radix => ValueConversionResult.Success(new VBDecimalValue(RadixWholeOf(bits))),
            NumberRead.Written => ValueConversionResult.Success(new VBDecimalValue(writtenValue)),
            _ => !double.IsNaN(scaledValue) && Ranged(scaledValue, destination)
                ? ValueConversionResult.Success(destination.CreateValue(scaledValue))
                : Overflow,
        };
    }

    /// <summary>
    /// A <c>String</c> Let-coerced to a numeric type other than <c>Decimal</c> (<strong>MS-VBAL §5.5.1.2.4</strong>, as MS-VBA reads it), as the payload of
    /// the number: the one reading of a text both the interpreter's conversion and compiled code's typed forms of the conversion functions make.
    /// </summary>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <param name="destination">The numeric type: <c>Byte</c>, <c>Integer</c>, <c>Long</c>, <c>LongLong</c>, <c>Single</c>, <c>Double</c> or
    /// <c>Currency</c>.</param>
    /// <param name="regional">The regional settings the number is written by.</param>
    /// <param name="integral">The number, of an integral type; a <c>Currency</c> as its ten-thousandths.</param>
    /// <param name="floating">The number, of a <c>Double</c>; of a <c>Single</c>, the <c>Double</c> whose nearest <c>Single</c> it is.</param>
    /// <returns><see langword="null"/>; or error 13 (<em>Type mismatch</em>) for a text that is no number, and error 6 (<em>Overflow</em>) for one out of
    /// the type's range.</returns>
    internal static VBRuntimeErrorId? TextToNumber(string? text, VBNumericType destination, RegionalSettings regional, out long integral, out double floating)
    {
        (integral, floating) = (0, 0);
        return ReadNumber(text, destination, regional, out var bits, out var digits, out var writtenValue, out var scaledValue) switch
        {
            NumberRead.None => VBRuntimeErrorId.TypeMismatch,

            // more than 64 bits of hexadecimal: a Type mismatch to a Byte, an Integer and a Long, and an Overflow to anything else (observed in Excel).
            NumberRead.Overflow => destination is VBByteType or VBIntegerType or VBLongType ? VBRuntimeErrorId.TypeMismatch : VBRuntimeErrorId.Overflow,
            NumberRead.Radix => RadixTo(bits, digits, destination, out integral, out floating),
            NumberRead.Written => FixedTo(writtenValue, destination, out integral, out floating),
            _ => ScaledTo(scaledValue, destination, out integral, out floating),
        };
    }

    /// <summary>
    /// Whether a <c>String</c> Let-coerces to a <c>Double</c> (<strong>MS-VBAL §5.5.1.2.4</strong>), which is what <c>IsNumeric</c> says of it: as
    /// <see cref="ToNumeric"/> reads it to a <c>Double</c>, without making the <c>Double</c>.
    /// </summary>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <param name="regional">The regional settings the number is written by.</param>
    /// <returns>Whether the text reads as a number a <c>Double</c> holds.</returns>
    public static bool IsNumber(string? text, RegionalSettings regional)
        => ReadNumber(text, VBDoubleType.TypeInfo, regional, out _, out var digits, out _, out var scaledValue, wantsValue: false) switch
        {
            NumberRead.None or NumberRead.Overflow => false,

            // a Double holds every whole number of 64 bits (FromRadix) of fewer digits than DoubleRadixDigits, and every Decimal (FromFixed), rounded.
            NumberRead.Radix => digits < DoubleRadixDigits,
            NumberRead.Written => true,
            _ => !double.IsNaN(scaledValue) && Ranged(scaledValue, VBDoubleType.TypeInfo),
        };

    // what a String reads as (NumberGrammar): the bits of a radix literal; the decimal number it is written as, when a Decimal holds
    // it ("9223372036854775807" is the largest LongLong, which no Double is) and, of a text with an exponent, the destination is not a Single or a Double;
    // or the Double it reads as, with its exponent.
    private enum NumberRead
    {
        None,
        Overflow,
        Radix,
        Written,
        Scaled,
    }

    // the length of the text whose digits are read on the stack.
    private const int StackDigits = 128;

    private const NumberStyles DigitStyles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    private const NumberStyles ExponentStyles = DigitStyles | NumberStyles.AllowExponent;

    // for a caller that does not want the value (IsNumber), a number of at most 28 characters with no exponent is written without being read: a Decimal
    // holds it and a Double reads it, whatever its digits are.
    private static NumberRead ReadNumber(string? text, VBNumericType destination, RegionalSettings regional, out ulong bits, out int radixDigits,
        out decimal writtenValue, out double scaledValue, bool wantsValue = true)
    {
        (bits, radixDigits, writtenValue, scaledValue) = (0, 0, 0, 0);
        var span = text.AsSpan();
        var length = NumberGrammar.DigitsLengthOf(span);
        Span<char> buffer = length <= StackDigits ? stackalloc char[StackDigits] : new char[length];
        if (!NumberGrammar.TryRead(span, regional, buffer, out var reading))
        {
            return NumberRead.None;
        }

        if (reading.Overflows)
        {
            return NumberRead.Overflow;
        }

        if (reading.Radix is { } radix)
        {
            (bits, radixDigits) = (radix, reading.RadixDigits);
            return NumberRead.Radix;
        }

        var digits = buffer[reading.Digits];
        if (reading.Exponent is not null)
        {
            return ReadWithExponent(digits, destination, out writtenValue, out scaledValue);
        }

        if (!wantsValue && digits.Length <= 28)
        {
            return NumberRead.Written;
        }

        if (!double.TryParse(digits, DigitStyles, CultureInfo.InvariantCulture, out scaledValue))
        {
            return NumberRead.None;
        }

        return decimal.TryParse(digits, DigitStyles, CultureInfo.InvariantCulture, out writtenValue) ? NumberRead.Written : NumberRead.Scaled;
    }

    // a number written with an exponent, read once with it (observed in Excel): to a Single or a Double, the Double nearest it ("4.35e2" is 435); to any other
    // type, every digit of it when a Decimal holds it ("1.2345678901234567890123E5"). A zero has no exponent (NumberGrammar).
    private static NumberRead ReadWithExponent(ReadOnlySpan<char> digits, VBNumericType destination, out decimal writtenValue, out double scaledValue)
    {
        writtenValue = 0;
        if (!double.TryParse(digits, ExponentStyles, CultureInfo.InvariantCulture, out scaledValue))
        {
            return NumberRead.None;
        }

        return destination is not IFloatingPointNumericType && decimal.TryParse(digits, ExponentStyles, CultureInfo.InvariantCulture, out writtenValue)
            ? NumberRead.Written
            : NumberRead.Scaled;
    }

    // the digits of an &H or &O literal, as MS-VBA converts them (observed in Excel, 64-bit): they are read as
    // a Long when 32 bits hold them (&HFFFF is 65535, &HFFFFFFFF is -1) and as a LongLong (two's complement) when they do not, and then converted to the
    // destination. A Long takes only the first: more bits are an Overflow (6), and 12 digits or more a Type mismatch (13), whatever they spell
    // (&O77777777777 is 11 digits, &O100000000000 is 12). An Integer and a Byte take up to 16 bits as the Integer they are, up to 32 as the Long they are,
    // which may not fit (an Overflow), and more as the low 16 bits, as an Integer (&H100000000 is 0, &H111111111 is 4369): of 13 digits or more, a Type
    // mismatch. A LongLong reads every digit as the magnitude it is, unsigned: &H80000000 is 2147483648, and only 64 bits with the top one set wrap to a
    // negative. A Double reads 21 octal digits as a Type mismatch.
    private static VBRuntimeErrorId? RadixTo(ulong bits, int digits, VBNumericType destination, out long integral, out double floating)
    {
        (integral, floating) = (0, 0);
        return destination switch
        {
            VBIntegerType or VBByteType when bits <= ushort.MaxValue => WholeTo((short)(ushort)bits, destination, out integral, out floating),
            VBLongLongType => WholeTo(unchecked((long)bits), destination, out integral, out floating),
            VBDoubleType when digits >= DoubleRadixDigits => VBRuntimeErrorId.TypeMismatch,
            VBLongType when digits >= LongRadixDigits => VBRuntimeErrorId.TypeMismatch,
            VBIntegerType or VBByteType when digits >= IntegerRadixDigits => VBRuntimeErrorId.TypeMismatch,
            VBIntegerType or VBByteType when bits > uint.MaxValue => WholeTo(unchecked((short)bits), destination, out integral, out floating),
            VBLongType => bits <= uint.MaxValue ? WholeTo((int)(uint)bits, destination, out integral, out floating) : VBRuntimeErrorId.Overflow,
            _ => WholeTo(RadixWholeOf(bits), destination, out integral, out floating),
        };
    }

    // the count of digits of a radix literal (leading zeros not counted) from which MS-VBA raises a Type mismatch (13) to a Long, to an Integer or a Byte, and
    // to a Double (observed in Excel, 64-bit: &H and &O strings of every width from 8 to 17 digits, and &O of 10 to 22).
    private const int LongRadixDigits = 12;

    private const int IntegerRadixDigits = 13;

    private const int DoubleRadixDigits = 21;

    // the whole number the bits of a radix literal are, to any type but an Integer, a Byte, a Long or a LongLong, that read them their own way (RadixTo).
    private static long RadixWholeOf(ulong bits) => bits <= uint.MaxValue ? (int)(uint)bits : unchecked((long)bits);
}
