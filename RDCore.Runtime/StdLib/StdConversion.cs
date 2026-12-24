using RDCore.Runtime.Execution;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Globalization;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.StdLib;

/// <inheritdoc cref="IStdConversionModule"/>
/// <remarks>
/// Every <c>CXxx</c> function is defined by the specification as its argument being Let-coerced to
/// <c>Xxx</c> (<strong>MS-VBAL §5.5.1.2</strong>). That is the <em>value</em> the function returns, not the
/// machinery of an assignment, so they get it from <see cref="ValueConversions"/> — the conversions Let-coercion
/// itself is built on.
/// <para>
/// An object argument stands for its simple data value (<strong>MS-VBAL §5.5.1.2.13</strong>), read through its default member
/// (<see cref="ObjectDefaultMember.ValueOf"/>) where the function reads the value of its argument - every function but
/// <see cref="CVar"/>, which returns its argument, object or not. A function that answers a <c>Null</c> argument with <c>Null</c> answers
/// a <c>Null</c> read from an object the same way only if MS-VBA does: <see cref="Int"/> and <see cref="Fix"/> do, and <see cref="Hex"/>,
/// <see cref="Oct"/> and <see cref="Str"/> raise error 94 instead, as Let-coercing it does (recorded in Excel).
/// </para>
/// <para>
/// 👉 The specification's text for <see cref="Fix"/> says the result is "the smallest integer greater than or
/// equal to" the argument, which is what <see cref="Int"/>'s mirror image would be for a negative number and is
/// wrong for a positive one; the function's own description is "the integer portion of a number", and that is what
/// is implemented. Likewise <see cref="Oct"/> describes its positive result as "hexadecimal", which is a
/// transcription of <see cref="Hex"/>'s text. <see cref="Val"/> reads <c>&amp;H</c> and <c>&amp;O</c> digits as
/// the number they spell; MS-VBA's wrap of a short literal into a negative <c>Integer</c> is not specified.
/// </para>
/// </remarks>
/// <param name="session">The session whose most recently raised error <see cref="Error"/> reports.</param>
public sealed partial class StdConversion(IRuntimeSession session) : IStdConversionModule
{
    // MS-VBAL 6.1.2.3.1.14: "If the resulting data value is not in the inclusive range 0 to 65535, Error 5 is raised."
    private const int LargestErrorCode = 65535;

    private static RuntimeSemanticsEvaluationResult<TValue> Fail<TValue>(VBRuntimeErrorId id, string verbose)
        where TValue : VBTypedValue
        => RuntimeSemanticsEvaluationResult<TValue>.Error(VBRuntimeErrorInfo.For(id, default, verbose));

    private static RuntimeSemanticsEvaluationResult<TValue> Succeed<TValue>(TValue value)
        where TValue : VBTypedValue
        => RuntimeSemanticsEvaluationResult<TValue>.Success(value);

    private static RuntimeSemanticsEvaluationResult<VBVariantValue> InVariant<TValue>(RuntimeSemanticsEvaluationResult<TValue> result)
        where TValue : VBTypedValue
        => result.IsSuccess
            ? Succeed(new VBVariantValue(result.Result!))
            : RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(result.ErrorInfo!);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBBooleanValue> CBool(VBVariantValue expression)
        => Convert<VBBooleanValue>(expression, source => ValueConversions.ToBoolean(source, session.Environment.Regional), nameof(Boolean), errorAsCode: true);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBByteValue> CByte(VBVariantValue expression)
        => ToNumeric<VBByteValue>(expression, VBByteType.TypeInfo, errorAsCode: true);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBCurrencyValue> CCur(VBVariantValue expression)
        => ToNumeric<VBCurrencyValue>(expression, VBCurrencyType.TypeInfo, errorAsCode: true);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBDateValue> CDate(VBVariantValue expression)
        => Unwrapped(expression) is VBErrorValue
            // MS-VBAL 6.1.2.3.1.4: "If the value of Expression is an Error data value then raise error 13".
            ? Fail<VBDateValue>(VBRuntimeErrorId.TypeMismatch, "An error value cannot be converted to a Date.")
            : Convert<VBDateValue>(expression, source => ValueConversions.ToDate(source, session.Environment.Regional), "Date", errorAsCode: false,
                overflow: static error => new NoDateHoldsTheNumber(error));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> CVDate(VBVariantValue expression)
        => InVariant(CDate(expression));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBDoubleValue> CDbl(VBVariantValue expression)
        => ToNumeric<VBDoubleValue>(expression, VBDoubleType.TypeInfo, errorAsCode: true);

    /// <inheritdoc/>
    /// <remarks>
    /// The one numeric conversion the specification gives no Error case. The declared return type is
    /// <c>Variant</c> because a <c>Decimal</c> can only be held in one.
    /// </remarks>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> CDec(VBVariantValue expression)
        => InVariant(ToNumeric<VBDecimalValue>(expression, VBDecimalType.TypeInfo, errorAsCode: false));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBIntegerValue> CInt(VBVariantValue expression)
        => ToNumeric<VBIntegerValue>(expression, VBIntegerType.TypeInfo, errorAsCode: true);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBLongValue> CLng(VBVariantValue expression)
        => ToNumeric<VBLongValue>(expression, VBLongType.TypeInfo, errorAsCode: true);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBLongLongValue> CLngLng(VBVariantValue expression)
        => ToNumeric<VBLongLongValue>(expression, VBLongLongType.TypeInfo, errorAsCode: true);

