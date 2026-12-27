using RDCore.External.Automation;
using RDCore.Forms.Model;
using System.Globalization;
using System.Runtime.InteropServices;

namespace RDCore.External.Forms.RDForms;

// the values of RDForms' model, as the automation servers' neutral values are: what a property holds or an event is raised with, and what a program assigns.
internal static class RDFormsValues
{
    private const int NotImplemented = unchecked((int)0x80004001);
    private const int TypeMismatch = unchecked((int)0x80020005);
    public const int Overflow = unchecked((int)0x8002000A);

    // VB error 380, which a control raises for a value its property cannot take.
    public const int InvalidPropertyValue = unchecked((int)0x800A017C);

    // VB error 94, Invalid use of Null: a Null where a number is needed.
    private const int InvalidUseOfNull = unchecked((int)0x800A005E);

    // an argument a program gives a method: a Single, Double, String or Boolean parameter takes it let-coerced to its type (MS-VBAL §5.5.1.2); a String
    // or Boolean one takes Null as it is, which the form's window refuses with 94. An Integer or Long parameter, a Variant one, or an argument past the parameters, takes it as
    // it is, for the method to round and check as VB6 does.
    public static FormValue ArgumentOf(object? value, MethodParameter? parameter, CultureInfo culture) => parameter?.TypeName switch
    {
        "Single" => FormValue.FromSingle(SingleOf(value, culture)),
        "Double" => FormValue.FromDouble(DoubleOf(value, culture)),
        "String" or "Boolean" when value is DBNull => FormValue.Null,
        "String" => FormValue.FromString((string)FromNeutral(value, typeof(string), culture)!),
        "Boolean" => FormValue.FromBoolean((bool)FromNeutral(value, typeof(bool), culture)!),
        "Picture" => FormValue.FromObject(RDFormsPictures.BytesOf(value)),
        _ => VariantOf(value),
    };

    public static float SingleOf(object? value, CultureInfo culture)
    {
        var number = DoubleOf(value, culture);
        return Math.Abs(number) <= float.MaxValue ? (float)number : throw new AutomationException(Overflow, "Overflow");
    }

    private static double DoubleOf(object? value, CultureInfo culture) => Unwrapped(value) switch
    {
        null => 0d,
        DBNull => throw new AutomationException(InvalidUseOfNull, "Invalid use of Null"),
        bool truth => truth ? -1d : 0d,
        DateTime date => date.ToOADate(),
        var other => (double)FromNeutral(other, typeof(double), culture)!,
    };

    private static FormValue VariantOf(object? value) => value switch
    {
        null => FormValue.Empty,
        DBNull => FormValue.Null,
        bool truth => FormValue.FromBoolean(truth),
        byte number => FormValue.FromByte(number),
        short number => FormValue.FromInteger(number),
        int number => FormValue.FromLong(number),
        long number => FormValue.FromLongLong(number),
        float number => FormValue.FromSingle(number),
        double number => FormValue.FromDouble(number),
        decimal number => FormValue.FromDecimal(number),
        DateTime date => FormValue.FromDate(date),
        string text => FormValue.FromString(text),
        ErrorWrapper error => FormValue.FromError(error.ErrorCode),
        RDFormsObject held => FormValue.FromObject(held.Component),
        RDFormsItem held => FormValue.FromObject(held.Item),
        _ when IsNothing(value) => FormValue.FromObject(null),
        _ when Unwrapped(value) is decimal currency => FormValue.FromCurrency(currency),
        _ => FormValue.FromObject(value),
    };

    // a property's value, as a server answers it: an enumeration is its number, and a colour its OLE_COLOR. A value of a type no program can hold yet is no value.
    public static bool TryToNeutral(object? value, out object? neutral)
    {
        switch (value)
        {
            case null:
                neutral = null;
                return true;
            case Enum constant:
                neutral = Convert.ChangeType(constant, Enum.GetUnderlyingType(constant.GetType()), CultureInfo.InvariantCulture);
                return true;
            case FormColor color:
                neutral = color.ToOle();
                return true;
            case string or bool or byte or short or int or long or float or double or decimal or DateTime:
                neutral = value;
                return true;
            default:
                neutral = null;
                return false;
        }
    }

