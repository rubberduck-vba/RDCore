using RDCore.Runtime.Semantics.Conversion;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using System.Globalization;

namespace RDCore.Runtime.Execution;

/// <summary>
/// What the start of an item that <c>Input #</c> reads, neither quoted nor between two <c>#</c>, is as a number.
/// </summary>
internal enum InputNumberKind
{
    /// <summary>
    /// It starts with no number.
    /// </summary>
    None,

    /// <summary>
    /// It starts with a number: <see cref="InputNumber.Value"/>.
    /// </summary>
    Number,

    /// <summary>
    /// It starts with a number that the numeric type it is read into does not hold.
    /// </summary>
    TooLarge,

    /// <summary>
    /// It is written as a number, and what MS-VBA reads it as was not recorded: it stays the text it is.
    /// </summary>
    Unrecorded,
}

/// <summary>
/// The number an item of <c>Input #</c> starts with (<strong>MS-VBAL §5.4.5.10</strong>), as MS-VBA reads it (recorded in Excel): with a point, whatever
/// the regional settings, and as far as the text is a number.
/// </summary>
/// <param name="Kind">What the text starts with.</param>
/// <param name="Length">The length of the number in the text; a sign with no number after it is 1.</param>
/// <param name="Value">The number, when there is one.</param>
internal readonly record struct InputNumber(InputNumberKind Kind, int Length, VBTypedValue? Value)
{
    // the digits up to which a whole number is a Double in a Variant, and past which it is a Decimal.
    private const int DoubleDigits = 15;

    // the decimal places of a Currency.
    private const int CurrencyPlaces = 4;

    private const string ExponentLetters = "eEdD";

    private static InputNumber Unrecorded => new(InputNumberKind.Unrecorded, 0, null);

    /// <summary>
    /// Reads the number <paramref name="text"/> starts with.
    /// </summary>
    /// <param name="text">The item, up to its first space, tab, comma or line end.</param>
    /// <param name="target">The numeric type it is read into; <see langword="null"/> for a <c>Variant</c>, which takes the type the text says.</param>
    public static InputNumber Read(string text, VBNumericType? target)
    {
        var sign = text is ['+' or '-', ..] ? 1 : 0;
        if (text.AsSpan(sign) is ['&', 'H' or 'h' or 'O' or 'o', ..])
        {
            return ReadRadix(text, target);
        }

        var length = StdConversion.LeadingNumberLength(text);
        if (length == 0)
        {
            return new(InputNumberKind.None, sign, null);
        }

        var number = text[..length];
        if (length < text.Length && IntrinsicVBTypes.TryResolveTypeHint(text[length].ToString(), out var hinted) && hinted is VBNumericType suffix)
        {
            // recorded for a whole number that its suffix's type holds, with nothing after it: 5% 5& 5! 5# 5@ 5^.
            return length + 1 == text.Length && !number.AsSpan(sign).ContainsAnyExceptInRange('0', '9') && Converted(number, suffix) is { } typed
                ? new(InputNumberKind.Number, length + 1, typed)
                : Unrecorded;
        }

        if (target is not null)
        {
            var converted = Converted(number, target);
            return new(converted is null ? InputNumberKind.TooLarge : InputNumberKind.Number, length, converted);
        }

        return ValueInAVariant(number) is { } value ? new(InputNumberKind.Number, length, value) : Unrecorded;
    }

    // &H and &O, with no suffix or with &. In a Variant, the Integer the low 16 bits are, or the Integer the Long is: &HFFFF and &HFFFFFFFF are both -1.
    // &HFFFF& is the Long 65535. Any other spelling, and a number that is no Integer, wasn't recorded in a Variant.
    private static InputNumber ReadRadix(string text, VBNumericType? target)
    {
        var isLong = text[^1] == '&';
        var digits = isLong ? text[..^1] : text;
        if (target is null && digits.Any(char.IsAsciiLetterLower) || Converted(digits, VBLongType.TypeInfo) is not { } asLong)
        {
            return Unrecorded;
        }

        var value = isLong ? asLong : Converted(digits, target ?? VBIntegerType.TypeInfo);
        return value is null ? Unrecorded : new(InputNumberKind.Number, text.Length, value);
    }

    // a decimal number of the type MS-VBA gives a Variant: a Double when it has an exponent or is too large for a Decimal; a whole number, the smallest of
    // Integer, Long, Double (up to 15 digits) and Decimal; a fraction, a Currency when it is exactly one, and a Decimal otherwise. Null for 1e400, which
    // MS-VBA reads as text, and for a number whose type wasn't recorded.
    private static VBTypedValue? ValueInAVariant(string number)
    {
        if (number.AsSpan().IndexOfAny(ExponentLetters) is var exponent && exponent >= 0)
        {
            var scaled = double.Parse(number.Replace('d', 'e').Replace('D', 'e'), NumberStyles.Float, CultureInfo.InvariantCulture);
            var vanishes = scaled == 0 && number.AsSpan(0, exponent).ContainsAnyInRange('1', '9');
            return double.IsInfinity(scaled) || vanishes ? null : new VBDoubleValue(scaled);
        }

        var digits = number.TrimStart('+', '-');
        var point = digits.IndexOf('.');
        var writtenWhole = point < 0 ? digits : digits[..point];
        var writtenFraction = point < 0 ? string.Empty : digits[(point + 1)..];
        var whole = writtenWhole.TrimStart('0');
        var fraction = writtenFraction.TrimEnd('0');

        // whether zeros at either end count as digits wasn't recorded where it would decide the type: 1000000000000000, 1.50000.
        if (writtenWhole.Length > DoubleDigits && (writtenWhole + fraction).Trim('0').Length <= DoubleDigits
            || writtenFraction.Length > CurrencyPlaces && fraction.Length <= CurrencyPlaces)
        {
            return null;
        }

        var text = (whole.Length == 0 ? "0" : whole) + (fraction.Length == 0 ? string.Empty : "." + fraction);
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var magnitude))
        {
            var large = double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
            return fraction.Length > 0 || double.IsInfinity(large) ? null : new VBDoubleValue(large);
        }

        // more digits than a Decimal holds: not recorded.
        if (magnitude.ToString(CultureInfo.InvariantCulture) != text)
        {
            return null;
        }

        var value = number[0] == '-' ? -magnitude : magnitude;
        if (fraction.Length > 0)
        {
            var exact = new VBDecimalValue(value);
            return fraction.Length <= CurrencyPlaces && ValueConversions.ToNumeric(exact, VBCurrencyType.TypeInfo).Value is { } currency ? currency : exact;
        }

        return value switch
        {
            >= short.MinValue and <= short.MaxValue => new VBIntegerValue((short)value),
            >= int.MinValue and <= int.MaxValue => new VBLongValue((int)value),
            _ => whole.Length <= DoubleDigits ? new VBDoubleValue((double)value) : new VBDecimalValue(value),
        };
    }

    // null when the text is no number, or one that the type does not hold.
    private static VBTypedValue? Converted(string text, VBNumericType type)
        => ValueConversions.ToNumeric(new VBStringValue(text), type, RegionalSettings.Default).Value;
}
