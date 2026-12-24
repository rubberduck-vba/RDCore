using RDCore.External.Automation;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace RDCore.External.Protocol;

/// <summary>
/// What a value that crosses to or from the external host is.
/// </summary>
/// <remarks>
/// The neutral values of <see cref="IAutomationServer"/>, one kind each: a server tells apart what the language tells apart - a <c>Currency</c> from a <c>Decimal</c>, an
/// <c>Error</c> from a <c>Long</c> - and so does the wire. A kind fits a byte, which is how a packed array carries it
/// (<see cref="ExternalValue.ElementKinds"/>).
/// </remarks>
public enum ExternalValueKind : byte
{
    /// <summary>An <c>Empty</c>: <see langword="null"/>.</summary>
    Empty,

    /// <summary>A <c>Null</c>: <see cref="DBNull"/>.</summary>
    Null,

    /// <summary>An argument that was left out: <see cref="Missing"/>.</summary>
    Missing,

    /// <summary>An object reference to no object: an empty <see cref="DispatchWrapper"/>.</summary>
    Nothing,

    /// <summary>A <see cref="bool"/>.</summary>
    Boolean,

    /// <summary>A <see cref="byte"/>.</summary>
    Byte,

    /// <summary>A <see cref="sbyte"/>, which a server may return and the language has no type of.</summary>
    SByte,

    /// <summary>A <see cref="short"/>.</summary>
    Integer,

    /// <summary>A <see cref="ushort"/>, which a server may return and the language has no type of.</summary>
    UInt16,

    /// <summary>An <see cref="int"/>.</summary>
    Long,

    /// <summary>A <see cref="uint"/>, which a server may return and the language has no type of.</summary>
    UInt32,

    /// <summary>A <see cref="long"/>.</summary>
    LongLong,

    /// <summary>A <see cref="ulong"/>, which a server may return and the language has no type of.</summary>
    UInt64,

    /// <summary>A <see cref="float"/>.</summary>
    Single,

    /// <summary>A <see cref="double"/>.</summary>
    Double,

    /// <summary>A <c>Currency</c>: a <see cref="CurrencyWrapper"/>.</summary>
    Currency,

    /// <summary>A <see cref="decimal"/>.</summary>
    Decimal,

    /// <summary>A <see cref="DateTime"/>.</summary>
    Date,

    /// <summary>A <see cref="string"/>.</summary>
    String,

    /// <summary>An <c>Error</c>: an <see cref="ErrorWrapper"/>.</summary>
    Error,

    /// <summary>An object the external host holds, by its handle.</summary>
    Object,

    /// <summary>An array, with its bounds and its elements.</summary>
    Array,

    /// <summary>The element type of an array of anything: an array of <see cref="object"/>.</summary>
    Variant,

    /// <summary>
    /// An object of the session, by its identity (<see cref="ExternalValue.Text"/>): what the external host's stand-in for it is, and what the session's
    /// object is again when it comes back (<see cref="Automation.ISessionObjectStandIn"/>).
    /// </summary>
    SessionObject,
}

/// <summary>
/// A value that crosses to or from the external host.
/// </summary>
public sealed record class ExternalValue
{
    /// <summary>
    /// What the value is.
    /// </summary>
    public ExternalValueKind Kind { get; init; }

    /// <summary>
    /// A scalar, written in the invariant culture in a form that reads back as the same value; <see langword="null"/> for any other kind.
    /// </summary>
    public string? Text { get; init; }

    /// <summary>
    /// The handle of an <see cref="ExternalValueKind.Object"/>.
    /// </summary>
    public long Handle { get; init; }

    /// <summary>
    /// What the elements of an <see cref="ExternalValueKind.Array"/> are declared to be.
    /// </summary>
    public ExternalValueKind ElementKind { get; init; }

    /// <summary>
    /// The lower bound of each dimension of an <see cref="ExternalValueKind.Array"/>.
    /// </summary>
    public int[]? LowerBounds { get; init; }

    /// <summary>
    /// The length of each dimension of an <see cref="ExternalValueKind.Array"/>.
    /// </summary>
    public int[]? Lengths { get; init; }