    // what a program assigns to a property, as the property's type holds it: let-coerced to that type (MS-VBAL §5.5.1.2), as an early-bound assignment is.
    // A late-bound one reaches the server with the value as the program holds it, and the server is the one that knows the type. A Nullable property takes
    // a Variant's Null and Empty as its own.
    public static object? LetCoerced(object? value, Type type, CultureInfo culture)
    {
        var source = Unwrapped(value);
        if (Nullable.GetUnderlyingType(type) is not null)
        {
            return FromNeutral(source, type, culture);
        }

        // MS-VBAL §5.5.1.2.10: Null is let-coerced to no type but a Variant: invalid use of Null.
        if (source is DBNull)
        {
            throw new AutomationException(InvalidUseOfNull, "Invalid use of Null");
        }

        // MS-VBAL §5.5.1.2.11: Empty is the zero-length string, False, or the number 0.
        source ??= type == typeof(string) ? string.Empty : type == typeof(bool) ? false : type == typeof(DateTime) ? DateTime.FromOADate(0) : (object)0;

        // MS-VBAL §5.5.1.2.2 and §5.5.1.2.3: a Boolean is -1 or 0 as a number, and a Date is its serial number.
        source = source switch
        {
            bool truth when type != typeof(bool) && type != typeof(string) => (short)(truth ? -1 : 0),
            DateTime date when type != typeof(DateTime) && type != typeof(string) => date.ToOADate(),
            _ => source,
        };

        // MS-VBAL §5.5.1.2.4: a String is True or False by its text, or by being a number that is not 0; any other text is a type mismatch.
        return type == typeof(bool) && source is string text
            ? bool.TryParse(text, out var named)
                ? named
                : double.TryParse(text, NumberStyles.Float, culture, out var number) ? number != 0 : throw new AutomationException(TypeMismatch, "Type mismatch")
            : FromNeutral(source, type, culture);
    }

    // what a program gives a member that takes a Variant (an index, a name), as the type the member needs it. A property's assignment is LetCoerced.
    public static object? FromNeutral(object? value, Type type, CultureInfo culture)
    {
        try
        {
            if (type == typeof(string))
            {
                // an object has no text of its own: a type mismatch, and never the name of its .NET class.
                return Unwrapped(value) is var text and (null or IConvertible)
                    ? Convert.ToString(text, culture) ?? string.Empty
                    : throw new AutomationException(TypeMismatch, "Type mismatch");
            }

            // a Nullable property, such as a CheckBox's Value (True, False or Null): Null is null, and any other value is the underlying type's.
            if (Nullable.GetUnderlyingType(type) is { } underlying)
            {
                return Unwrapped(value) is null or DBNull ? null : FromNeutral(value, underlying, culture);
            }

            if (type.IsEnum)
            {
                var number = Convert.ChangeType(Unwrapped(value), Enum.GetUnderlyingType(type), culture);
                var constant = Enum.ToObject(type, number!);
                return Enum.IsDefined(type, constant) ? constant : throw new AutomationException(InvalidPropertyValue, "Invalid property value");
            }

            if (type == typeof(FormColor))
            {
                return FormColor.TryFromOle(Convert.ToInt32(Unwrapped(value), culture), out var color)
                    ? color
                    : throw new AutomationException(InvalidPropertyValue, "Invalid property value");
            }

            return Convert.ChangeType(Unwrapped(value), type, culture);
        }
        catch (OverflowException)
        {
            throw new AutomationException(Overflow, "Overflow");
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException)
        {
            throw new AutomationException(TypeMismatch, "Type mismatch");
        }
    }

    // CS0618: a CurrencyWrapper is how the automation servers' values tell a Currency from a Decimal.
#pragma warning disable CS0618
    public static object? Unwrapped(object? value) => value is CurrencyWrapper currency ? currency.WrappedObject : value;

    public static object CurrencyOf(decimal value) => new CurrencyWrapper(value);

