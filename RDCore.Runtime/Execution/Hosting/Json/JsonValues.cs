using RDCore.Runtime.Execution.External.Scripting;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.Runtime.StdLib;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RDCore.Runtime.Execution.Hosting.Json;

// the JSON value of a value of the language, and the value of the language a JSON value is, for a parameter of a declared type: what a program invoked by
// name is given as its arguments, and gives back as its result.
//
//   Scripting.Dictionary   an object, its keys Strings (any other key is 13); a JSON object is a new Dictionary that compares its keys binary.
//   array                  any array, a multi-dimensional one as nested arrays, the first dimension outermost, its bounds dropped; a JSON array is a
//                          Variant() from 0, and a nested one a Variant() in it. For a dynamic array of another element type, a JSON array is an
//                          array of exactly that type from 0, each element converted to it. A fixed-size array, which is not a let target, and an
//                          array of a UDT are 13.
//   Date                   ISO 8601 text to the second, with no offset (2026-11-26T14:30:00), 6 before the year 100; any other text, one with an
//                          offset or a zone included, is 13. In a Variant, such text stays a String.
//   Currency, Decimal      a number, every digit of it.
//   LongPtr                a number, as the type it is an alias of (MS-VBAL §2.2): LongLong in a 64-bit environment, Long in a 32-bit one.
//   Empty, Null, Nothing   null; null is Null in a Variant, Nothing in an object, 13 in an array or a UDT, 94 in any other type (MS-VBAL
//                          §5.5.1.2.10; a fixed-size array is not a let target, for null as for any value).
//   Collection             an array of its members; a JSON array is a New Collection of its elements, each what a Variant holds of it.
//   an instance            of a class of the workspace: an object of its public members, read as CallByName reads them (JsonValues.Instances.cs); a
//                          JSON object is a New object of the class, given each key's value as CallByName gives a member one.
//   an object              of a class of a library of an extension: an object of the public Property Gets its library describes, each read as CallByName
//                          reads it, which its library's provider answers. A JSON object is not one: the library makes its objects.
//                          Any other object is 13.
//   a number in a Variant  what a literal of the same digits is (MS-VBAL §3.3.2): Integer, then Long, then Double past Long's magnitude; with a fraction or
//                          an exponent, Double.
//
// Into any other type, a JSON value is let-coerced from that value of the language, as an assignment is (MS-VBAL §5.5.1.2), with the errors it raises:
// 13 for text that is not a number, 6 past the type's range. A value that has no conversion at all, either way, is 13.
//
// A key an object gives twice has the value it is given last (MembersOf), at any depth and whatever parsed the JSON. A string or a key that is not Unicode
// text (half of a surrogate pair) is the error the caller names as unreadable, 13 unless it names one.
//
// A typed leaf is a JSON value that holds a .NET value rather than parsed text (a library's: a column a database read). It is the value of its .NET type,
// whatever its text would read as, and is then let-coerced as any value is:
//
//   bool Boolean; byte Byte; sbyte, short Integer; ushort, int Long; uint, long LongLong; ulong LongLong, 6 past it; float Single, double Double, 6 when
//   not finite; decimal Decimal; DateTime Date as it is held, whatever its kind, 6 before the year 100; DateTimeOffset its UTC Date; TimeSpan under a day
//   a Date on day 0, 6 otherwise; Guid its lowercase String; byte[] a Byte() from 0. A .NET string, and any other type, is read as its text is.
//
// typed: the JSON value of a Date is a typed DateTime, and of a one-dimensional Byte array a byte[], rather than their text and an array of numbers, for a
// library that gives the values on to .NET.
//
// The rules say what a key or a member of a class that does not match raises (JsonMemberRules), and an error the conversion refuses is raised at the site.
internal sealed partial class JsonValues(
    IRuntimeSession session, IRuntimeSymbolResolver resolver, JsonMemberRules rules = default, SourceLocation site = default, bool typed = false,
    VBRuntimeErrorId unreadable = VBRuntimeErrorId.TypeMismatch)
{
    private const string Moment = "yyyy'-'MM'-'dd'T'HH':'mm':'ss";

    // as deep as the writer that MembersOf reads an object's text through goes: whatever parsed the object allowed its depth.
    private static readonly JsonDocumentOptions AnyDepth = new() { MaxDepth = 1000 };

    // what a conversion refuses, which unwinds a value nested in another to the error the conversion is.
    private sealed class Refused(VBRuntimeErrorId error, string verbose) : Exception(verbose)
    {
        public VBRuntimeErrorId Error { get; } = error;
    }

    // the JSON value of value; the error it is instead, when it has none, or the error a member it reads raised, as the member raised it.
    public IVBRaisableError? ToJson(VBTypedValue value, out JsonNode? json)
    {
        json = null;
        try
        {
            json = Out(value, []);
            return null;
        }
        catch (Refused refused)
        {
            return VBRuntimeErrorInfo.For(refused.Error, site, refused.Message);
        }
        catch (Raised raised)
        {
            return raised.Error;
        }
    }

    // the value of the declared type that json is; the error it is instead, when it is none, or the error a member it gives a value to raised, as the
    // member raised it.
    public IVBRaisableError? FromJson(JsonNode? json, VBType declared, out VBTypedValue? value)
    {
        value = null;
        try
        {
            value = In(json, declared);
            return null;
        }
        catch (Refused refused)
        {
            return VBRuntimeErrorInfo.For(refused.Error, site, refused.Message);
        }
        catch (Raised raised)
        {
            return raised.Error;
        }
    }

    // into, an object of a class of the workspace, filled from json, a JSON object: each key gives its value to the member it names, and a member no key
    // names keeps its value. The error it is instead, as FromJson's is; any other object, or any other JSON value, is 13.
    public IVBRaisableError? FromJson(JsonNode? json, VBObjectValue into, out VBTypedValue? value)
    {
        value = null;
        try
        {
            value = Into(json, into);
            return null;
        }
        catch (Refused refused)
        {
            return VBRuntimeErrorInfo.For(refused.Error, site, refused.Message);
        }
        catch (Raised raised)
        {
            return raised.Error;
        }
    }

    // the objects on the way to the value written: one the way reaches again holds itself, and has no JSON value.
    private JsonNode? Out(VBTypedValue value, HashSet<VBRuntimeObjectId> way) => value switch
    {
        VBVariantValue variant => Out(variant.TypedValue, way),
        VBEmptyValue or VBNullValue => null,
        VBBooleanValue boolean => JsonValue.Create((bool)boolean.Value),
        VBByteValue @byte => JsonValue.Create(@byte.Value),
        VBIntegerValue integer => JsonValue.Create(integer.Value),
        VBLongValue @long => JsonValue.Create(@long.Value),
        VBLongLongValue longLong => JsonValue.Create(longLong.Value),
        VBLongPtrValue pointer => JsonValue.Create(pointer.Value),
        VBSingleValue single => float.IsFinite(single.Value) ? JsonValue.Create(single.Value) : throw NoNumber(),
        VBDoubleValue @double => double.IsFinite(@double.Value) ? JsonValue.Create(@double.Value) : throw NoNumber(),
        VBCurrencyValue currency => JsonValue.Create(currency.Value.Value),
        VBDecimalValue @decimal => JsonValue.Create(@decimal.Value),
        VBDateValue date => ValueConversions.TryMomentOf(date, out var moment)
            ? typed ? JsonValue.Create(moment) : JsonValue.Create(moment.ToString(Moment, CultureInfo.InvariantCulture))
            : throw Mismatch(Exceptions.JsonValues_DateOutOfRange_Verbose),
        VBStringValue text => JsonValue.Create(text.Value ?? string.Empty),
        VBObjectValue reference => reference.IsNothing() ? null : OutObject(reference, way),
        VBArrayValue { ItemType: VBByteType, Rank: 1 } bytes when typed
            => JsonValue.Create(bytes.IsInitialized ? VBByteArrayCoercionHelpers.Flatten(bytes) : []),
        VBArrayValue array => OutArray(array, 0, new int[array.Rank], way),
        _ => throw Mismatch(Verbose(Exceptions.JsonValues_TypeHasNoJson_Verbose, value.TypeInfo.Name)),
    };

    private static Refused NoNumber() => Mismatch(Exceptions.JsonValues_NotFinite_Verbose);

    // the elements of one dimension at the subscripts before it, each an array of the next dimension's.
    private JsonArray OutArray(VBArrayValue array, int dimension, int[] subscripts, HashSet<VBRuntimeObjectId> way)
    {
        var result = new JsonArray();
        if (!array.IsInitialized)
        {
            return result;
        }

        var (lower, upper) = array.Dimensions[dimension];
        for (var subscript = lower; subscript <= upper; subscript++)
        {
            subscripts[dimension] = subscript;
            result.Add(dimension < array.Rank - 1
                ? OutArray(array, dimension + 1, subscripts, way)
                : Out(array[subscripts] ?? throw Mismatch(Exceptions.JsonValues_ElementUnreadable_Verbose), way));
        }

        return result;
    }

    private JsonNode OutObject(VBObjectValue reference, HashSet<VBRuntimeObjectId> way)
    {
        var identity = reference.Value;
        if (!way.Add(identity))
        {
            throw Mismatch(Exceptions.JsonValues_HoldsItself_Verbose);
        }

        try
        {
            if (session.ExternalObjects.TryGet(identity, out var owner, out var handle)
                && owner is ScriptingCallProvider && handle is ScriptingDictionary dictionary)
            {
                return OutDictionary(dictionary, way);
            }

            if (session.Symbols.TryGetInstance(identity, out var instance) && StdCollection.IsCollection(instance.ClassModule))
            {
                var members = new JsonArray();
                foreach (var member in SessionLibraryObjects.Of(session).Collections.ValuesOf(instance))
                {
                    members.Add(Out(member, way));
                }

                return members;
            }

            if (instance is not null && (IsWorkspaceClass(instance.ClassModule)
                || External.Extensions.SessionExtensionLibraries.Provides(session, instance.ClassModule.GetProperty(SymbolProperties.Library))))
            {
                return OutInstance(reference, instance.ClassModule, way);
            }

            throw Mismatch(Exceptions.JsonValues_ObjectHasNoJson_Verbose);
        }
        finally
        {
            way.Remove(identity);
        }
    }

    // a JSON object's names are Strings, which no other key can become without merging keys a Dictionary keeps apart (1 and "1").
    private JsonObject OutDictionary(ScriptingDictionary dictionary, HashSet<VBRuntimeObjectId> way)
    {
        var result = new JsonObject();
        foreach (var key in dictionary.KeyList())
        {
            if (Unwrapped(key) is not VBStringValue name)
            {
                throw Mismatch(Verbose(Exceptions.JsonValues_KeyNotAName_Verbose, Unwrapped(key).TypeInfo.Name));
            }

            dictionary.Item(key, out var item);
            result[name.Value ?? string.Empty] = Out(item, way);
        }

        return result;
    }

    // a leaf of a .NET type the table does not name is first what its JSON text is (AsText).
    private VBTypedValue In(JsonNode? json, VBType declared) => Declared(AsText(json), declared);

    private VBTypedValue Declared(JsonNode? json, VBType declared) => declared switch
    {
        VBVariantType => new VBVariantValue(Natural(json)),
        VBObjectType or VBClassType => json switch
        {
            null => VBObjectValue.Nothing,
            JsonObject record when declared is VBObjectType || ScriptingCallProvider.IsDictionaryClass(((VBClassType)declared).Symbol) => Dictionary(record),
            JsonObject record when declared is VBClassType { Symbol: var symbol } && AsItIsNow(symbol) is var classModule && IsWorkspaceClass(classModule)
                => Instance(record, classModule),
            JsonArray list when declared is VBClassType { Symbol: var classModule } && StdCollection.IsCollection(classModule)
                => Collection(list, classModule),
            _ => throw Mismatch(Verbose(Exceptions.JsonValues_KindNotType_Verbose, KindOf(json), declared.Name)),
        },
        // MS-VBAL §5.2.3.4: a member of an enumeration is a Long.
        VBEnumType => In(json, VBLongType.TypeInfo),
        // MS-VBAL §2.2: a LongPtr is the type it is an alias of, LongLong in a 64-bit environment and Long in a 32-bit one, and is as wide as it.
        VBLongPtrType_x64 => new VBLongPtrValue(((VBLongLongValue)In(json, IntrinsicVBTypes.AliasedTypeOf(declared))).Value),
        VBLongPtrType_x86 => new VBLongPtrValue(((VBLongValue)In(json, IntrinsicVBTypes.AliasedTypeOf(declared))).Value),
        // MS-VBAL §5.5.1.2.10: Null let to a resizable array or a UDT is 13, the last arm's error; to any other type, 94. A fixed-size array,
        // which is not a let target, is 13 too.
        _ when json is null && declared is not (VBArrayType or VBUserDefinedType)
            => throw new Refused(VBRuntimeErrorId.InvalidUseOfNull, Verbose(Exceptions.JsonValues_NullNotType_Verbose, declared.Name)),
        // a fixed-size array is not a let target: a JSON array for one is 13, the last arm's error.
        VBResizableArrayType { ItemType: VBVariantType } when json is JsonArray list => Array(list),
        VBResizableArrayType { ItemType: not VBUserDefinedType and var item } when json is JsonArray list => Array(list, item),
        // a typed leaf (Held) is not read as text: a byte[] is a Byte(), and any other leaf is let-coerced from its value (Natural) by the arm after
        // the next two.
        VBResizableArrayType { ItemType: VBByteType } when json is JsonValue held && Held(held) is byte[] bytes
            => Bound(VBByteArrayCoercionHelpers.FromBytes(bytes)),
        VBNumericType number when json is JsonValue raw && Held(raw) is null && raw.GetValueKind() == JsonValueKind.Number
            => Coerced(ValueConversions.ToNumeric(declared is IFixedPointNumericType ? Exact(raw) : Number(raw), number), declared),
        VBDateType when json is JsonValue raw && Held(raw) is null && raw.GetValueKind() == JsonValueKind.String => Date(TextOf(raw)),
        VBNumericType or VBBooleanType or VBStringType or VBDateType when json is JsonValue => Coerced(declared switch
        {
            VBNumericType number => ValueConversions.ToNumeric(Natural(json), number),
            VBBooleanType => ValueConversions.ToBoolean(Natural(json)),
            VBDateType => ValueConversions.ToDate(Natural(json)),
            _ => ValueConversions.ToText(Natural(json), session.Environment.Culture, session.Environment.Regional),
        }, declared),
        _ => throw Mismatch(Verbose(Exceptions.JsonValues_KindNotType_Verbose, KindOf(json), declared.Name)),
    };

    // the class a declared type names, as the session has it: a type bound before its class was composed, as that of a member of a class listed earlier is,
    // holds the class with no member.
    private VBClassModuleSymbol AsItIsNow(VBClassModuleSymbol classModule)
        => session.Symbols.TryGetModule(classModule.Uri, out var found) && found is VBClassModuleSymbol current ? current : classModule;

    // the value a JSON value is, as a Variant holds it.
    private VBTypedValue Natural(JsonNode? json) => NaturalOf(AsText(json));

    private VBTypedValue NaturalOf(JsonNode? json) => json switch
    {
        null => VBNullValue.Null,
        JsonObject record => Dictionary(record),
        JsonArray list => Array(list),
        JsonValue value when Held(value) is { } held => Leaf(held),
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.True => new VBBooleanValue(true),
            JsonValueKind.False => new VBBooleanValue(false),
            JsonValueKind.Number => Number(value),
            _ => new VBStringValue(TextOf(value)),
        },
        _ => throw Mismatch(Verbose(Exceptions.JsonValues_KindHasNoValue_Verbose, KindOf(json))),
    };

    // the .NET value a typed leaf holds, when it is of a type that has a value in the language; null for parsed JSON, a .NET string and any other type,
    // which are read as their text is.
    private static object? Held(JsonValue value)
        => !value.TryGetValue<JsonElement>(out _) && value.TryGetValue<object>(out var held)
            && held is bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal or DateTime or DateTimeOffset
                or TimeSpan or Guid or byte[]
            ? held
            : null;

    // a leaf of a .NET type that is not parsed JSON, a .NET string or a type of the table (a char, a DateOnly, a TimeOnly, an enum) is read as its JSON
    // text is: a char and a DateOnly are text, an enum a number. A value that has no JSON text is 13.
    private static JsonNode? AsText(JsonNode? json)
    {
        if (json is not JsonValue value || value.TryGetValue<JsonElement>(out _) || value.TryGetValue<string>(out _) || Held(value) is not null)
        {
            return json;
        }

        try
        {
            return JsonNode.Parse(value.ToJsonString());
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            var type = value.TryGetValue<object>(out var held) ? held.GetType().Name : "value";
            throw Mismatch(Verbose(Exceptions.JsonValues_KindHasNoValue_Verbose, type));
        }
    }

    // the text of a JSON string.
    private string TextOf(JsonValue value)
    {
        try
        {
            return value.GetValue<string>();
        }
        catch (InvalidOperationException)
        {
            throw Unreadable();
        }
    }

    // an object with each key once, which every reader of its members reads: the last value of a key, at the place the key is given first. A parsed object
    // makes its members when they are first read, which fails for a key given twice (ArgumentException) and leaves the parsed text in it, to be written and
    // read again. The objects in it are then made with each key once too.
    private JsonObject MembersOf(JsonObject record)
    {
        try
        {
            _ = record.Count;
            return record;
        }
        catch (ArgumentException)
        {
            // a key given twice.
        }
        catch (InvalidOperationException)
        {
            throw Unreadable();
        }

        try
        {
            var text = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(text))
            {
                record.WriteTo(writer);
            }

            return (JsonObject)LastOfEachKey(JsonElement.Parse(text.WrittenSpan, AnyDepth), record.Options)!;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            throw Unreadable();
        }
    }

    private static JsonNode? LastOfEachKey(JsonElement element, JsonNodeOptions? options)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var record = new JsonObject(options);
                foreach (var member in element.EnumerateObject())
                {
                    record[member.Name] = LastOfEachKey(member.Value, options);
                }

                return record;
            case JsonValueKind.Array:
                var list = new JsonArray(options);
                foreach (var item in element.EnumerateArray())
                {
                    list.Add(LastOfEachKey(item, options));
                }

                return list;
            default:
                return JsonValue.Create(element, options);
        }
    }

    private Refused Unreadable() => new(unreadable, Exceptions.JsonValues_NotUnicodeText_Verbose);

    // the value of the language a typed leaf's .NET value is (the table above); 6 for one past what its type holds.
    private static VBTypedValue Leaf(object held) => held switch
    {
        bool boolean => new VBBooleanValue(boolean),
        byte @byte => new VBByteValue(@byte),
        sbyte number => new VBIntegerValue(number),
        short number => new VBIntegerValue(number),
        ushort number => new VBLongValue(number),
        int number => new VBLongValue(number),
        uint number => new VBLongLongValue(number),
        long number => new VBLongLongValue(number),
        ulong number when number <= long.MaxValue => new VBLongLongValue((long)number),
        float number when float.IsFinite(number) => new VBSingleValue(number),
        double number when double.IsFinite(number) => new VBDoubleValue(number),
        decimal number => new VBDecimalValue(number),
        DateTime moment => DateOf(moment),
        DateTimeOffset moment => DateOf(moment.UtcDateTime),
        TimeSpan time when time >= TimeSpan.Zero && time < TimeSpan.FromDays(1) => new VBDateValue(time.TotalDays),
        Guid id => new VBStringValue(id.ToString("D")),
        byte[] bytes => Bound(VBByteArrayCoercionHelpers.FromBytes(bytes)),
        _ => throw new Refused(VBRuntimeErrorId.Overflow, Verbose(Exceptions.JsonValues_LeafOutOfRange_Verbose,
            Convert.ToString(held, CultureInfo.InvariantCulture) ?? string.Empty, held.GetType().Name)),
    };

    // MS-VBAL §3.3.2: an integer literal is an Integer, a Long past Integer's magnitude, and a Double past Long's; the sign is not part of the literal, so
    // -32768 is a Long, as x = -32768 makes it. A fraction or an exponent makes a Double.
    private static VBTypedValue Number(JsonValue value)
    {
        var text = value.ToJsonString();
        if (text.AsSpan().IndexOfAny('.', 'e', 'E') < 0
            && long.TryParse(text.AsSpan().TrimStart('-'), NumberStyles.None, CultureInfo.InvariantCulture, out var magnitude))
        {
            var sign = text.StartsWith('-') ? -1 : 1;
            if (magnitude <= short.MaxValue)
            {
                return new VBIntegerValue((short)(sign * magnitude));
            }

            if (magnitude <= int.MaxValue)
            {
                return new VBLongValue((int)(sign * magnitude));
            }
        }

        var real = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(real) ? new VBDoubleValue(real) : throw Mismatch(Verbose(Exceptions.JsonValues_NoDouble_Verbose, text));
    }

    // a number for a Currency or a Decimal, every digit of it: through a Double, digits past its fifteenth would be lost.
    private static VBTypedValue Exact(JsonValue value)
    {
        var text = value.ToJsonString();
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact)
            ? new VBDecimalValue(exact)
            : throw new Refused(VBRuntimeErrorId.Overflow, Verbose(Exceptions.JsonValues_NoDecimal_Verbose, text));
    }

    // ISO 8601 with no offset: a Date has no zone (MS-VBAL §2.1), and reading an offset would depend on the zone the program runs in.
    private static VBDateValue Date(string text)
        => DateTime.TryParseExact(text, Moment, CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment)
            ? DateOf(moment)
            : throw Mismatch(Verbose(Exceptions.JsonValues_NotIsoDate_Verbose, text));

    // the Date a .NET date is, whichever JSON gives it: a Date starts on January 1, 100, and one before it is 6. .NET's first day is before it too: it would
    // be read as a time with no day.
    private static VBDateValue DateOf(DateTime moment)
        => moment.Year >= 100
            ? new VBDateValue(moment.ToOADate())
            : throw new Refused(VBRuntimeErrorId.Overflow,
                Verbose(Exceptions.JsonValues_DateTooEarly_Verbose, moment.ToString(Moment, CultureInfo.InvariantCulture)));

    private static VBTypedValue Coerced(ValueConversionResult conversion, VBType declared)
        => conversion.IsSuccess
            ? conversion.Value!
            : throw new Refused(conversion.Error ?? VBRuntimeErrorId.TypeMismatch, Verbose(Exceptions.JsonValues_ValueNotType_Verbose, declared.Name));

    private VBObjectValue Dictionary(JsonObject record)
    {
        var (made, dictionary) = ScriptingCallProvider.NewDictionary(session, resolver);
        foreach (var (name, item) in MembersOf(record))
        {
            dictionary.Add(new VBStringValue(name), Natural(item));
        }

        return made;
    }

    private VBResizableArrayValue Array(JsonArray list)
    {
        var array = new VBResizableArrayValue([(0, list.Count - 1)], VBVariantType.TypeInfo);
        for (var index = 0; index < list.Count; index++)
        {
            array.TrySetElement(ElementCells.OfVariant(new VBVariantValue(Natural(list[index]))), index);
        }

        return Bound(array);
    }

    // an array made here, bound to its runtime value as a variable's array is: what an array parameter or a Property Let is given is that value.
    private static VBResizableArrayValue Bound(VBResizableArrayValue array)
        => (VBResizableArrayValue)array.WithRuntimeValue(SymbolAddressTable.BoxedValue(array));

    // an array of exactly the declared element type, in the cells a declared array of it has: a Property Let of an array takes only a dynamic array of its
    // own element type, and a Variant() given to it is 13 (observed in Excel). An element that does not convert is the array's error.
    private VBResizableArrayValue Array(JsonArray list, VBType itemType)
    {
        (int, int)[] dimensions = [(0, list.Count - 1)];
        var cells = ElementCells.Of(itemType);
        var array = itemType is VBByteType
            ? new VBResizableByteArrayValue(dimensions, cells)
            : new VBResizableArrayValue(dimensions, itemType, elementCell: cells);
        for (var index = 0; index < list.Count; index++)
        {
            ElementCells.Store(array, cells, In(list[index], itemType).RuntimeValue, isKnown: true, index);
        }

        return Bound(array);
    }

    // a New Collection, each element added to it as Add adds an item: called by name, what a Variant holds of the element (an object a Dictionary).
    private VBObjectValue Collection(JsonArray list, VBClassModuleSymbol classModule)
    {
        var created = RuntimeExpressionEvaluator.CreateObject(session, classModule);
        if (!created.IsSuccess || created.Result is not VBObjectValue collection)
        {
            throw Unwound(created.ErrorInfo, Verbose(Exceptions.JsonValues_InitializeEnded_Verbose, classModule.Name));
        }

        var interaction = new StdInteraction(session);
        foreach (var item in list)
        {
            var added = interaction.CallByName(collection, new VBStringValue("Add"), VBCallType.VBMethod, new VBVariantValue(Natural(item)));
            if (!added.IsSuccess)
            {
                throw Unwound(added.ErrorInfo, Verbose(Exceptions.JsonValues_CollectionAddEnded_Verbose, classModule.Name));
            }
        }

        return collection;
    }

    private static string KindOf(JsonNode? json) => json switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        _ => json.GetValueKind() switch
        {
            JsonValueKind.Number => "number",
            JsonValueKind.String => "string",
            _ => "boolean",
        },
    };

    private static VBTypedValue Unwrapped(VBTypedValue value)
    {
        while (value is VBVariantValue { TypedValue: { } held })
        {
            value = held;
        }

        return value;
    }

    private static Refused Mismatch(string verbose) => new(VBRuntimeErrorId.TypeMismatch, verbose);

    private static string Verbose(string format, params object[] arguments) => string.Format(CultureInfo.CurrentCulture, format, arguments);
}