    /// <summary>
    /// The elements of an <see cref="ExternalValueKind.Array"/>, the first subscript varying fastest: the order a <c>SAFEARRAY</c> is laid out in.
    /// <see langword="null"/> when the array crosses packed, as <see cref="ElementKinds"/>, or as its <see cref="Bytes"/>.
    /// </summary>
    public ExternalValue[]? Elements { get; init; }

    /// <summary>
    /// What each element of an <see cref="ExternalValueKind.Array"/> of scalars is, the first subscript varying fastest, one byte an element (an
    /// <see cref="ExternalValueKind"/>): an <c>Empty</c>, a <c>Null</c>, or a scalar whose value is the next of <see cref="Numbers"/> or of
    /// <see cref="Texts"/>, by its kind.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? ElementKinds { get; init; }

    /// <summary>
    /// The values of the elements of <see cref="ElementKinds"/> that a <see cref="double"/> holds exactly, in order: a <c>Boolean</c> as 1 or 0, a
    /// <see cref="byte"/>, a <see cref="sbyte"/>, a <see cref="short"/>, a <see cref="ushort"/>, an <see cref="int"/>, a <see cref="uint"/>, a finite
    /// <see cref="float"/> or <see cref="double"/>, and a date as its day number in OLE Automation. Each is the 8 bytes of its <see cref="double"/>, in
    /// the byte order of the machine, which both ends run on.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? Numbers { get; init; }

    /// <summary>
    /// The values of the other elements of <see cref="ElementKinds"/>, in order, each as <see cref="Text"/> writes it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Texts { get; init; }

    /// <summary>
    /// The memory of a record's runs that cross as their memory (<see cref="NativeField.AsBytes"/>), one after the other in the order of its fields,
    /// beside the values of its other fields: in <see cref="NativeRecord.Values"/>, or in what the function left in them. For an
    /// <see cref="ExternalValueKind.Array"/> of one dimension whose elements are each a <see cref="byte"/>, the elements, in order. Or the memory of a
    /// <c>VARIANT</c> (<see cref="NativeSlot.VariantImage"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? Bytes { get; init; }

    /// <summary>
    /// What a <see cref="ExternalValueKind.SessionObject"/> pictures, when it is a picture of the session's (<see cref="Automation.SessionObjectReference.Picture"/>).
    /// </summary>
    public Automation.SessionPicture? Picture { get; init; }

    /// <summary>
    /// What a <see cref="ExternalValueKind.SessionObject"/> holds, when it is a font of the session's (<see cref="Automation.SessionObjectReference.Font"/>).
    /// </summary>
    public Automation.SessionFont? Font { get; init; }

    // Empty: what a message's value property starts as, and what Empty crosses as. One serves them all: its properties are init-only and its arrays and
    // objects null, so nothing in it can be written into, and reading a message's JSON replaces a property's value with the one it reads.
    internal static ExternalValue Empty { get; } = new();
}