    // whether a value is an object a server holds: neither a value, nor an array, nor what stands for a value or for Nothing. CA1416: a wrapper's type asks
    // nothing of COM, whatever the platform.
#pragma warning disable CA1416
    public static bool IsServerObject(object? value)
        => value is not (null or Array or System.Reflection.Missing or CurrencyWrapper or ErrorWrapper or DispatchWrapper or UnknownWrapper or IConvertible);
#pragma warning restore CA1416
#pragma warning restore CS0618

    // a reference to no object, which is not Empty (null). CA1416: a wrapper of no object asks nothing of COM, whatever the platform.
#pragma warning disable CA1416
    public static object Nothing => new DispatchWrapper(null);

    public static bool IsNothing(object? value) => value is DispatchWrapper { WrappedObject: null };
#pragma warning restore CA1416

    // what an event of a component is raised with, or a member of it returns, as the session's side of it is given it. An object of the model's is given as its
    // handle, never as itself: the platform's own server would read and write a .NET object's properties by reflection.
    public static object? ToNeutral(FormValue value, RDFormsForm form, ComponentInstance source) => value.Kind switch
    {
        FormValueKind.Empty => null,
        FormValueKind.Null => DBNull.Value,
        FormValueKind.Boolean => value.AsBoolean(),
        FormValueKind.Byte => value.AsByte(),
        FormValueKind.Integer => value.AsInteger(),
        FormValueKind.Long => value.AsLong(),
        FormValueKind.LongLong => value.AsLongLong(),
        FormValueKind.Single => value.AsSingle(),
        FormValueKind.Double => value.AsDouble(),
        FormValueKind.Currency => CurrencyOf(value.AsCurrency()),
        FormValueKind.Decimal => value.AsDecimal(),
        FormValueKind.Date => value.AsDate(),
        FormValueKind.String => value.AsString(),
        FormValueKind.Error => new ErrorWrapper(value.AsError()),
        FormValueKind.Object => value.AsObject() switch
        {
            ComponentInstance component => form.HandleOf(component),
            ItemCollection items => form.Items.HandleOf(items),
            ComponentItem item => form.Items.HandleOf(source, item),
            // a DataGrid's ItemsSource: a copy of the program's rows.
            Array rows => rows,
            null => Nothing,
            var other => throw new AutomationException(NotImplemented, $"An object of RDForms' class {other.GetType().Name} cannot be given to a program."),
        },
        _ => null,
    };

    // what a handler left in an argument, as the kind the event raised it with: an argument it cannot hold is left as it was raised.
    public static FormValue FromNeutral(object? value, FormValue raised)
    {
        try
        {
            var invariant = CultureInfo.InvariantCulture;
            // a Boolean is -1 or 0 as a number, as VBA's own coercion makes it.
            var unwrapped = Unwrapped(value) is bool truth && raised.Kind is not FormValueKind.Boolean and not FormValueKind.String ? (truth ? -1 : 0) : Unwrapped(value);
            return raised.Kind switch
            {
                FormValueKind.Boolean => FormValue.FromBoolean(Convert.ToBoolean(unwrapped, invariant)),
                FormValueKind.Byte => FormValue.FromByte(Convert.ToByte(unwrapped, invariant)),
                FormValueKind.Integer => FormValue.FromInteger(Convert.ToInt16(unwrapped, invariant)),
                FormValueKind.Long => FormValue.FromLong(Convert.ToInt32(unwrapped, invariant)),
                FormValueKind.LongLong => FormValue.FromLongLong(Convert.ToInt64(unwrapped, invariant)),
                FormValueKind.Single => FormValue.FromSingle(Convert.ToSingle(unwrapped, invariant)),
                FormValueKind.Double => FormValue.FromDouble(Convert.ToDouble(unwrapped, invariant)),
                FormValueKind.Currency => FormValue.FromCurrency(Convert.ToDecimal(unwrapped, invariant)),
                FormValueKind.Decimal => FormValue.FromDecimal(Convert.ToDecimal(unwrapped, invariant)),
                FormValueKind.Date => FormValue.FromDate(Convert.ToDateTime(unwrapped, invariant)),
                FormValueKind.String => FormValue.FromString(Convert.ToString(unwrapped, invariant) ?? string.Empty),
                _ => raised,
            };
        }
        catch (Exception exception) when (exception is OverflowException or FormatException or InvalidCastException)
        {
            return raised;
        }
    }
}
