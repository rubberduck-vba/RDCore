using RDCore.External.Automation;
using RDCore.Forms.Model;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Runtime;
using System.Globalization;
using System.Runtime.InteropServices;

namespace RDCore.External.Forms.RDForms;

// the values of RDForms' model, as the automation servers' neutral values are: what a property holds or an event is raised with, and what a program assigns.
internal static class RDFormsValues
{
    private const int NotImplemented = unchecked((int)0x80004001);
    public const int TypeMismatch = unchecked((int)0x80020005);
    public const int Overflow = unchecked((int)0x8002000A);

    // VB error 380, which a control raises for a value its property cannot take.
    public const int InvalidPropertyValue = unchecked((int)0x800A017C);

    // VB error 94, Invalid use of Null: a Null where a number is needed.
    private const int InvalidUseOfNull = unchecked((int)0x800A005E);

    // an argument a program gives a method: a Single, Double, String or Boolean parameter takes it let-coerced to its type (MS-VBAL §5.5.1.2); a String
    // or Boolean one takes Null as it is, which the form's window refuses with 94. An Integer or Long parameter, a Variant one, or an argument past the
    // parameters, takes it as it is, for the window to let-coerce once it has checked what comes first.
    public static FormValue ArgumentOf(object? value, MethodParameter? parameter, ILetCoercion coercion) => parameter?.TypeName switch
    {
        "Single" => FormValue.FromSingle(SingleOf(value, coercion)),
        "Double" => FormValue.FromDouble((double)LetCoerced(value, VBDoubleType.TypeInfo, coercion)),
        "String" or "Boolean" when value is DBNull => FormValue.Null,
        "String" => FormValue.FromString(TextOf(value, coercion)),
        "Boolean" => FormValue.FromBoolean((bool)LetCoerced(value, VBBooleanType.TypeInfo, coercion)),
        "Picture" => FormValue.FromObject(RDFormsPictures.BytesOf(value)),
        _ => VariantOf(value),
    };

    // what a program gives the ItemsSource of a ListBox or a ComboBox: an array of one dimension, a row for each element, or of two, the rows, then the cells of
    // each, whatever its bounds and the type of its elements. The window refuses any other value, Empty and an array never
    // sized apart, which clear the list.
    public static FormValue RowsOf(object? value)
    {
        if (value is not Array { Rank: 1 or 2 } array)
        {
            return VariantOf(value);
        }

        var (isTable, row0) = (array.Rank == 2, array.GetLowerBound(0));
        var rows = new FormValue[array.GetLength(0), isTable ? array.GetLength(1) : 1];
        for (var row = 0; row < rows.GetLength(0); row++)
        {
            for (var column = 0; column < rows.GetLength(1); column++)
            {
                rows[row, column] = VariantOf(isTable ? array.GetValue(row0 + row, array.GetLowerBound(1) + column) : array.GetValue(row0 + row));
            }
        }

        return FormValue.FromObject(rows);
    }

    public static string TextOf(object? value, ILetCoercion coercion) => (string)LetCoerced(value, VBStringType.TypeInfo, coercion);

    public static float SingleOf(object? value, ILetCoercion coercion) => (float)LetCoerced(value, VBSingleType.TypeInfo, coercion);

    public static int LongOf(object? value, ILetCoercion coercion) => (int)LetCoerced(value, VBLongType.TypeInfo, coercion);

    public static short IntegerOf(object? value, ILetCoercion coercion) => (short)LetCoerced(value, VBIntegerType.TypeInfo, coercion);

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

    // what a program gives, as the program's own assignment to a variable of the type makes it; what it does not make is the error the assignment raises. An
    // object is read for its default member before this (RDFormsAutomationServer.ValueOf).
    public static object LetCoerced(object? value, VBType type, ILetCoercion coercion) => coercion.LetCoerce(value, type, out var result) switch
    {
        0 => result!,
        6 => throw new AutomationException(Overflow, "Overflow"),
        94 => throw new AutomationException(InvalidUseOfNull, "Invalid use of Null"),
        _ => throw new AutomationException(TypeMismatch, "Type mismatch"),
    };

