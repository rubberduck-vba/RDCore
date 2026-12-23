using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Hosting.Json;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.StdLib;
using System.Text.Json.Nodes;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// The JSON value of a value a program holds, and the value a JSON value is for a declared type: what a program invoked by name is given and gives back.
/// </summary>
[TestClass]
public sealed class JsonValuesTests
{
    private static readonly Uri Workspace = TestUri.WorkspaceRoot();

    private static readonly VBModuleFieldVariableMemberSymbol V = Variable("V");

    private static readonly VBModuleFieldVariableMemberSymbol C = Variable("C");

    private static VBModuleFieldVariableMemberSymbol Variable(string name)
        => new(Workspace, RuntimeSourceHarness.ModuleUri, name, ScopeKind.Module, VBVariantType.TypeInfo,
            SourceRange.Empty, SourceRange.Empty, AccessModifier.Implicit);

    // runs the body, which leaves the value in V, and writes V as JSON.
    private static (IVBRaisableError? Error, string? Json) Written(params string[] body)
    {
        var (session, outcome) = RuntimeSourceHarness.Run(fileSystem: null, [V, C], output: null, standardLibrary: true, body);
        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);

        var error = new JsonValues(session, session.Symbols.Resolver)
            .ToJson(VBVariantType.TypeInfo.CreateValue(session.Symbols.Resolver.GetValue(V)), out var json);
        return (error, error is null ? json?.ToJsonString() ?? "null" : null);
    }

    private static string Json(params string[] body)
    {
        var (error, json) = Written(body);
        Assert.IsNull(error, error?.Verbose);
        return json!;
    }

    private static void AssertError(VBRuntimeErrorId expected, IVBRaisableError? error)
    {
        Assert.IsNotNull(error, "the value converted");
        Assert.AreEqual((int)expected, error.ErrorId, error.Verbose);
    }

    // reads json as the declared type in a session of its own, which the body then runs in with the value in V: what the program sees of it is printed.
    private static string[] Read(string json, Func<IRuntimeSession, VBType>? declared = null, params string[] body)
        => Read(JsonNode.Parse(json), declared, body);

    private static string[] Read(JsonNode? json, Func<IRuntimeSession, VBType>? declared = null, params string[] body)
    {
        var output = new RuntimeOutputBuffer();
        var (_, outcome) = RuntimeSourceHarness.Run(fileSystem: null, [V, C], output, standardLibrary: true, session =>
        {
            var type = declared?.Invoke(session) ?? VBVariantType.TypeInfo;
            var error = new JsonValues(session, session.Symbols.Resolver).FromJson(json, type, out var value);
            Assert.IsNull(error, error?.Verbose);
            var held = type is VBVariantType ? value! : new VBVariantValue(value!);
            session.Symbols.Resolver.GetValue(V).SetValue(session.Symbols.Resolver, held.RuntimeValue);
        }, body);

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        return [.. output.Lines.Select(line => line.Trim())];
    }

    // reads json as the declared type in a session where nothing runs.
    private static (IVBRaisableError? Error, VBTypedValue? Value) Value(string json, Func<IRuntimeSession, VBType> declared)
        => Value(JsonNode.Parse(json), declared);

    private static (IVBRaisableError? Error, VBTypedValue? Value) Value(JsonNode? json, Func<IRuntimeSession, VBType> declared)
    {
        (IVBRaisableError?, VBTypedValue?) read = default;
        RuntimeSourceHarness.Run(fileSystem: null, [], output: null, standardLibrary: true, session =>
        {
            var error = new JsonValues(session, session.Symbols.Resolver).FromJson(json, declared(session), out var value);
            read = (error, value);
        }, "Debug.Print 1");
        return read;
    }

    private static VBTypedValue Converted(string json, VBType declared)
    {
        var (error, value) = Value(json, _ => declared);
        Assert.IsNull(error, error?.Verbose);
        return value!;
    }

    private static VBClassType Collection(IRuntimeSession session)
        => VBClassType.Of((VBClassModuleSymbol)VBProjectSymbol.ResolveQualifiedType(
            session.Symbols.Resolver, StandardLibrary.LibraryName, "Collection", StaticSymbol.GlobalUri).Symbol!);

    // a. a Dictionary is an object of its keys, in the order they were added; binary keys that differ by case are two names.
    [TestMethod]
    public void ADictionary_IsAnObjectOfItsStringKeys_InTheirOrder()
        => Assert.AreEqual("""{"b":1,"a":"x","B":true}""", Json(
            "Set V = CreateObject(\"Scripting.Dictionary\")", "V.Add \"b\", 1", "V.Add \"a\", \"x\"", "V.Add \"B\", True"));

    // a. a JSON name is a String: a Dictionary keeps 1 and "1" apart, which a JSON object cannot.
    [TestMethod]
    [DataRow("1", DisplayName = "a number")]
    [DataRow("True", DisplayName = "a Boolean")]
    [DataRow("Null", DisplayName = "Null")]
    public void ADictionaryKey_ThatIsNoString_IsATypeMismatch(string key)
        => AssertError(VBRuntimeErrorId.TypeMismatch, Written(
            "Set V = CreateObject(\"Scripting.Dictionary\")", "V.Add \"a\", 1", $"V.Add {key}, 2").Error);

    // a. a JSON object is a Dictionary of String keys that compares them binary: "a" and "A" are two keys, and null is a Null item.
    [TestMethod]
    public void AJsonObject_IsADictionary_ComparingItsKeysBinary()
        => CollectionAssert.AreEqual(
            new[] { "Dictionary 3 0 1 x True" },
            Read("""{"a":1,"A":"x","n":null}""", 
                body: "Debug.Print TypeName(V) & \" \" & V.Count & \" \" & V.CompareMode & \" \" & V(\"a\") & \" \" & V(\"A\") & \" \" & IsNull(V(\"n\"))"));

    // reads json as a Variant holds it, and writes it back.
    private static string? ReadAndWritten(JsonNode? json)
    {
        JsonNode? written = null;
        RuntimeSourceHarness.Run(fileSystem: null, [], output: null, standardLibrary: true, session =>
        {
            var values = new JsonValues(session, session.Symbols.Resolver);
            var error = values.FromJson(json, VBVariantType.TypeInfo, out var value);
            Assert.IsNull(error, error?.Verbose);
            Assert.IsNull(values.ToJson(value!, out written));
        }, "Debug.Print 1");
        return written?.ToJsonString();
    }

    // a. a key given twice has the value it is given last, at the place it is given first, at any depth.
    [TestMethod]
    [DataRow("""{"a":1,"b":2,"a":3}""", """{"a":3,"b":2}""", DisplayName = "at the top")]
    [DataRow("""{"o":{"a":1,"a":2}}""", """{"o":{"a":2}}""", DisplayName = "in an object")]
    [DataRow("""[{"a":1,"a":null}]""", """[{"a":null}]""", DisplayName = "in an array, null last")]
    [DataRow("""{"a":1,"a":[{"b":1,"b":{"c":1,"c":"x"}}]}""", """{"a":[{"b":{"c":"x"}}]}""", DisplayName = "in what is given last")]
    public void AKeyGivenTwice_HasItsLastValue(string json, string expected)
        => Assert.AreEqual(expected, ReadAndWritten(JsonNode.Parse(json)));

    // a. the same for an object whose members the caller tried to read first.
    [TestMethod]
    public void AKeyGivenTwice_InAnObjectReadBefore_HasItsLastValue()
    {
        var json = JsonNode.Parse("""{"a":1,"a":2}""")!.AsObject();
        try
        {
            _ = json.Count;
        }
        catch (ArgumentException)
        {
            // what the caller's read does is not the subject.
        }

        Assert.AreEqual("""{"a":2}""", ReadAndWritten(json));
    }

    // a. the same for an object that a caller's own options parsed: deeper than a parser goes by default, or with keys that differ by case as one key.
    [TestMethod]
    public void AKeyGivenTwice_InAnObjectParsedDeeperThanTheDefault_HasItsLastValue()
    {
        var list = new string('[', 100) + new string(']', 100);

        Assert.AreEqual($$"""{"a":{{list}}}""", ReadAndWritten(JsonNode.Parse($$"""{"a":1,"a":{{list}}}""", documentOptions: new() { MaxDepth = 200 })));
    }

    [TestMethod]
    public void AKeyGivenTwice_InDifferentCases_InAnObjectThatIgnoresCase_HasItsLastValue()
        => Assert.AreEqual("""{"a":2}""", ReadAndWritten(JsonNode.Parse("""{"a":1,"A":2}""", new JsonNodeOptions { PropertyNameCaseInsensitive = true })));

    // half of a surrogate pair is not text: no String holds it from JSON, and it is not a key.
    [TestMethod]
    [DataRow("Variant", """ "\ud800" """, DisplayName = "a string")]
    [DataRow("Date", """ "\ud800" """, DisplayName = "a string, for a Date")]
    [DataRow("Variant", """{"\ud800":1}""", DisplayName = "a key")]
    [DataRow("Variant", """{"a":1,"a":"\ud800"}""", DisplayName = "a string, with a key given twice")]
    public void JsonThatHoldsHalfASurrogatePair_IsATypeMismatch(string type, string json)
        => AssertError(VBRuntimeErrorId.TypeMismatch, Value(json, _ => type is "Date" ? VBDateType.TypeInfo : VBVariantType.TypeInfo).Error);

    // a. what an Object or a Dictionary is declared to hold, and no other class of a library: a class of the workspace is a New object of it
    // (JsonInstancesTests).
    [TestMethod]
    public void AJsonObject_IsADictionaryForAnObject_AndATypeMismatchForAnotherLibraryClass()
    {
        Assert.IsFalse(((VBObjectValue)Converted("""{"a":1}""", VBObjectType.TypeInfo)).IsNothing());

        AssertError(VBRuntimeErrorId.TypeMismatch, Value("""{"a":1}""", Collection).Error);
    }

    // b. the first dimension outermost; lower bounds are dropped.
    [TestMethod]
    public void AMultiDimensionalArray_IsNestedArrays_TheFirstDimensionOutermost()
        => Assert.AreEqual("[[10,11,12],[20,21,22]]", Json(
            "Dim A(1 To 2, 0 To 2) As Long, R As Long, K As Long",
            "For R = 1 To 2: For K = 0 To 2: A(R, K) = R * 10 + K: Next K: Next R",
            "V = A"));

    [TestMethod]
    public void AnArrayWithNoElements_IsAnEmptyArray()
        => Assert.AreEqual("[[],[]]", Json("Dim E() As Long", "V = Array(E, Split(\"\"))"));

    // b. a JSON array is a Variant() from 0, and one in it another.
    [TestMethod]
    public void AJsonArray_IsAVariantArrayFrom0_AndANestedOneAVariantArrayInIt()
        => CollectionAssert.AreEqual(
            new[] { "Variant() 0 2 Variant() x -1" },
            Read("""[1,[2,"x"],[]]""", 
                body: "Debug.Print TypeName(V) & \" \" & LBound(V) & \" \" & UBound(V) & \" \" & TypeName(V(1)) & \" \" & V(1)(1) & \" \" & UBound(V(2))"));

    // b. for an array of another element type, an array of exactly that type from 0, each element let-coerced to it.
    [TestMethod]
    [DataRow("Long", """[1,"2",true]""", "Long() 0 2 1 2 -1")]
    [DataRow("Byte", "[1,255,0]", "Byte() 0 2 1 255 0")]
    [DataRow("String", """["a",1,true]""", "String() 0 2 a 1 True")]
    public void AJsonArray_ForAnArrayOfAnElementType_IsAnArrayOfExactlyThatType(string element, string json, string expected)
        => CollectionAssert.AreEqual(
            new[] { expected },
            Read(json, _ => new VBResizableArrayType(element switch
            {
                "Long" => VBLongType.TypeInfo,
                "Byte" => VBByteType.TypeInfo,
                _ => VBStringType.TypeInfo,
            }), "Debug.Print TypeName(V) & \" \" & LBound(V) & \" \" & UBound(V) & \" \" & V(0) & \" \" & V(1) & \" \" & V(2)"));

    // b. an element that does not convert is the array's error: 13 for text that is not a number, 6 past the type's range.
    [TestMethod]
    [DataRow("""[1,"x"]""", VBRuntimeErrorId.TypeMismatch)]
    [DataRow("[1,3000000000]", VBRuntimeErrorId.Overflow)]
    [DataRow("[1,[2]]", VBRuntimeErrorId.TypeMismatch)]
    public void AnElementThatDoesNotConvert_IsTheArraysError(string json, VBRuntimeErrorId expected)
        => AssertError(expected, Value(json, _ => new VBResizableArrayType(VBLongType.TypeInfo)).Error);

    // b. a JSON array is not a Long; a fixed-size array is not a let target; an array of a UDT is 13, as a UDT is, even with no element to convert.
    [TestMethod]
    [DataRow("Long", "[1]")]
    [DataRow("a fixed-size Long array", "[1]")]
    [DataRow("a fixed-size Variant array", "[1]")]
    [DataRow("UDT()", "[]")]
    public void AJsonArray_ForNoResizableArrayOrForAUserDefinedTypeArray_IsATypeMismatch(string type, string json)
        => AssertError(VBRuntimeErrorId.TypeMismatch, Value(json, _ => type switch
        {
            "Long" => VBLongType.TypeInfo,
            "a fixed-size Long array" => new VBFixedSizeArrayType(VBLongType.TypeInfo),
            "a fixed-size Variant array" => new VBFixedSizeArrayType(VBVariantType.TypeInfo),
            _ => new VBResizableArrayType(Point()),
        }).Error);

    // c. for a Collection, a New Collection of the elements, each what a Variant holds of it: an object is a Dictionary, an array a Variant().
    [TestMethod]
    public void AJsonArray_ForACollection_IsANewCollectionOfItsElements()
        => CollectionAssert.AreEqual(
            new[] { "Collection 4 1 two Dictionary Variant()" },
            Read("""[1,"two",{"a":1},[3]]""", Collection,
                "Debug.Print TypeName(V) & \" \" & V.Count & \" \" & V(1) & \" \" & V(2) & \" \" & TypeName(V(3)) & \" \" & TypeName(V(4))"));

    // c. a Date has no zone: ISO 8601 with no offset, a day before 1899 included.
    [TestMethod]
    [DataRow("V = DateSerial(2026, 11, 26) + TimeSerial(14, 30, 0)", "\"2026-11-26T14:30:00\"", DisplayName = "an afternoon")]
    [DataRow("V = #3/4/1800 6:00:00 AM#", "\"1800-03-04T06:00:00\"", DisplayName = "a morning before 1899")]
    public void ADate_IsIsoTextWithNoOffset(string assignment, string expected)
        => Assert.AreEqual(expected, Json(assignment));

    [TestMethod]
    public void IsoTextWithNoOffset_IsTheDateForADate()
        => Assert.AreEqual(new DateTime(1800, 3, 4, 6, 0, 0), ((VBDateValue)Converted("\"1800-03-04T06:00:00\"", VBDateType.TypeInfo)).Value);

    // c. an offset would be read in the zone the program runs in.
    [TestMethod]
    [DataRow("\"2026-11-26T14:30:00Z\"", DisplayName = "UTC")]
    [DataRow("\"2026-11-26T14:30:00+01:00\"", DisplayName = "an offset")]
    [DataRow("\"26/11/2026\"", DisplayName = "no ISO 8601")]
    public void TextThatIsNoIsoMomentWithNoOffset_ForADate_IsATypeMismatch(string json)
        => AssertError(VBRuntimeErrorId.TypeMismatch, Value(json, _ => VBDateType.TypeInfo).Error);

    // c. a Variant is not told it holds a Date: the text stays a String.
    [TestMethod]
    public void IsoText_InAVariant_IsAString()
        => CollectionAssert.AreEqual(new[] { "String" }, Read("\"2026-11-26T14:30:00\"", body: "Debug.Print TypeName(V)"));

    // d. every digit: through a Double, both would lose their last ones.
    [TestMethod]
    [DataRow("V = 922337203685477.5807@", "922337203685477.5807", DisplayName = "Currency")]
    [DataRow("V = CDec(\"79228162514264337593543950335\")", "79228162514264337593543950335", DisplayName = "Decimal")]
    public void ACurrencyOrADecimal_IsANumberOfEveryDigit(string assignment, string expected)
        => Assert.AreEqual(expected, Json(assignment));

    [TestMethod]
    public void ANumberOfEveryDigit_IsThatCurrencyOrDecimal()
    {
        Assert.AreEqual(922337203685477.5807m, ((VBCurrencyValue)Converted("922337203685477.5807", VBCurrencyType.TypeInfo)).Value.Value);
        Assert.AreEqual(79228162514264337593543950335m, ((VBDecimalValue)Converted("79228162514264337593543950335", VBDecimalType.TypeInfo)).Value);
    }

    // e. no value, whichever of the three.
    [TestMethod]
    [DataRow("V = Empty", DisplayName = "Empty")]
    [DataRow("V = Null", DisplayName = "Null")]
    [DataRow("Set V = Nothing", DisplayName = "Nothing")]
    public void EmptyNullAndNothing_AreNull(string assignment)
        => Assert.AreEqual("null", Json(assignment));

    [TestMethod]
    public void Null_IsNullInAVariant_AndNothingInAnObject()
    {
        Assert.IsInstanceOfType<VBNullValue>(((VBVariantValue)Converted("null", VBVariantType.TypeInfo)).TypedValue);
        Assert.IsTrue(((VBObjectValue)Converted("null", VBObjectType.TypeInfo)).IsNothing());
    }

    // e. MS-VBAL §5.5.1.2.10: Null let to a resizable array or a UDT is a type mismatch. A fixed-size array is not a let target, for Null as for any value.
    [TestMethod]
    [DataRow("Variant()")]
    [DataRow("Long()")]
    [DataRow("UDT")]
    [DataRow("a fixed-size Long array")]
    public void Null_InAnArrayOrAUserDefinedType_IsATypeMismatch(string type)
        => AssertError(VBRuntimeErrorId.TypeMismatch, Value("null", _ => type switch
        {
            "Variant()" => new VBResizableArrayType(VBVariantType.TypeInfo),
            "Long()" => new VBResizableArrayType(VBLongType.TypeInfo),
            "UDT" => Point(),
            _ => new VBFixedSizeArrayType(VBLongType.TypeInfo),
        }).Error);

    private static VBUserDefinedType Point()
    {
        var uri = TestUri.TestModuleUserDefinedTypeUri("Point");
        return new VBUserDefinedType(
            new VBUserDefinedTypeMemberSymbol(uri, uri, "Point", ScopeKind.Module, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public), []);
    }

    // e. MS-VBAL §5.5.1.2.10: Null let to any other type that is not a Variant is an invalid use of Null.
    [TestMethod]
    [DataRow("Long")]
    [DataRow("String")]
    [DataRow("Date")]
    [DataRow("Boolean")]
    public void Null_InAnyOtherType_IsInvalidUseOfNull(string type)
        => AssertError(VBRuntimeErrorId.InvalidUseOfNull, Value("null", _ => type switch
        {
            "Long" => VBLongType.TypeInfo,
            "String" => VBStringType.TypeInfo,
            "Date" => VBDateType.TypeInfo,
            _ => VBBooleanType.TypeInfo,
        }).Error);

    // f. a Collection is an array of its members, an empty one too.
    [TestMethod]
    public void ACollection_IsAnArrayOfItsMembers()
        => Assert.AreEqual("""[1,"two",[3,4],[]]""", Json(
            "Set V = New Collection", "Set C = New Collection", "V.Add 1", "V.Add \"two\"", "V.Add Array(3, 4)", "V.Add C"));

    // f. an object held twice is written twice; one that holds itself has no end.
    [TestMethod]
    public void AnObjectHeldTwice_IsWrittenTwice_AndOneThatHoldsItselfIsATypeMismatch()
    {
        Assert.AreEqual("""[[1],[1]]""", Json("Set C = New Collection", "C.Add 1", "V = Array(C, C)"));

        AssertError(VBRuntimeErrorId.TypeMismatch, Written("Set V = New Collection", "V.Add V").Error);
    }

    // f. a library's object that is neither a Dictionary nor a Collection has no JSON value (an instance of a class of the workspace has: JsonInstancesTests).
    [TestMethod]
    public void AnotherObject_IsATypeMismatch()
        => AssertError(VBRuntimeErrorId.TypeMismatch, Written("Set V = CreateObject(\"Scripting.FileSystemObject\")").Error);

    // g. MS-VBAL §3.3.2: the subtype a literal of the same digits has; the sign is not part of the literal.
    [TestMethod]
    [DataRow("5", "Integer", 5d)]
    [DataRow("32767", "Integer", 32767d)]
    [DataRow("32768", "Long", 32768d)]
    [DataRow("-32768", "Long", -32768d)]
    [DataRow("2147483647", "Long", 2147483647d)]
    [DataRow("2147483648", "Double", 2147483648d)]
    [DataRow("-2147483648", "Double", -2147483648d)]
    [DataRow("5.0", "Double", 5d)]
    [DataRow("1e2", "Double", 100d)]
    public void AJsonNumber_InAVariant_IsTheSubtypeOfALiteralOfItsDigits(string json, string subtype, double expected)
    {
        var held = ((VBVariantValue)Converted(json, VBVariantType.TypeInfo)).TypedValue;

        Assert.AreEqual(subtype, held.TypeInfo.Name);
        Assert.AreEqual(expected, Convert.ToDouble(held.RuntimeValue.BoxedValue, System.Globalization.CultureInfo.InvariantCulture));
    }

    // into a type of its own, a JSON value is let-coerced, with the errors MS-VBA raises: 13 for text that is not a number, 6 past the type's range.
    [TestMethod]
    [DataRow("\"12\"", 12)]
    [DataRow("true", -1)]
    public void AJsonValue_ForALong_IsLetCoerced(string json, int expected)
        => Assert.AreEqual(expected, ((VBLongValue)Converted(json, VBLongType.TypeInfo)).Value);

    [TestMethod]
    [DataRow("\"abc\"", VBRuntimeErrorId.TypeMismatch)]
    [DataRow("3000000000", VBRuntimeErrorId.Overflow)]
    public void AJsonValue_ThatNoLongIs_IsTheErrorOfItsLetCoercion(string json, VBRuntimeErrorId expected)
        => AssertError(expected, Value(json, _ => VBLongType.TypeInfo).Error);

    // MS-VBAL §2.2: a LongPtr is let-coerced as the type it is an alias of, LongLong in a 64-bit environment and Long in a 32-bit one, and is a LongPtr
    // as wide as it.
    [TestMethod]
    [DataRow(true, "\"12\"", 12L, DisplayName = "64-bit, text")]
    [DataRow(true, "true", -1L, DisplayName = "64-bit, a Boolean")]
    [DataRow(true, "3000000000", 3000000000L, DisplayName = "64-bit, past a Long's range")]
    [DataRow(false, "\"12\"", 12L, DisplayName = "32-bit, text")]
    [DataRow(false, "true", -1L, DisplayName = "32-bit, a Boolean")]
    public void AJsonValue_ForALongPtr_IsLetCoercedAsTheTypeItIsAnAliasOf(bool is64Bit, string json, long expected)
    {
        VBType declared = is64Bit ? VBLongPtrType_x64.TypeInfo : VBLongPtrType_x86.TypeInfo;

        var pointer = (VBLongPtrValue)Converted(json, declared);

        Assert.AreEqual(expected, pointer.Value);
        Assert.AreEqual(declared, pointer.TypeInfo);
        Assert.AreEqual(is64Bit ? sizeof(long) : sizeof(int), pointer.Size);
    }

    [TestMethod]
    [DataRow(true, "\"abc\"", VBRuntimeErrorId.TypeMismatch, DisplayName = "64-bit, text that is not a number")]
    [DataRow(false, "\"abc\"", VBRuntimeErrorId.TypeMismatch, DisplayName = "32-bit, text that is not a number")]
    [DataRow(false, "3000000000", VBRuntimeErrorId.Overflow, DisplayName = "32-bit, past a Long's range")]
    public void AJsonValue_ThatNoLongPtrIs_IsTheErrorOfItsLetCoercion(bool is64Bit, string json, VBRuntimeErrorId expected)
        => AssertError(expected, Value(json, _ => is64Bit ? VBLongPtrType_x64.TypeInfo : VBLongPtrType_x86.TypeInfo).Error);

    // MS-VBAL §2.2: a LongPtr is a number, whichever width it is.
    [TestMethod]
    [DataRow(true, "3000000000", DisplayName = "64-bit")]
    [DataRow(false, "-5", DisplayName = "32-bit")]
    public void ALongPtr_IsItsJsonNumber(bool is64Bit, string expected)
    {
        string? written = null;
        RuntimeSourceHarness.Run(fileSystem: null, [], output: null, standardLibrary: true, session =>
        {
            var pointer = is64Bit ? new VBLongPtrValue(3000000000L) : new VBLongPtrValue(-5);
            var error = new JsonValues(session, session.Symbols.Resolver).ToJson(pointer, out var json);
            Assert.IsNull(error, error?.Verbose);
            written = json?.ToJsonString();
        }, "Debug.Print 1");

        Assert.AreEqual(expected, written);
    }

    // the scalars: a Single as its own shortest digits, and a String's quotes escaped.
    [TestMethod]
    [DataRow("V = CByte(7)", "7")]
    [DataRow("V = 1.1!", "1.1")]
    [DataRow("V = 0.1", "0.1")]
    [DataRow("V = True", "true")]
    [DataRow("V = \"a\"\"b\"", "\"a\\u0022b\"")]
    public void AScalar_IsItsJsonValue(string assignment, string expected)
        => Assert.AreEqual(expected, Json(assignment));

    private static readonly DateTime Afternoon = new(2026, 12, 18, 14, 30, 15);

    // a typed leaf, as a library makes one: a JSON value that holds the .NET value, made with the overload of its own type.
    private static JsonNode? TypedLeaf(string kind) => kind switch
    {
        "bool" => JsonValue.Create(true),
        "byte" => JsonValue.Create((byte)200),
        "sbyte" => JsonValue.Create((sbyte)-5),
        "short" => JsonValue.Create((short)-5),
        "ushort" => JsonValue.Create(ushort.MaxValue),
        "int" => JsonValue.Create(5),
        "uint" => JsonValue.Create(4000000000u),
        "long" => JsonValue.Create(5L),
        "ulong" => JsonValue.Create(5UL),
        "ulong past LongLong" => JsonValue.Create(ulong.MaxValue),
        "float" => JsonValue.Create(0.1f),
        "float NaN" => JsonValue.Create(float.NaN),
        "double" => JsonValue.Create(0.1),
        "double infinity" => JsonValue.Create(double.PositiveInfinity),
        "decimal" => JsonValue.Create(12345678901234567890.125m),
        "DateTime" => JsonValue.Create(Afternoon),
        "DateTime UTC" => JsonValue.Create(DateTime.SpecifyKind(Afternoon, DateTimeKind.Utc)),
        "DateTime before 100" => JsonValue.Create(DateTime.MinValue),
        "DateTimeOffset" => JsonValue.Create(new DateTimeOffset(Afternoon, TimeSpan.FromHours(-5))),
        "TimeSpan" => JsonValue.Create(new TimeSpan(6, 0, 0)),
        "TimeSpan of a day" => JsonValue.Create(TimeSpan.FromDays(1)),
        "TimeSpan below zero" => JsonValue.Create(TimeSpan.FromSeconds(-1)),
        "Guid" => JsonValue.Create(new Guid("0F8FAD5B-D9CB-469F-A165-70867728950E")),
        "byte[]" => JsonValue.Create(new byte[] { 1, 2, 255 }),
        "string" => JsonValue.Create("5"),
        "char" => JsonValue.Create('a'),
        "DateOnly" => JsonValue.Create(new DateOnly(2026, 12, 18)),
        "TimeOnly" => JsonValue.Create(new TimeOnly(14, 30, 15)),
        "IntPtr" => JsonValue.Create(new IntPtr(1)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    // a typed leaf is the value of its .NET type, whatever its text would read as: an int is a Long where the text 5 is an Integer, and a DateTime a Date
    // where text stays a String. A .NET string, and a type the table does not name, is read as its JSON text is.
    [TestMethod]
    [DataRow("bool", "Boolean True")]
    [DataRow("byte", "Byte 200")]
    [DataRow("sbyte", "Integer -5")]
    [DataRow("short", "Integer -5")]
    [DataRow("ushort", "Long 65535")]
    [DataRow("int", "Long 5")]
    [DataRow("uint", "LongLong 4000000000")]
    [DataRow("long", "LongLong 5")]
    [DataRow("ulong", "LongLong 5")]
    [DataRow("float", "Single 0.1")]
    [DataRow("double", "Double 0.1")]
    [DataRow("decimal", "Decimal 12345678901234567890.125")]
    [DataRow("DateTime", "Date 12/18/2026 2:30:15 PM")]
    [DataRow("DateTime UTC", "Date 12/18/2026 2:30:15 PM")]
    [DataRow("DateTimeOffset", "Date 12/18/2026 7:30:15 PM")]
    [DataRow("TimeSpan", "Date 6:00:00 AM")]
    [DataRow("Guid", "String 0f8fad5b-d9cb-469f-a165-70867728950e")]
    [DataRow("string", "String 5")]
    [DataRow("char", "String a")]
    [DataRow("DateOnly", "String 2026-12-18")]
    [DataRow("TimeOnly", "String 14:30:15")]
    public void ATypedLeaf_InAVariant_IsTheValueOfItsNetType(string kind, string expected)
        => CollectionAssert.AreEqual(new[] { expected }, Read(TypedLeaf(kind), body: "Debug.Print TypeName(V) & \" \" & CStr(V)"));

    [TestMethod]
    public void AByteArrayLeaf_IsAByteArrayFrom0_InAVariantAndForAByteArray()
    {
        const string Print = "Debug.Print TypeName(V) & \" \" & LBound(V) & \" \" & UBound(V) & \" \" & V(0) & \" \" & V(2)";

        CollectionAssert.AreEqual(new[] { "Byte() 0 2 1 255" }, Read(TypedLeaf("byte[]"), body: Print));
        CollectionAssert.AreEqual(new[] { "Byte() 0 2 1 255" }, Read(TypedLeaf("byte[]"), _ => new VBResizableArrayType(VBByteType.TypeInfo), Print));
    }

    // past what its type holds, a typed leaf is 6, as a value past a type's range is.
    [TestMethod]
    [DataRow("ulong past LongLong")]
    [DataRow("float NaN")]
    [DataRow("double infinity")]
    [DataRow("DateTime before 100")]
    [DataRow("TimeSpan of a day")]
    [DataRow("TimeSpan below zero")]
    public void ATypedLeaf_PastWhatTheLanguageHolds_IsAnOverflow(string kind)
        => AssertError(VBRuntimeErrorId.Overflow, Value(TypedLeaf(kind), _ => VBVariantType.TypeInfo).Error);

    // a leaf of a type the table does not name, and that has no JSON text, has no value in the language: 13.
    [TestMethod]
    public void ALeafWithNoJsonText_IsATypeMismatch()
        => AssertError(VBRuntimeErrorId.TypeMismatch, Value(TypedLeaf("IntPtr"), _ => VBVariantType.TypeInfo).Error);

    // into a declared type, a typed leaf is let-coerced from its value: the Single 0.1 is a Double of the Single's digits, and a Date is a String as CStr
    // gives it.
    [TestMethod]
    [DataRow("float", "Double", "0.100000001490116")]
    [DataRow("DateTime", "Date", "12/18/2026 2:30:15 PM")]
    [DataRow("DateTime", "String", "12/18/2026 2:30:15 PM")]
    [DataRow("Guid", "String", "0f8fad5b-d9cb-469f-a165-70867728950e")]
    [DataRow("bool", "Long", "-1")]
    [DataRow("long", "Integer", "5")]
    public void ATypedLeaf_ForADeclaredType_IsLetCoercedFromItsValue(string kind, string type, string expected)
        => CollectionAssert.AreEqual(new[] { $"{type} {expected}" }, Read(TypedLeaf(kind), _ => type switch
        {
            "Double" => VBDoubleType.TypeInfo,
            "Date" => VBDateType.TypeInfo,
            "Long" => VBLongType.TypeInfo,
            "Integer" => VBIntegerType.TypeInfo,
            _ => VBStringType.TypeInfo,
        }, "Debug.Print TypeName(V) & \" \" & CStr(V)"));

    // typed, a Date is a DateTime and a Byte array a byte[], which read back as the same Date and Byte array; text JSON keeps its forms.
    [TestMethod]
    public void TypedJson_OfADateAndAByteArray_IsADateTimeAndAByteArray_ThatReadBack()
    {
        var output = new RuntimeOutputBuffer();
        JsonNode? date = null, bytes = null, text = null;
        RuntimeSourceHarness.Run(fileSystem: null, [V, C], output, standardLibrary: true, session =>
        {
            var typed = new JsonValues(session, session.Symbols.Resolver, typed: true);
            Assert.IsNull(typed.ToJson(new VBDateValue(Afternoon.ToOADate()), out date));
            Assert.IsNull(typed.ToJson(Bytes([1, 2, 255]), out bytes));
            Assert.IsNull(new JsonValues(session, session.Symbols.Resolver).ToJson(Bytes([1, 2, 255]), out text));
        }, "Debug.Print 1");

        Assert.AreEqual(Afternoon, date!.GetValue<DateTime>());
        CollectionAssert.AreEqual(new byte[] { 1, 2, 255 }, bytes!.GetValue<byte[]>());
        Assert.AreEqual("[1,2,255]", text!.ToJsonString());
        CollectionAssert.AreEqual(new[] { "Date 12/18/2026 2:30:15 PM" }, Read(date, body: "Debug.Print TypeName(V) & \" \" & CStr(V)"));
        CollectionAssert.AreEqual(new[] { "Byte() 2 255" }, Read(bytes, body: "Debug.Print TypeName(V) & \" \" & UBound(V) & \" \" & V(2)"));
    }

    private static VBResizableByteArrayValue Bytes(byte[] bytes)
        => RDCore.Runtime.Semantics.Conversion.VBByteArrayCoercionHelpers.FromBytes(bytes);
}