/// <summary>
/// Writes the neutral values of <see cref="IAutomationServer"/> to the wire and reads them back.
/// </summary>
/// <remarks>
/// A value reads back as the value it was written as, of the same type: the two ends of the wire speak the same neutral values, and only an object is not what it was -
/// it is the handle of the object, which only the end that holds the object can turn back into it.
/// </remarks>
public static class ExternalValues
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>
    /// Writes a value.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="handleOf">The handle of an object, which is how an object crosses.</param>
    public static ExternalValue ToWire(object? value, Func<object, long> handleOf) => value switch
    {
        null => ExternalValue.Empty,
        DBNull => new() { Kind = ExternalValueKind.Null },
        Missing => new() { Kind = ExternalValueKind.Missing },
        // CA1416: a DispatchWrapper is the neutral value of an object reference on both ends of the wire. Only wrapping an object asks COM for its IDispatch;
        // reading what a wrapper holds runs on every platform.
#pragma warning disable CA1416
        DispatchWrapper { WrappedObject: null } => new() { Kind = ExternalValueKind.Nothing },
        DispatchWrapper wrapper => new() { Kind = ExternalValueKind.Object, Handle = handleOf(wrapper.WrappedObject) },
#pragma warning restore CA1416
        // an element of an array of objects (IAutomationServer) crosses as the object it holds.
        UnknownWrapper { WrappedObject: null } => new() { Kind = ExternalValueKind.Nothing },
        UnknownWrapper element => ToWire(element.WrappedObject, handleOf),
        _ when TextOf(value) is { } scalar => Scalar(scalar.Kind, scalar.Text),
        Automation.SessionObjectReference { Picture: { } picture } reference
            => new() { Kind = ExternalValueKind.SessionObject, Text = reference.SessionObject, Picture = picture },
        Automation.SessionObjectReference { Font: { } font } reference
            => new() { Kind = ExternalValueKind.SessionObject, Text = reference.SessionObject, Font = font },
        Automation.ISessionObjectStandIn standIn => Scalar(ExternalValueKind.SessionObject, standIn.SessionObject),
        Array array => ToWire(array, handleOf),
        _ => new() { Kind = ExternalValueKind.Object, Handle = handleOf(value) },
    };

    private static ExternalValue Scalar(ExternalValueKind kind, string text) => new() { Kind = kind, Text = text };

    // the kind of a scalar, and its value written in the invariant culture in a form that reads back as the same value; none for any other value.
    private static (ExternalValueKind Kind, string Text)? TextOf(object? value) => value switch
    {
        bool boolean => (ExternalValueKind.Boolean, boolean ? bool.TrueString : bool.FalseString),
        byte @byte => (ExternalValueKind.Byte, @byte.ToString(Invariant)),
        sbyte @sbyte => (ExternalValueKind.SByte, @sbyte.ToString(Invariant)),
        short integer => (ExternalValueKind.Integer, integer.ToString(Invariant)),
        ushort @ushort => (ExternalValueKind.UInt16, @ushort.ToString(Invariant)),
        int @long => (ExternalValueKind.Long, @long.ToString(Invariant)),
        uint @uint => (ExternalValueKind.UInt32, @uint.ToString(Invariant)),
        long longLong => (ExternalValueKind.LongLong, longLong.ToString(Invariant)),
        ulong @ulong => (ExternalValueKind.UInt64, @ulong.ToString(Invariant)),
        float single => (ExternalValueKind.Single, single.ToString("R", Invariant)),
        double @double => (ExternalValueKind.Double, @double.ToString("R", Invariant)),
        decimal @decimal => (ExternalValueKind.Decimal, @decimal.ToString(Invariant)),
        // CS0618: a CurrencyWrapper is what tells a Currency from a Decimal. The late-bound IDispatch marshaller makes a VT_CY of it and of nothing else,
        // and .NET has no other way to ask it for one.
#pragma warning disable CS0618
        CurrencyWrapper currency => (ExternalValueKind.Currency, ((decimal)currency.WrappedObject).ToString(Invariant)),
#pragma warning restore CS0618
        // a date is the number of days it is from the epoch of OLE Automation, which is all a VT_DATE ever is.
        DateTime date => (ExternalValueKind.Date, SerialOf(date).ToString("R", Invariant)),
        string text => (ExternalValueKind.String, text),
        ErrorWrapper error => (ExternalValueKind.Error, error.ErrorCode.ToString(Invariant)),
        _ => null,
    };

    // the kind of a scalar a double holds exactly, and that number: none for any other value, and for a number that is not finite, whose array crosses
    // element by element, each value as its text.
    private static (ExternalValueKind Kind, double Number)? NumberOf(object? value) => value switch
    {
        bool boolean => (ExternalValueKind.Boolean, boolean ? 1 : 0),
        byte @byte => (ExternalValueKind.Byte, @byte),
        sbyte @sbyte => (ExternalValueKind.SByte, @sbyte),
        short integer => (ExternalValueKind.Integer, integer),
        ushort @ushort => (ExternalValueKind.UInt16, @ushort),
        int @long => (ExternalValueKind.Long, @long),
        uint @uint => (ExternalValueKind.UInt32, @uint),
        float single when float.IsFinite(single) => (ExternalValueKind.Single, single),
        double @double when double.IsFinite(@double) => (ExternalValueKind.Double, @double),
        DateTime date => (ExternalValueKind.Date, SerialOf(date)),
        _ => null,
    };

    // a server can hold a date before the year 100, and a Date cannot (MS-VBAL §2.1): it is an overflow, as it is when the server is called in process.
    private static double SerialOf(DateTime date)
    {
        try
        {
            return date.ToOADate();
        }
        catch (OverflowException)
        {
            throw new AutomationException(Overflow, string.Format(CultureInfo.CurrentCulture, ExternalMessages.ValueCannotCross, ExternalValueKind.Date));
        }
    }

    private static bool IsNumber(ExternalValueKind kind) => kind is ExternalValueKind.Boolean or ExternalValueKind.Byte or ExternalValueKind.SByte
        or ExternalValueKind.Integer or ExternalValueKind.UInt16 or ExternalValueKind.Long or ExternalValueKind.UInt32 or ExternalValueKind.Single
        or ExternalValueKind.Double or ExternalValueKind.Date;

    // an array whose elements are all scalars, as the values of a block of cells are, crosses as their kinds, their numbers and their texts: a value of the
    // wire for each element would be most of what such an array costs to cross. An array of bytes of one dimension, as the body of a response is, crosses as
    // its bytes. Any other array crosses element by element.
    private static ExternalValue ToWire(Array array, Func<object, long> handleOf)
    {
        var lowerBounds = Enumerable.Range(0, array.Rank).Select(array.GetLowerBound).ToArray();
        var lengths = Enumerable.Range(0, array.Rank).Select(array.GetLength).ToArray();
        var wire = new ExternalValue
        {
            Kind = ExternalValueKind.Array,
            ElementKind = KindOf(array.GetType().GetElementType()!),
            LowerBounds = lowerBounds,
            Lengths = lengths,
        };

        if (wire.ElementKind == ExternalValueKind.Byte && array.Rank == 1)
        {
            var bytes = new byte[array.Length];
            Buffer.BlockCopy(array, 0, bytes, 0, bytes.Length);
            return wire with { Bytes = bytes };
        }

        var elements = ElementsOf(array, lowerBounds, lengths);
        return Packed(elements) is { } packed
            ? wire with { ElementKinds = packed.Kinds, Numbers = packed.Numbers, Texts = packed.Texts }
            : wire with { Elements = [.. elements.Select(element => ToWire(element, handleOf))] };
    }

    private static (byte[] Kinds, byte[] Numbers, string[] Texts)? Packed(object?[] elements)
    {
        var kinds = new byte[elements.Length];
        var numbers = new double[elements.Length];
        var numberCount = 0;
        var texts = new List<string>();
        for (var index = 0; index < elements.Length; index++)
        {
            switch (elements[index])
            {
                case null:
                    kinds[index] = (byte)ExternalValueKind.Empty;
                    break;

                case DBNull:
                    kinds[index] = (byte)ExternalValueKind.Null;
                    break;

                case var element when NumberOf(element) is { } number:
                    kinds[index] = (byte)number.Kind;
                    numbers[numberCount++] = number.Number;
                    break;

                case var element when TextOf(element) is { } text && !IsNumber(text.Kind):
                    kinds[index] = (byte)text.Kind;
                    texts.Add(text.Text);
                    break;

                default:
                    return null;
            }
        }

        return (kinds, MemoryMarshal.AsBytes(numbers.AsSpan(0, numberCount)).ToArray(), [.. texts]);
    }

    // the elements of an array, the first subscript varying fastest: the order a SAFEARRAY is laid out in.
    private static object?[] ElementsOf(Array array, int[] lowerBounds, int[] lengths)
    {
        var elements = new object?[array.Length];
        var index = 0;
        if (array is object?[,] block)
        {
            for (var column = 0; column < lengths[1]; column++)
            {
                for (var row = 0; row < lengths[0]; row++)
                {
                    elements[index++] = block[lowerBounds[0] + row, lowerBounds[1] + column];
                }
            }

            return elements;
        }

        foreach (var subscripts in Subscripts(lowerBounds, lengths))
        {
            elements[index++] = array.GetValue(subscripts);
        }

        return elements;
    }

    // puts the elements of an array where they are, the first subscript varying fastest (ElementsOf, the other way).
    private static void Place(Array array, object?[] elements, int[] lowerBounds, int[] lengths)
    {
        var index = 0;
        if (array is object?[,] block)
        {
            for (var column = 0; column < lengths[1]; column++)
            {
                for (var row = 0; row < lengths[0]; row++)
                {
                    block[lowerBounds[0] + row, lowerBounds[1] + column] = elements[index++];
                }
            }

            return;
        }

        foreach (var subscripts in Subscripts(lowerBounds, lengths))
        {
            array.SetValue(elements[index++], subscripts);
        }
    }

    /// <summary>
    /// Writes the values of a record's fields that cross as values, beside the memory of its runs that cross as their memory: an array of the values, or
    /// <see cref="ExternalValueKind.Empty"/> when no field crosses as a value.
    /// </summary>
    /// <param name="values">The values, in the order of the record's fields.</param>
    /// <param name="bytes">The memory of the record's runs, one after the other; none when it has none.</param>
    /// <param name="handleOf">The handle of an object, which is how an object crosses.</param>
    public static ExternalValue FieldsToWire(object?[] values, byte[]? bytes, Func<object, long> handleOf)
        => values.Length == 0 ? new() { Bytes = bytes } : ToWire(values, handleOf) with { Bytes = bytes };

    /// <summary>
    /// Reads back the values of a record's fields that <see cref="FieldsToWire"/> wrote: none for <see cref="ExternalValueKind.Empty"/>.
    /// </summary>
    /// <param name="value">The values, as they crossed.</param>
    /// <param name="objectOf">The object a handle is the handle of.</param>
    /// <returns>The values, in the order of the record's fields; <see langword="null"/> when <paramref name="value"/> is neither an array
    /// nor <see cref="ExternalValueKind.Empty"/>.</returns>
    public static object?[]? FieldsFromWire(ExternalValue value, Func<long, object> objectOf)
        => value.Kind == ExternalValueKind.Empty ? [] : FromWire(value, objectOf) as object?[];

    /// <summary>
    /// Reads a value back.
    /// </summary>
    /// <param name="value">The value, as it crossed.</param>
    /// <param name="objectOf">The object a handle is the handle of.</param>
    /// <param name="sessionObjectOf">
    /// What an object of the session is on this end, by its identity: the external host's stand-in for it. Its identity alone
    /// (<see cref="Automation.SessionObjectIdentity"/>) when omitted, which is all the session needs to find it.
    /// </param>
    public static object? FromWire(ExternalValue value, Func<long, object> objectOf, Func<string, object>? sessionObjectOf = null) => value.Kind switch
    {
        ExternalValueKind.Empty => null,
        ExternalValueKind.Null => DBNull.Value,
        ExternalValueKind.Missing => Missing.Value,
        // CA1416: a wrapper of no object asks nothing of COM, and Nothing reads back on every platform.
#pragma warning disable CA1416
        ExternalValueKind.Nothing => new DispatchWrapper(null),
#pragma warning restore CA1416
        ExternalValueKind.String => value.Text ?? string.Empty,
        var kind when IsScalar(kind) => FromText(kind, value.Text!),
        ExternalValueKind.Object => objectOf(value.Handle),
        ExternalValueKind.SessionObject => (sessionObjectOf?.Invoke(value.Text!), value.Picture, value.Font) switch
        {
            // a picture of the session's is what the server's side draws: what it pictures crosses with it. So does what a font of the session's holds.
            (Automation.SessionObjectReference reference, { } picture, _) => reference with { Picture = picture },
            (Automation.SessionObjectReference reference, _, { } font) => reference with { Font = font },
            ({ } found, _, _) => found,
            _ => new Automation.SessionObjectIdentity(value.Text!),
        },
        ExternalValueKind.Array => ArrayFromWire(value, objectOf, sessionObjectOf),
        _ => throw new AutomationException(TypeMismatch, string.Format(CultureInfo.CurrentCulture, ExternalMessages.ValueCannotCross, value.Kind)),
    };

    private const int TypeMismatch = unchecked((int)0x80020005);
    private const int Overflow = unchecked((int)0x8002000A);

    private static bool IsScalar(ExternalValueKind kind) => kind is >= ExternalValueKind.Boolean and <= ExternalValueKind.Error;

    private static object FromText(ExternalValueKind kind, string text) => kind switch
    {
        ExternalValueKind.Boolean => bool.Parse(text),
        ExternalValueKind.Byte => byte.Parse(text, Invariant),
        ExternalValueKind.SByte => sbyte.Parse(text, Invariant),
        ExternalValueKind.Integer => short.Parse(text, Invariant),
        ExternalValueKind.UInt16 => ushort.Parse(text, Invariant),
        ExternalValueKind.Long => int.Parse(text, Invariant),
        ExternalValueKind.UInt32 => uint.Parse(text, Invariant),
        ExternalValueKind.LongLong => long.Parse(text, Invariant),
        ExternalValueKind.UInt64 => ulong.Parse(text, Invariant),
        ExternalValueKind.Single => float.Parse(text, Invariant),
        ExternalValueKind.Double => double.Parse(text, Invariant),
        ExternalValueKind.Decimal => decimal.Parse(text, Invariant),
        // CS0618: a Currency is read back as what it was written from, a CurrencyWrapper (ToWire).
#pragma warning disable CS0618
        ExternalValueKind.Currency => new CurrencyWrapper(decimal.Parse(text, Invariant)),
#pragma warning restore CS0618
        ExternalValueKind.Date => DateTime.FromOADate(double.Parse(text, Invariant)),
        ExternalValueKind.String => text,
        ExternalValueKind.Error => new ErrorWrapper(int.Parse(text, Invariant)),
        _ => throw new AutomationException(TypeMismatch, string.Format(CultureInfo.CurrentCulture, ExternalMessages.ValueCannotCross, kind)),
    };

    private static object FromNumber(ExternalValueKind kind, double number) => kind switch
    {
        ExternalValueKind.Boolean => number != 0,
        ExternalValueKind.Byte => (byte)number,
        ExternalValueKind.SByte => (sbyte)number,
        ExternalValueKind.Integer => (short)number,
        ExternalValueKind.UInt16 => (ushort)number,
        ExternalValueKind.Long => (int)number,
        ExternalValueKind.UInt32 => (uint)number,
        ExternalValueKind.Single => (float)number,
        ExternalValueKind.Double => number,
        ExternalValueKind.Date => DateTime.FromOADate(number),
        _ => throw new AutomationException(TypeMismatch, string.Format(CultureInfo.CurrentCulture, ExternalMessages.ValueCannotCross, kind)),
    };

    private static Array ArrayFromWire(ExternalValue value, Func<long, object> objectOf, Func<string, object>? sessionObjectOf)
    {
        var lowerBounds = value.LowerBounds ?? [];
        var lengths = value.Lengths ?? [];

        // the bytes of a record's runs are beside an array of its values, which is an array of anything (FieldsToWire).
        var bytes = value.ElementKind == ExternalValueKind.Byte ? value.Bytes : null;
        if (bytes is not null && (lengths is not [var length] || length != bytes.Length))
        {
            throw new AutomationException(TypeMismatch, string.Format(CultureInfo.CurrentCulture, ExternalMessages.ValueCannotCross, value.Kind));
        }

        var result = System.Array.CreateInstance(TypeOf(value.ElementKind), lengths, lowerBounds);
        if (bytes is not null)
        {
            Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
            return result;
        }

        var elements = value.ElementKinds is { } kinds
            ? Unpacked(kinds, value.Numbers ?? [], value.Texts ?? [])
            : [.. (value.Elements ?? []).Select(element => FromWire(element, objectOf, sessionObjectOf))];
        if (elements.Length != result.Length)
        {
            throw ArrayMismatch();
        }

        if (value.ElementKind == ExternalValueKind.Object)
        {
            // CA1416: reading a wrapper's object asks nothing of COM, whatever the platform.
#pragma warning disable CA1416
            elements = [.. elements.Select(element => new UnknownWrapper(element is DispatchWrapper { WrappedObject: null } ? null : element))];
#pragma warning restore CA1416
        }

        Place(result, elements, lowerBounds, lengths);
        return result;
    }

    // what a packed array holds, one value an element. Its kinds, numbers and texts come from the other end: each kind that has a value finds it, and
    // none is left over, part of a number included.
    private static object?[] Unpacked(byte[] kinds, byte[] numbers, string[] texts)
    {
        var elements = new object?[kinds.Length];
        var held = MemoryMarshal.Cast<byte, double>(numbers);
        var number = 0;
        var text = 0;
        for (var index = 0; index < kinds.Length; index++)
        {
            elements[index] = (ExternalValueKind)kinds[index] switch
            {
                ExternalValueKind.Empty => null,
                ExternalValueKind.Null => DBNull.Value,
                var kind when IsNumber(kind) => number < held.Length ? FromNumber(kind, held[number++]) : throw ArrayMismatch(),
                var kind => text < texts.Length ? FromText(kind, texts[text++]) : throw ArrayMismatch(),
            };
        }

        return number * sizeof(double) == numbers.Length && text == texts.Length ? elements : throw ArrayMismatch();
    }

    private static AutomationException ArrayMismatch()
        => new(TypeMismatch, string.Format(CultureInfo.CurrentCulture, ExternalMessages.ValueCannotCross, ExternalValueKind.Array));

    // the element types the neutral values have arrays of; an array of anything else crosses as an array of anything.
    private static ExternalValueKind KindOf(Type elementType) => Type.GetTypeCode(elementType) switch
    {
        // CS0618: a CurrencyWrapper is what tells a Currency from a Decimal (TextOf).
#pragma warning disable CS0618
        _ when elementType == typeof(CurrencyWrapper) => ExternalValueKind.Currency,
#pragma warning restore CS0618
        _ when elementType == typeof(UnknownWrapper) => ExternalValueKind.Object,
        TypeCode.Boolean => ExternalValueKind.Boolean,
        TypeCode.Byte => ExternalValueKind.Byte,
        TypeCode.SByte => ExternalValueKind.SByte,
        TypeCode.Int16 => ExternalValueKind.Integer,
        TypeCode.UInt16 => ExternalValueKind.UInt16,
        TypeCode.Int32 => ExternalValueKind.Long,
        TypeCode.UInt32 => ExternalValueKind.UInt32,
        TypeCode.Int64 => ExternalValueKind.LongLong,
        TypeCode.UInt64 => ExternalValueKind.UInt64,
        TypeCode.Single => ExternalValueKind.Single,
        TypeCode.Double => ExternalValueKind.Double,
        TypeCode.Decimal => ExternalValueKind.Decimal,
        TypeCode.DateTime => ExternalValueKind.Date,
        TypeCode.String => ExternalValueKind.String,
        _ => ExternalValueKind.Variant,
    };

    private static Type TypeOf(ExternalValueKind elementKind) => elementKind switch
    {
        ExternalValueKind.Boolean => typeof(bool),
        ExternalValueKind.Byte => typeof(byte),
        ExternalValueKind.SByte => typeof(sbyte),
        ExternalValueKind.Integer => typeof(short),
        ExternalValueKind.UInt16 => typeof(ushort),
        ExternalValueKind.Long => typeof(int),
        ExternalValueKind.UInt32 => typeof(uint),
        ExternalValueKind.LongLong => typeof(long),
        ExternalValueKind.UInt64 => typeof(ulong),
        ExternalValueKind.Single => typeof(float),
        ExternalValueKind.Double => typeof(double),
        ExternalValueKind.Decimal => typeof(decimal),
        ExternalValueKind.Date => typeof(DateTime),
        ExternalValueKind.String => typeof(string),
        // CS0618: a CurrencyWrapper is what tells a Currency from a Decimal (TextOf).
#pragma warning disable CS0618
        ExternalValueKind.Currency => typeof(CurrencyWrapper),
#pragma warning restore CS0618
        ExternalValueKind.Object => typeof(UnknownWrapper),
        _ => typeof(object),
    };

    // the subscripts of every element of an array, the first varying fastest: one buffer, each element's in turn, which a caller reads before the next.
    private static IEnumerable<int[]> Subscripts(int[] lowerBounds, int[] lengths)
    {
        if (lengths.Length == 0 || lengths.Any(length => length == 0))
        {
            yield break;
        }

        var current = (int[])lowerBounds.Clone();
        while (true)
        {
            yield return current;

            var dimension = 0;
            while (dimension < current.Length && ++current[dimension] >= lowerBounds[dimension] + lengths[dimension])
            {
                current[dimension] = lowerBounds[dimension];
                dimension++;
            }

            if (dimension == current.Length)
            {
                yield break;
            }
        }
    }
}