    /// <inheritdoc/>
    /// <remarks>
    /// "the result of Expression being Let-coerced to LongPtr" (<strong>MS-VBAL §6.1.2.3.1.10</strong>), which is an alias of the integer a pointer is on the
    /// platform (<strong>§2.2</strong>): a <c>LongLong</c> on a 64-bit one and a <c>Long</c> on a 32-bit one. The value is that conversion's, and an Error
    /// is its code as it is there.
    /// </remarks>
    public RuntimeSemanticsEvaluationResult<VBLongPtrValue> CLngPtr(VBVariantValue expression)
    {
        if (session.Environment.Is64Bit)
        {
            var wide = CLngLng(expression);
            return wide.IsSuccess
                ? Succeed(new VBLongPtrValue(wide.Result!.Value))
                : RuntimeSemanticsEvaluationResult<VBLongPtrValue>.Error(wide.ErrorInfo!);
        }

        var narrow = CLng(expression);
        return narrow.IsSuccess
            ? Succeed(new VBLongPtrValue(narrow.Result!.Value))
            : RuntimeSemanticsEvaluationResult<VBLongPtrValue>.Error(narrow.ErrorInfo!);
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBSingleValue> CSng(VBVariantValue expression)
        => ToNumeric<VBSingleValue>(expression, VBSingleType.TypeInfo, errorAsCode: true);

    /// <inheritdoc/>
    /// <remarks>
    /// An Error is the one argument that is not simply converted: "the String data value consisting of
    /// <c>Error</c> followed by a single space character followed by the String that is the result of the Long
    /// error code … Let-coerced to String" (<strong>MS-VBAL §6.1.2.3.1.12</strong>). Anything else is written in the
    /// regional settings of the session's environment, as Let-coercion writes it.
    /// </remarks>
    public RuntimeSemanticsEvaluationResult<VBStringValue> CStr(VBVariantValue expression)
        => Unwrapped(expression) is VBErrorValue error
            ? Succeed(new VBStringValue($"Error {ErrorCodeText(error)}"))
            : Convert<VBStringValue>(expression, source => ValueConversions.ToText(source, session.Environment.Culture, session.Environment.Regional), nameof(String), errorAsCode: false);

    /// <inheritdoc/>
    /// <remarks>"The argument data value is returned" (<strong>MS-VBAL §6.1.2.3.1.13</strong>).</remarks>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> CVar(VBVariantValue expression)
        => Succeed(expression);

    /// <inheritdoc/>
    /// <remarks>
    /// An Error argument is returned as it is. Anything else is converted to <c>Long</c> for use as the error
    /// code, which has to be in 0 to 65535 (<strong>MS-VBAL §6.1.2.3.1.14</strong>).
    /// </remarks>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> CVErr(VBVariantValue expression)
    {
        if (Unwrapped(expression) is VBErrorValue)
        {
            return Succeed(expression);
        }

        var code = ToNumeric<VBLongValue>(expression, VBLongType.TypeInfo, errorAsCode: false);
        if (!code.IsSuccess)
        {
            return RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(code.ErrorInfo!);
        }

        return code.Result!.Value is < 0 or > LargestErrorCode
            ? Fail<VBVariantValue>(VBRuntimeErrorId.InvalidProcedureCallOrArgument,
                $"CVErr takes an error code from 0 to {LargestErrorCode}, not {code.Result.Value}.")
            : Succeed(new VBVariantValue(new VBErrorValue(code.Result.Value)));
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Error(VBVariantValue? errorNumber = default)
        => InVariant(ErrorText(errorNumber));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBStringValue> ErrorStr(VBVariantValue? errorNumber = default)
        => ErrorText(errorNumber);

    // MS-VBAL 6.1.2.3.1.15: the error code is the argument's, Let-coerced to Long, or else "the most recently raised
    // error number (or 0 if no error has been raised)" - which "might not necessarily be the same as the current
    // value of Err.Number", so it is the error that was raised that is read rather than the number source may
    // have assigned. An argument the caller left out arrives as null or as Empty, and is the same thing.
    private RuntimeSemanticsEvaluationResult<VBStringValue> ErrorText(VBVariantValue? errorNumber)
    {
        int code;
        if (errorNumber is null || Unwrapped(errorNumber) is VBEmptyValue)
        {
            code = session.Errors.Current?.ErrorId ?? 0;
        }
        else
        {
            var converted = ToNumeric<VBLongValue>(errorNumber, VBLongType.TypeInfo, errorAsCode: false);
            if (!converted.IsSuccess)
            {
                return RuntimeSemanticsEvaluationResult<VBStringValue>.Error(converted.ErrorInfo!);
            }

            code = converted.Result!.Value;
        }

        // "If the resulting data value is greater than 65,535 then Error 6 is raised. Negative values … are acceptable."
        if (code > LargestErrorCode)
        {
            return Fail<VBStringValue>(VBRuntimeErrorId.Overflow, $"{code} is not an error number.");
        }

        // MS-VBAL §6.1.2.3.1.15: "Otherwise, the data value is "Application-defined or object-defined error."" The period ends the specification's
        // sentence. MS-VBA's text is error 1004's, which has none (observed in Excel: Error(42)). GetErrorString falls back to that text.
        var text = code == 0 ? string.Empty : VBRuntimeErrorInfo.GetErrorString((VBRuntimeErrorId)code);
        return Succeed(new VBStringValue(text));
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Fix(VBVariantValue number)
        => Integral(number, floor: false);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Int(VBVariantValue number)
        => Integral(number, floor: true);

    // MS-VBAL 6.1.2.3.1.16 and 6.1.2.3.1.18 are one function in two roundings: Fix drops the fraction, Int goes
    // down to the next integer, and they agree for everything but a negative fraction.
    private RuntimeSemanticsEvaluationResult<VBVariantValue> Integral(VBVariantValue number, bool floor)
    {
        // an object is what its default member returns, a Null that is returned as Null included.
        var read = ObjectDefaultMember.ValueOf(session, number);
        if (!read.IsSuccess)
        {
            return RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(read.ErrorInfo!);
        }

        var source = read.Result!;
        number = new VBVariantValue(source);
        switch (source)
        {
            case VBNullValue:
                // "If the data value of Number is Null, Null is returned."
                return Succeed(new VBVariantValue(VBNullValue.Null));

            // "If the value type of Number is Integer, Long or LongLong, the data value of Number is returned." A LongPtr is one of the last two (§2.2).
            case VBIntegerValue or VBLongValue or VBLongLongValue or VBLongPtrValue:
                return Succeed(new VBVariantValue(source));

            case VBDecimalValue @decimal:
                return Succeed(new VBVariantValue(new VBDecimalValue(Round(@decimal.Value, floor))));

            case VBCurrencyValue currency:
                // Int of a Currency below -922337203685477 rounds down past the smallest Currency: error 6 (observed in Excel, 64-bit).
                var whole = Round(System.Convert.ToDecimal(currency.RuntimeValue.BoxedValue), floor);
                return ValueConversions.ToNumeric(new VBDecimalValue(whole), VBCurrencyType.TypeInfo) is { IsSuccess: true, Value: { } inRange }
                    ? Succeed(new VBVariantValue(inRange))
                    : Fail<VBVariantValue>(VBRuntimeErrorId.Overflow, $"{whole} is past the smallest Currency.");

            // "the returned value is a data value whose value type is the same as the value type of Number".
            case VBNumericTypedValue numeric:
                return Succeed(new VBVariantValue(((VBNumericType)numeric.TypeInfo).CreateValue(Round(numeric.AsDouble, floor))));

            // "the returned value is the same as result of evaluating the expression: CDate(Int(CDbl(Number)))", whose CDate raises 6 for a serial that is
            // not a Date's.
            case VBDateValue date:
                return DayOf(date.SerialValue, floor, out var day)
                    ? Succeed(new VBVariantValue(new VBDateValue(day)))
                    : Fail<VBVariantValue>(VBRuntimeErrorId.Overflow, $"{day} is not the serial of a Date.");

            // "the returned value is the result of the Int function applied to the result of Let-coercing Number to Double".
            case VBStringValue:
                var text = ToNumeric<VBDoubleValue>(number, VBDoubleType.TypeInfo, errorAsCode: false);
                return text.IsSuccess
                    ? Succeed(new VBVariantValue(new VBDoubleValue(Round(text.Result!.Value, floor))))
                    : RuntimeSemanticsEvaluationResult<VBVariantValue>.Error(text.ErrorInfo!);

            // "Otherwise, the returned value is the result of Number being Let-coerced to Integer."
            default:
                return InVariant(ToNumeric<VBIntegerValue>(number, VBIntegerType.TypeInfo, errorAsCode: false));
        }
    }

    private static double Round(double value, bool floor) => floor ? Math.Floor(value) : Math.Truncate(value);

    /// <summary>
    /// A Double rounded down to the next whole number, as <see cref="Int"/> returns it (<strong>MS-VBAL §6.1.2.3.1.18</strong>): a Double.
    /// </summary>
    /// <param name="number">The number.</param>
    /// <returns>The greatest whole number less than or equal to it.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(Int))]
    public static double FloorOf(double number) => Round(number, floor: true);

    /// <summary>
    /// A Double with its fraction dropped, as <see cref="Fix"/> returns it (<strong>MS-VBAL §6.1.2.3.1.16</strong>): a Double.
    /// </summary>
    /// <param name="number">The number.</param>
    /// <returns>Its whole part.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(Fix))]
    public static double TruncationOf(double number) => Round(number, floor: false);

    // MS-VBAL §6.1.2.3.1.16 and §6.1.2.3.1.18: Fix or Int of a Date is CDate(Fix(CDbl(Number))) or CDate(Int(CDbl(Number))), its serial rounded; false where
    // that is not a Date's serial, which CDate raises 6 for: Int of a time on the first day of the Date range goes below it.
    private static bool DayOf(double serial, bool floor, out double day)
    {
        day = Round(serial, floor);
        return VBDateType.IsValidSerial(day);
    }

    /// <summary>
    /// A Date rounded down to a whole serial, as <see cref="Int"/> returns it (<strong>MS-VBAL §6.1.2.3.1.18</strong>): a Date.
    /// </summary>
    /// <param name="serial">The Date's serial.</param>
    /// <param name="day">The serial of the Date returned: the greatest whole number less than or equal to <paramref name="serial"/>.</param>
    /// <returns><see langword="false"/> when <paramref name="day"/> is not a Date's serial: <see cref="Int"/> raises error 6.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(Int))]
    public static bool TryFloorOfDate([StdLibDate] double serial, [StdLibDate] out double day) => DayOf(serial, floor: true, out day);

    /// <summary>
    /// A Date with the fraction of its serial dropped, as <see cref="Fix"/> returns it (<strong>MS-VBAL §6.1.2.3.1.16</strong>): a Date. The whole part of
    /// a Date's serial is always a Date's serial.
    /// </summary>
    /// <param name="serial">The Date's serial.</param>
    /// <returns>The serial of the Date returned: the whole part of <paramref name="serial"/>.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(Fix))]
    [return: StdLibDate]
    public static double TruncationOfDate([StdLibDate] double serial) => Round(serial, floor: false);

    private static decimal Round(decimal value, bool floor) => floor ? Math.Floor(value) : Math.Truncate(value);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Hex(VBVariantValue number)
        => Radix(number, 16);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBStringValue> HexStr(VBVariantValue number)
        => RadixText(number, 16);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Oct(VBVariantValue number)
        => Radix(number, 8);

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBStringValue> OctStr(VBVariantValue number)
        => RadixText(number, 8);

    // "If the data value of the parameter Number is the data value Null the function Hex$ raises error 94,
    // "Invalid use of Null" and the function Hex returns the data value Null."
    private RuntimeSemanticsEvaluationResult<VBVariantValue> Radix(VBVariantValue number, int radix)
        => Unwrapped(number) is VBNullValue
            ? Succeed(new VBVariantValue(VBNullValue.Null))
            : InVariant(RadixText(number, radix));

    private RuntimeSemanticsEvaluationResult<VBStringValue> RadixText(VBVariantValue number, int radix)
    {
        var source = Unwrapped(number);
        switch (source)
        {
            case VBNullValue:
                return Fail<VBStringValue>(VBRuntimeErrorId.InvalidUseOfNull, "Hex$ and Oct$ take no Null.");

            // "If the data value of the parameter Number is the data value Empty the function returns the String data value "0"."
            case VBEmptyValue:
                return Succeed(new VBStringValue("0"));

            // "If the data value of the parameter Number has the value type LongLong, it is not coerced." Nor, in MS-VBA, is a number of any other
            // integer type: each is written in its own width - an Integer and a Boolean in 16 bits, a Long in 32, a LongPtr in its own - where the
            // specification picks the width by the value (observed in Excel: Hex$(CLng(-7)) is FFFFFFF9, Hex$(CInt(-32768)) 8000).
            case VBLongLongValue longLong:
                return Succeed(new VBStringValue(Digits(longLong.Value, radix, 64)));
            case VBLongPtrValue pointer:
                return Succeed(new VBStringValue(Digits(pointer.Value, radix, pointer.Is64Bit ? 64 : 32)));
            case VBLongValue @long:
                return Succeed(new VBStringValue(Digits(@long.Value, radix, 32)));
            case VBIntegerValue integer:
                return Succeed(new VBStringValue(Digits(integer.Value, radix, 16)));
            case VBByteValue @byte:
                return Succeed(new VBStringValue(Digits(@byte.Value, radix, 16)));
            case VBBooleanValue boolean:
                return Succeed(new VBStringValue(Digits(boolean.Value.StoredValue, radix, 16)));
        }

        // "If the data value of the parameter Number is any other value, it is Let-coerced to Long" - to a LongLong, in MS-VBA where there is one, and
        // written in 64 bits: Hex$(-7.5) is FFFFFFFFFFFFFFF8, and Hex$(4294967296#) 100000000, with no overflow (X05-X13). Where there is no LongLong,
        // in 32 bits, as the specification has it.
        if (session.Environment.Is64Bit)
        {
            var wide = ToNumeric<VBLongLongValue>(number, VBLongLongType.TypeInfo, errorAsCode: false);
            return wide.IsSuccess
                ? Succeed(new VBStringValue(Digits(wide.Result!.Value, radix, 64)))
                : RuntimeSemanticsEvaluationResult<VBStringValue>.Error(wide.ErrorInfo!);
        }

        var converted = ToNumeric<VBLongValue>(number, VBLongType.TypeInfo, errorAsCode: false);
        return converted.IsSuccess
            ? Succeed(new VBStringValue(Digits(converted.Result!.Value, radix, 32)))
            : RuntimeSemanticsEvaluationResult<VBStringValue>.Error(converted.ErrorInfo!);
    }

    // a positive value is its digits with no leading zeros; a negative one is its two's complement, in the width of its type.
    private static string Digits(long value, int radix, int bits) => (value, bits) switch
    {
        ( >= 0, _) => System.Convert.ToString(value, radix).ToUpperInvariant(),
        (_, 16) => System.Convert.ToString((short)value, radix).ToUpperInvariant(),
        (_, 32) => System.Convert.ToString((int)value, radix).ToUpperInvariant(),
        _ => System.Convert.ToString(value, radix).ToUpperInvariant(),
    };

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBVariantValue> Str(VBVariantValue number)
        => Unwrapped(number) is VBNullValue
            // "If the data value of Number is Null, Null is returned."
            ? Succeed(new VBVariantValue(VBNullValue.Null))
            : InVariant(StrStr(number));

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult<VBStringValue> StrStr(VBVariantValue number)
    {
        var source = Unwrapped(number);
        switch (source)
        {
            case VBNullValue:
                return Fail<VBStringValue>(VBRuntimeErrorId.InvalidUseOfNull, "Str$ takes no Null.");

            // MS-VBAL 6.1.2.3.1.20 gives an Error's text, "Error " and its code, which CStr gives; MS-VBA's Str raises a type mismatch (observed in
            // Excel; RD-VBAL 6.1.2.3.1.20).
            case VBErrorValue:
                return Fail<VBStringValue>(VBRuntimeErrorId.TypeMismatch, "Str takes no Error value.");

            // "If the value type of Number is Date, the returned value is the result of Let-coercing Number to String" -
            // in the regional settings of the session's environment, as Let-coercion writes it.
            case VBDateValue:
                return Convert<VBStringValue>(number, source => ValueConversions.ToText(source, session.Environment.Culture, session.Environment.Regional), nameof(String), errorAsCode: false);

            // "If the data value of Number is any numeric value type, let S be the result of Let-coercing Number to
            // String using "." as the decimal separator" - which the conversion does, in the invariant culture.
            case VBNumericTypedValue numeric:
                return Text(numeric, numeric.AsDouble >= 0);
        }

        // "Otherwise, the returned value is the result of the Str function applied to the result of Let-coercing
        // Number to Double."
        var asDouble = ToNumeric<VBDoubleValue>(number, VBDoubleType.TypeInfo, errorAsCode: false);
        return asDouble.IsSuccess
            ? Text(asDouble.Result!, asDouble.Result!.Value >= 0)
            : RuntimeSemanticsEvaluationResult<VBStringValue>.Error(asDouble.ErrorInfo!);
    }

    // "If the data value of Number is positive (or zero) the result is S with a single space character appended as
    // its first character, otherwise the result is S." MS-VBA's S has no zero before the decimal point of a number between -1 and 1, of any numeric type:
    // Str(0.5) is " .5", Str(-0.25) is "-.25" (RD-VBAL §6.1.2.3.1.20, observed in Excel).
    private static RuntimeSemanticsEvaluationResult<VBStringValue> Text(VBTypedValue number, bool nonNegative)
    {
        var text = ValueConversions.ToText(number, CultureInfo.InvariantCulture);
        return text.Value is VBStringValue s
            ? Succeed(new VBStringValue((nonNegative ? " " : string.Empty) + WithoutLeadingZero(s.Value)))
            : Fail<VBStringValue>(text.Error ?? VBRuntimeErrorId.TypeMismatch, "The number has no text.");
    }

    // the text of a number, with "." as its decimal separator, as MS-VBA's Str and Write # write it: without the zero before the decimal point of a number
    // between -1 and 1 (0.5 is .5, -0.25 is -.25). Anything else is left as it is.
    internal static string WithoutLeadingZero(string text)
        => text.StartsWith("0.", StringComparison.Ordinal) ? text[1..]
            : text.StartsWith("-0.", StringComparison.Ordinal) ? "-" + text[2..]
            : text;

    // MS-VBAL 6.1.2.3.1.12: the String that is the result of the Long error code Let-coerced to String - a whole number,
    // which no regional setting writes differently, so it is written invariantly whatever the session's environment.
    private static string ErrorCodeText(VBErrorValue error)
        => ValueConversions.ToText(new VBLongValue(error.Value), CultureInfo.InvariantCulture).Value is VBStringValue code ? code.Value : string.Empty;

    // the length of the number text begins with, 0 for none: an optional sign, then digits with an optional decimal point after them or among them, or a
    // decimal point and digits, then an exponent of e, E, d or D with an optional sign, read only when digits follow it. The digits are the ASCII ones.
    // Input # reads the number an item starts with by it too (InputNumber).
    internal static int LeadingNumberLength(ReadOnlySpan<char> text)
    {
        var index = text is ['+' or '-', ..] ? 1 : 0;
        var integral = index;
        while (index < text.Length && char.IsAsciiDigit(text[index]))
        {
            index++;
        }

        var digits = index - integral;
        if (index < text.Length && text[index] == '.')
        {
            var fraction = ++index;
            while (index < text.Length && char.IsAsciiDigit(text[index]))
            {
                index++;
            }

            digits += index - fraction;
        }

        if (digits == 0)
        {
            return 0;
        }

        if (index < text.Length && text[index] is 'e' or 'E' or 'd' or 'D')
        {
            var exponent = index + 1 < text.Length && text[index + 1] is '+' or '-' ? index + 2 : index + 1;
            var end = exponent;
            while (end < text.Length && char.IsAsciiDigit(text[end]))
            {
                end++;
            }

            if (end > exponent)
            {
                index = end;
            }
        }

        return index;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// "Returns the numbers contained in a string as a Double. The Val function stops reading the string at the
    /// first character it can't recognize as part of a number … Blanks, tabs, and linefeed characters are
    /// stripped from the argument" (<strong>MS-VBAL §6.1.2.3.1.21</strong>).
    /// </remarks>
    public RuntimeSemanticsEvaluationResult<VBDoubleValue> Val(VBStringValue value)
        => ValueOf(value.Value, out var number, out var overflow)
            ? Succeed(new VBDoubleValue(number))
            : Fail<VBDoubleValue>(VBRuntimeErrorId.Overflow, overflow!);

    /// <summary>
    /// <c>Val</c> of a <c>String</c> held as text (<strong>MS-VBAL §6.1.2.3.1.21</strong>): the number it begins with, what <see cref="Val"/> returns
    /// for it.
    /// </summary>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <param name="number">The number, 0 when the text begins with none.</param>
    /// <returns><see langword="false"/> for a number that does not fit the type it is read as: <see cref="Val"/> raises error 6.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(Val))]
    public static bool ValueOf(string? text, out double number) => ValueOf(text, out number, out _);

    /// <summary>
    /// <c>CByte</c> of a <c>String</c> held as text (<strong>MS-VBAL §6.1.2.3.1.2</strong>): the text Let-coerced to a <c>Byte</c>, what
    /// <see cref="CByte"/> returns for it. Compiled code calls it in place of <see cref="CByte"/> (<see cref="StdLibIntrinsicAttribute"/>).
    /// </summary>
    /// <param name="session">The session, whose regional settings the number is written by.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <param name="number">The number.</param>
    /// <returns><see langword="false"/> for a text that is no number or one out of the type's range: <see cref="CByte"/> raises the error.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(CByte))]
    public static bool ByteOf(IRuntimeSession session, string? text, out byte number)
    {
        var read = TryNumberOf(session, text, VBByteType.TypeInfo, out var integral, out _);
        number = (byte)integral;
        return read;
    }

    /// <summary>
    /// <c>CInt</c> of a <c>String</c> held as text (<strong>MS-VBAL §6.1.2.3.1.7</strong>): the text Let-coerced to an <c>Integer</c>, what
    /// <see cref="CInt"/> returns for it. Compiled code calls it in place of <see cref="CInt"/> (<see cref="StdLibIntrinsicAttribute"/>).
    /// </summary>
    /// <param name="session">The session, whose regional settings the number is written by.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <param name="number">The number.</param>
    /// <returns><see langword="false"/> for a text that is no number or one out of the type's range: <see cref="CInt"/> raises the error.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(CInt))]
    public static bool IntegerOf(IRuntimeSession session, string? text, out short number)
    {
        var read = TryNumberOf(session, text, VBIntegerType.TypeInfo, out var integral, out _);
        number = (short)integral;
        return read;
    }

    /// <summary>
    /// <c>CLng</c> of a <c>String</c> held as text (<strong>MS-VBAL §6.1.2.3.1.8</strong>): the text Let-coerced to a <c>Long</c>, what
    /// <see cref="CLng"/> returns for it. Compiled code calls it in place of <see cref="CLng"/> (<see cref="StdLibIntrinsicAttribute"/>).
    /// </summary>
    /// <param name="session">The session, whose regional settings the number is written by.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <param name="number">The number.</param>
    /// <returns><see langword="false"/> for a text that is no number or one out of the type's range: <see cref="CLng"/> raises the error.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(CLng))]
    public static bool LongOf(IRuntimeSession session, string? text, out int number)
    {
        var read = TryNumberOf(session, text, VBLongType.TypeInfo, out var integral, out _);
        number = (int)integral;
        return read;
    }

    /// <summary>
    /// <c>CLngLng</c> of a <c>String</c> held as text (<strong>MS-VBAL §6.1.2.3.1.9</strong>): the text Let-coerced to a <c>LongLong</c>, what
    /// <see cref="CLngLng"/> returns for it. Compiled code calls it in place of <see cref="CLngLng"/> (<see cref="StdLibIntrinsicAttribute"/>).
    /// </summary>
    /// <param name="session">The session, whose regional settings the number is written by.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <param name="number">The number.</param>
    /// <returns><see langword="false"/> for a text that is no number or one out of the type's range: <see cref="CLngLng"/> raises the error.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(CLngLng))]
    public static bool LongLongOf(IRuntimeSession session, string? text, out long number)
        => TryNumberOf(session, text, VBLongLongType.TypeInfo, out number, out _);

    /// <summary>
    /// <c>CSng</c> of a <c>String</c> held as text (<strong>MS-VBAL §6.1.2.3.1.11</strong>): the text Let-coerced to a <c>Single</c>, what
    /// <see cref="CSng"/> returns for it. Compiled code calls it in place of <see cref="CSng"/> (<see cref="StdLibIntrinsicAttribute"/>).
    /// </summary>
    /// <param name="session">The session, whose regional settings the number is written by.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <param name="number">The number.</param>
    /// <returns><see langword="false"/> for a text that is no number or one out of the type's range: <see cref="CSng"/> raises the error.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(CSng))]
    public static bool SingleOf(IRuntimeSession session, string? text, out float number)
    {
        var read = TryNumberOf(session, text, VBSingleType.TypeInfo, out _, out var floating);
        number = (float)floating;
        return read;
    }

    /// <summary>
    /// <c>CDbl</c> of a <c>String</c> held as text (<strong>MS-VBAL §6.1.2.3.1.5</strong>): the text Let-coerced to a <c>Double</c>, what
    /// <see cref="CDbl"/> returns for it. Compiled code calls it in place of <see cref="CDbl"/> (<see cref="StdLibIntrinsicAttribute"/>).
    /// </summary>
    /// <param name="session">The session, whose regional settings the number is written by.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <param name="number">The number.</param>
    /// <returns><see langword="false"/> for a text that is no number or one out of the type's range: <see cref="CDbl"/> raises the error.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(CDbl))]
    public static bool DoubleOf(IRuntimeSession session, string? text, out double number)
        => TryNumberOf(session, text, VBDoubleType.TypeInfo, out _, out number);

    /// <summary>
    /// <c>CCur</c> of a <c>String</c> held as text (<strong>MS-VBAL §6.1.2.3.1.3</strong>): the text Let-coerced to a <c>Currency</c>, what
    /// <see cref="CCur"/> returns for it. Compiled code calls it in place of <see cref="CCur"/> (<see cref="StdLibIntrinsicAttribute"/>).
    /// </summary>
    /// <param name="session">The session, whose regional settings the number is written by.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <param name="number">The <c>Currency</c>, as its ten-thousandths.</param>
    /// <returns><see langword="false"/> for a text that is no number or one out of the type's range: <see cref="CCur"/> raises the error.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(CCur))]
    public static bool CurrencyOf(IRuntimeSession session, string? text, [StdLibCurrency] out long number)
        => TryNumberOf(session, text, VBCurrencyType.TypeInfo, out number, out _);

    /// <summary>
    /// <c>CDate</c> of a <c>String</c> held as text (<strong>MS-VBAL §6.1.2.3.1.4</strong>): the text Let-coerced to a <c>Date</c>, what
    /// <see cref="CDate"/> returns for it. Compiled code calls it in place of <see cref="CDate"/> (<see cref="StdLibIntrinsicAttribute"/>).
    /// </summary>
    /// <param name="session">The session, whose regional settings the text is read by.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    /// <param name="serial">The serial of the <c>Date</c>.</param>
    /// <returns><see langword="false"/> for a text that is neither a date nor a date's serial: <see cref="CDate"/> raises the error.</returns>
    [StdLibIntrinsic(typeof(IStdConversionModule), nameof(CDate))]
    public static bool DateOf(IRuntimeSession session, string? text, [StdLibDate] out double serial)
        => ValueConversions.TextToDate(text, session.Environment.Regional, out serial) is null;

    // the payload of the number a text is Let-coerced to (ValueConversions.TextToNumber); false for an error, which the function's call raises.
    private static bool TryNumberOf(IRuntimeSession session, string? text, VBNumericType destination, out long integral, out double floating)
        => ValueConversions.TextToNumber(text, destination, session.Environment.Regional, out integral, out floating) is null;

    // the number, or false and what overflows.
    private static bool ValueOf(string? value, out double number, out string? overflow)
    {
        // "Blanks, tabs, and linefeed characters are stripped from the argument": a text with none is read as it is.
        var text = value ?? string.Empty;
        if (text.AsSpan().IndexOfAny(" \t\n\r") >= 0)
        {
            text = new string([.. text.Where(c => c is not (' ' or '\t' or '\n' or '\r'))]);
        }

        (number, overflow) = (0, null);

        // "If Value is the 0 length String data value return the Double data value 0."
        if (text.Length == 0)
        {
            return true;
        }

        // "the function recognizes the radix prefixes &O (for octal) and &H (for hexadecimal)."
        if (text.Length >= 2 && text[0] == '&' && char.ToUpperInvariant(text[1]) is 'H' or 'O')
        {
            if (Prefixed(text[2..], char.ToUpperInvariant(text[1]) == 'H' ? 16 : 8) is not { } prefixed)
            {
                overflow = $"'{text}' does not fit the integer it is read as.";
                return false;
            }

            number = prefixed;
            return true;
        }

        var length = LeadingNumberLength(text);
        if (length == 0)
        {
            return true;
        }

        // the number read where it is in the text; one whose exponent is written with a d or a D is read as a copy written with an e.
        var leading = text.AsSpan(0, length);
        number = leading.IndexOfAny('d', 'D') < 0
            ? double.Parse(leading, Numbers, CultureInfo.InvariantCulture)
            : double.Parse(leading.ToString().Replace('d', 'e').Replace('D', 'e'), Numbers, CultureInfo.InvariantCulture);
        if (double.IsInfinity(number))
        {
            (number, overflow) = (0, $"'{leading}' is not a Double.");
            return false;
        }

        return true;
    }

    // what a number Val reads is written with: a sign, a decimal point and an exponent.
    private const NumberStyles Numbers = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;

    // MS-VBA reads the digits of a radix number as the bits of an integer, typed by its width and by the type-declaration character after them, if any, much
    // as a radix literal is (MS-VBAL §3.3.2), and the Double is that integer's value (observed in Excel). More than 64 bits
    // overflow (6), whatever follows. Unsuffixed, the low 32 bits are an Integer when 16 bits hold them and a Long when they do not: &HFFFF is -1, &H123456789 is
    // &H23456789, &H800008000 is -32768. % is an Integer: up to 32 bits it is the Long they are, which 16 bits must hold (an Overflow), and more than 32 are
    // the low 16 bits (&H800008000% is -32768); & the low 32 bits of a Long; ^ a LongLong; ! # @ a Long when 32 bits hold them, and a
    // LongLong when they do not (&H8000! is 32768, &HFFFFFFFF! is -1). Null when the bits overflow.
    private static double? Prefixed(string text, int radix)
    {
        var bits = 0UL;
        var index = 0;
        for (; index < text.Length; index++)
        {
            var digit = char.ToUpperInvariant(text[index]);
            var place = digit is >= '0' and <= '9' ? digit - '0'
                : digit is >= 'A' and <= 'F' ? digit - 'A' + 10
                : radix;
            if (place >= radix)
            {
                break;
            }

            if (bits > (ulong.MaxValue - (ulong)place) / (ulong)radix)
            {
                return null;
            }

            bits = bits * (ulong)radix + (ulong)place;
        }

        return (index < text.Length ? text[index] : '\0') switch
        {
            '%' when bits <= 0xFFFF => unchecked((short)(ushort)bits),
            '%' when bits > 0xFFFFFFFF => unchecked((short)bits),
            '%' => unchecked((int)(uint)bits) is >= short.MinValue and <= short.MaxValue ? unchecked((int)(uint)bits) : null,
            '&' => unchecked((int)(uint)bits),
            '^' => unchecked((long)bits),
            '!' or '#' or '@' => bits <= 0xFFFFFFFF ? unchecked((int)(uint)bits) : unchecked((long)bits),
            _ => unchecked((uint)bits) <= 0xFFFF ? unchecked((short)(ushort)bits) : unchecked((int)(uint)bits),
        };
    }

    // a Variant holds whatever it was given, another Variant included, so this goes all the way down.
    private static VBTypedValue Unwrapped(VBVariantValue expression)
    {
        VBTypedValue value = expression;
        while (value is VBVariantValue { TypedValue: var wrapped })
        {
            value = wrapped;
        }

        return value;
    }

    private RuntimeSemanticsEvaluationResult<TValue> ToNumeric<TValue>(VBVariantValue expression, VBNumericType destination, bool errorAsCode)
        where TValue : VBTypedValue
        => Convert<TValue>(expression, source => ValueConversions.ToNumeric(source, destination, session.Environment.Regional), destination.Name, errorAsCode);

    // "If the value of Expression is an Error data value then return the [type] data value that is the result of
    // the Long error code of the Error data value being Let-coerced to [type]" - the error code stands in for the
    // Error, so `CInt(CVErr(13))` is 13, not a type mismatch.
    // An object is converted as its simple data value (MS-VBAL 5.5.1.2.13), as Let-coercing it would be.
    private RuntimeSemanticsEvaluationResult<TValue> Convert<TValue>(
        VBVariantValue expression, Func<VBTypedValue, ValueConversionResult> conversion, string destinationName, bool errorAsCode,
        Func<VBRuntimeErrorInfo, VBRuntimeErrorInfo>? overflow = null)
        where TValue : VBTypedValue
    {
        var read = ObjectDefaultMember.ValueOf(session, expression);
        if (!read.IsSuccess)
        {
            return RuntimeSemanticsEvaluationResult<TValue>.Error(read.ErrorInfo!);
        }

        var source = read.Result!;
        if (errorAsCode && source is VBErrorValue error)
        {
            source = new VBLongValue(error.Value);
        }

        var converted = conversion(source);
        if (converted.IsSuccess && converted.Value is TValue value)
        {
            return Succeed(value);
        }

        // a pair of types with no conversion between them is what a Let-coercion reports as a type mismatch.
        var failure = VBRuntimeErrorInfo.For(converted.Error ?? VBRuntimeErrorId.TypeMismatch, default,
            $"A value of type {source.TypeInfo.Name} cannot be converted to {destinationName}.");
        return RuntimeSemanticsEvaluationResult<TValue>.Error(
            converted.Error is VBRuntimeErrorId.Overflow && overflow is not null ? overflow(failure) : failure);
    }
}