    // what a program assigns to a property, as the model's property holds it: let-coerced to the type the library declares the property, as an early-bound
    // assignment is, then held as the model does, such as a Left, a Single, in a double. A late-bound one reaches the server with the value as the program
    // holds it, and the server is the one that knows the type. A Nullable property takes a Variant's Null and Empty as its own.
    public static object? ModelValueOf(object? value, Type type, VBNumericType? declared, ILetCoercion coercion)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return value is null or DBNull ? null : ModelValueOf(value, underlying, declared, coercion);
        }

        if (type.IsEnum)
        {
            var constant = Enum.ToObject(type, LetCoerced(value, TypeOf(Enum.GetUnderlyingType(type)), coercion));
            // one of flags takes a sum of its members too, and its property says which sums it accepts (380).
            return type.IsDefined(typeof(FlagsAttribute), inherit: false) || Enum.IsDefined(type, constant)
                ? constant
                : throw new AutomationException(InvalidPropertyValue, "Invalid property value");
        }

        if (type == typeof(FormColor))
        {
            return FormColor.TryFromOle(LongOf(value, coercion), out var color)
                ? color
                : throw new AutomationException(InvalidPropertyValue, "Invalid property value");
        }

        var held = TypeOf(type);
        return LetCoerced(declared is not null && held is VBNumericType ? LetCoerced(value, declared, coercion) : value, held, coercion);
    }

    // the type of the language a type of the model's holds. A property of any other type takes no value.
    private static VBType TypeOf(Type type) => Type.GetTypeCode(type) switch
    {
        TypeCode.Boolean => VBBooleanType.TypeInfo,
        TypeCode.Byte => VBByteType.TypeInfo,
        TypeCode.Int16 => VBIntegerType.TypeInfo,
        TypeCode.Int32 => VBLongType.TypeInfo,
        TypeCode.Single => VBSingleType.TypeInfo,
        TypeCode.Double => VBDoubleType.TypeInfo,
        TypeCode.String => VBStringType.TypeInfo,
        _ => throw new AutomationException(TypeMismatch, "Type mismatch"),
    };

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
            Pages pages => form.HandleOf(pages.MultiPage).PagesAs(pages),
            ContainerControls held => form.HandleOf(held.Container).ContainedAs(held),
            FormValue[,] cells => RowsOf(cells, form, source),
            // a DataGrid's ItemsSource: a copy of the program's rows.
            Array rows => rows,
            null => Nothing,
            var other => throw new AutomationException(NotImplemented, $"An object of RDForms' class {other.GetType().Name} cannot be given to a program."),
        },
        _ => null,
    };

    // the rows of a ListBox or a ComboBox, as an array of Variants.
    private static object?[,] RowsOf(FormValue[,] cells, RDFormsForm form, ComponentInstance source)
    {
        var rows = new object?[cells.GetLength(0), cells.GetLength(1)];
        for (var row = 0; row < rows.GetLength(0); row++)
        {
            for (var column = 0; column < rows.GetLength(1); column++)
            {
                rows[row, column] = ToNeutral(cells[row, column], form, source);
            }
        }

        return rows;
    }

    // what a handler left in an argument, as the kind the event raised it with: an argument it cannot hold is left as it was raised.
    public static FormValue FromNeutral(object? value, FormValue raised, ILetCoercion coercion)
        => TypeOf(raised.Kind) is { } type && coercion.LetCoerce(value, type, out var result) == 0 ? VariantOf(result) : raised;

    private static VBType? TypeOf(FormValueKind kind) => kind switch
    {
        FormValueKind.Boolean => VBBooleanType.TypeInfo,
        FormValueKind.Byte => VBByteType.TypeInfo,
        FormValueKind.Integer => VBIntegerType.TypeInfo,
        FormValueKind.Long => VBLongType.TypeInfo,
        FormValueKind.LongLong => VBLongLongType.TypeInfo,
        FormValueKind.Single => VBSingleType.TypeInfo,
        FormValueKind.Double => VBDoubleType.TypeInfo,
        FormValueKind.Currency => VBCurrencyType.TypeInfo,
        FormValueKind.Decimal => VBDecimalType.TypeInfo,
        FormValueKind.Date => VBDateType.TypeInfo,
        FormValueKind.String => VBStringType.TypeInfo,
        _ => null,
    };
}
