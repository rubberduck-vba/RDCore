using RDCore.Runtime.LanguageCore.Errors;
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
/// The number an item of <c>Input #</c> starts with (<strong>MS-VBAL §5.4.5.10</strong>), as MS-VBA reads it (recorded in Excel): with a point, whatever
/// the regional settings, and as far as the text is a number. What follows the number is ignored.
/// </summary>
internal static class InputNumber
{
    // the digits up to which a whole number that no Long holds is a Double in a Variant: from 10^15 it is a Decimal.
    private const decimal DoubleLimit = 1_000_000_000_000_000m;

    // the decimal places of a Currency.
    private const int CurrencyPlaces = 4;

    /// <summary>
    /// Reads the number <paramref name="text"/> starts with.
    /// </summary>
    /// <param name="text">The item, up to its first space, tab, comma or line end.</param>
    /// <param name="target">The numeric type it is read into; <see langword="null"/> for a <c>Variant</c>, which takes the type the text says.</param>
    /// <returns><see langword="null"/> when the text starts with no number; otherwise the number, which the assignment converts to the target's type, or the
    /// error it is to a numeric type.</returns>
    public static ValueConversionResult? Read(string text, VBNumericType? target)
    {
        if (text is ['&', 'H' or 'h' or 'O' or 'o', ..])
        {
            return ReadRadix(text, target);
        }

        var length = StdConversion.LeadingNumberLength(text);
        if (length == 0)
        {
            return null;
        }

        var number = text[..length];
        if (SuffixAt(text, length) is { } suffix)
        {
            // % & ^ and @ take a number they hold exactly: 1e3& is 1000, and 1.5% a Type mismatch.
            var places = suffix is IIntegralNumericType ? 0 : CurrencyPlaces;
            return suffix is not IFloatingPointNumericType && ValueInAVariant(number) is { } value && !IsWithin(value, places)
                ? ValueConversionResult.Failure(VBRuntimeErrorId.TypeMismatch)
                : Converted(number, suffix);
        }

        return target is not null ? Converted(number, target)
            : ValueInAVariant(number) is { } typed ? ValueConversionResult.Success(typed)
            : ValueConversionResult.Failure(VBRuntimeErrorId.Overflow);
    }

    // &H and &O. With a suffix, a number of its type. Without one, a Variant gets an Integer when the digits convert to one (&HFFFF and &HFFFFFFFF are -1,
    // and &H123456789 the 26505 of its low 16 bits) and a Long otherwise; a numeric type gets the number Val reads (&HFFFF is -1). Recorded into a Long:
    // of more than 32 bits, any other type gets what the digits convert to.
    private static ValueConversionResult? ReadRadix(string text, VBNumericType? target)
    {
        var isHex = text[1] is 'H' or 'h';
        var length = 2;
        while (length < text.Length && (isHex ? char.IsAsciiHexDigit(text[length]) : text[length] is >= '0' and <= '7'))
        {
            length++;
        }

        if (length == 2)
        {
            return null;
        }

        var digits = text[..length];
        if (SuffixAt(text, length) is { } suffix)
        {
            return Converted(digits, suffix);
        }

        if (target is null)
        {
            var integer = Converted(digits, VBIntegerType.TypeInfo);
            return integer.IsSuccess ? integer : Converted(digits, VBLongType.TypeInfo);
        }

        var is32Bits = Converted(digits, VBLongLongType.TypeInfo).Value is VBLongLongValue { Value: >= 0 and <= uint.MaxValue };
        if (!is32Bits && target is not VBLongType)
        {
            return Converted(digits, target);
        }

        return StdConversion.ValueOf(digits, out var number)
            ? ValueConversionResult.Success(new VBDoubleValue(number))
            : ValueConversionResult.Failure(VBRuntimeErrorId.Overflow);
    }

    // the numeric type that the type-declaration character at index says; null when there is none.
    private static VBNumericType? SuffixAt(string text, int index)
        => index < text.Length && IntrinsicVBTypes.TryResolveTypeHint(text[index].ToString(), out var hinted) ? hinted as VBNumericType : null;

    // a decimal number of the type MS-VBA gives a Variant, by its value: a Double when it has an exponent or is too large for a Decimal; a whole number, the
    // first of Integer, Long, Double (up to 15 digits) and Decimal that holds it; a fraction, a Currency when it is exactly one, and a Decimal otherwise. A
    // Decimal rounds the digits it doesn't hold. Null for a number that no Double holds.
    private static VBTypedValue? ValueInAVariant(string number)
    {
        if (number.AsSpan().IndexOfAny("eEdD") >= 0
            || !decimal.TryParse(number, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            var floating = double.Parse(number.Replace('d', 'e').Replace('D', 'e'), NumberStyles.Float, CultureInfo.InvariantCulture);
            return double.IsInfinity(floating) ? null : new VBDoubleValue(floating);
        }

        if (value != decimal.Truncate(value))
        {
            var exact = new VBDecimalValue(value);
            return IsWithin(exact, CurrencyPlaces) && ValueConversions.ToNumeric(exact, VBCurrencyType.TypeInfo).Value is { } currency ? currency : exact;
        }

        return value switch
        {
            >= short.MinValue and <= short.MaxValue => new VBIntegerValue((short)value),
            >= int.MinValue and <= int.MaxValue => new VBLongValue((int)value),
            > -DoubleLimit and < DoubleLimit => new VBDoubleValue((double)value),
            _ => new VBDecimalValue(value),
        };
    }

    // whether the number has no more decimal places than these.
    private static bool IsWithin(VBTypedValue number, int places)
        => ValueConversions.FixedValueOf(number) is { } fixedPoint ? decimal.Round(fixedPoint, places) == fixedPoint
            : number is not VBDoubleValue floating || Math.Round(floating.Value, places) == floating.Value;

    private static ValueConversionResult Converted(string text, VBNumericType type)
        => ValueConversions.ToNumeric(new VBStringValue(text), type, RegionalSettings.Default);
}
