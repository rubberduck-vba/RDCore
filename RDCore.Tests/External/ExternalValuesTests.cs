using RDCore.External.Automation;
using RDCore.External.Protocol;
using RDCore.SDK.Platform.Channels;
using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace RDCore.Tests.External;

/// <summary>
/// A value that crosses to or from the external host reads back as the value it was written as, of the same type: the two ends speak the same neutral values, and
/// only an object is not what it was - it is its handle, which the end that holds it turns back into it.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class ExternalValuesTests
{
    private static object? RoundTrip(object? value, Func<object, long>? handleOf = null, Func<long, object>? objectOf = null)
        => ExternalValues.FromWire(ExternalValues.ToWire(value, handleOf ?? (_ => 0)), objectOf ?? (_ => new object()));

    [TestMethod]
    public void EveryScalar_ReadsBackAsTheSameValue_OfTheSameType()
    {
        object[] scalars =
        [
            true, (byte)7, (sbyte)-7, (short)-300, (ushort)300, -70000, 70000u, -1L << 40, 1UL << 63,
            1.5f, Math.PI, 123.456789m, "quack", string.Empty,
            new DateTime(2026, 10, 10, 14, 30, 15),
        ];

        foreach (var scalar in scalars)
        {
            var back = RoundTrip(scalar);
            Assert.AreEqual(scalar.GetType(), back!.GetType(), $"{scalar} crossed as {back.GetType()}");
            Assert.AreEqual(scalar, back);
        }
    }

    [TestMethod]
    public void AFloatingPointNumber_CrossesWithoutLosingADigit()
    {
        Assert.AreEqual(0.1 + 0.2, RoundTrip(0.1 + 0.2));
        Assert.AreEqual(float.Epsilon, RoundTrip(float.Epsilon));
    }

    // MS-VBAL §2.1: a Date is a day from January 1, 100. A server's own dates begin earlier.
    [TestMethod]
    public void ADateBeforeTheYear100_IsAnOverflow_AloneAndInAnArray()
    {
        var early = new DateTime(99, 12, 31);
        object[] values = [early, new object[] { 1, early }, new DateTime[] { early }];

        foreach (var value in values)
        {
            var refused = Assert.ThrowsExactly<AutomationException>(() => RoundTrip(value), value.GetType().Name);
            Assert.AreEqual(unchecked((int)0x8002000A), refused.HResult, value.GetType().Name);
        }

        Assert.AreEqual(new DateTime(100, 1, 1), RoundTrip(new DateTime(100, 1, 1)));
    }

    [TestMethod]
    public void EmptyNullAndAnArgumentLeftOut_AreToldApart()
    {
        Assert.IsNull(RoundTrip(null));
        Assert.AreSame(DBNull.Value, RoundTrip(DBNull.Value));
        Assert.AreSame(Missing.Value, RoundTrip(Missing.Value));
    }

    [TestMethod]
    public void ACurrencyAndAnError_KeepWhatTheyAre_WhichTheirNumbersAloneWouldNot()
    {
        // CS0618: a Currency is a CurrencyWrapper on the wire, as the IDispatch marshaller is given one.
#pragma warning disable CS0618
        Assert.AreEqual(12.3456m, Assert.IsInstanceOfType<CurrencyWrapper>(RoundTrip(new CurrencyWrapper(12.3456m))).WrappedObject);
#pragma warning restore CS0618
        Assert.AreEqual(448, Assert.IsInstanceOfType<ErrorWrapper>(RoundTrip(new ErrorWrapper(448))).ErrorCode);
    }

    // the HRESULT of an Error crosses whole: the facility of VBA's errors is what tells a standard error code apart from another error value.
    [TestMethod]
    public void AnError_KeepsItsFacility()
        => Assert.AreEqual(unchecked((int)0x800A07D7), Assert.IsInstanceOfType<ErrorWrapper>(RoundTrip(new ErrorWrapper(unchecked((int)0x800A07D7)))).ErrorCode);

    [TestMethod]
    public void AnObject_CrossesAsItsHandle_AndNothingAsNoObject()
    {
        var held = new object();
        var other = new object();

        var back = RoundTrip(held, handleOf: value => ReferenceEquals(value, held) ? 42 : -1, objectOf: handle => handle == 42 ? other : new object());

        Assert.AreSame(other, back);
        // CA1416: a wrapper of no object asks nothing of COM, and Nothing crosses on every platform.
#pragma warning disable CA1416
        Assert.IsNull(Assert.IsInstanceOfType<DispatchWrapper>(RoundTrip(new DispatchWrapper(null))).WrappedObject);
#pragma warning restore CA1416
    }

    [TestMethod]
    public void AnArray_KeepsItsElementType_ItsBounds_AndWhereEachElementIs()
    {
        var array = (int[,])Array.CreateInstance(typeof(int), [2, 3], [1, 0]);
        for (var row = 1; row <= 2; row++)
        {
            for (var column = 0; column <= 2; column++)
            {
                array[row, column] = (row * 10) + column;
            }
        }

        var back = Assert.IsInstanceOfType<int[,]>(RoundTrip(array));

        Assert.AreEqual(1, back.GetLowerBound(0));
        Assert.AreEqual(2, back.GetUpperBound(0));
        Assert.AreEqual(0, back.GetLowerBound(1));
        Assert.AreEqual(2, back.GetUpperBound(1));
        Assert.AreEqual(21, back[2, 1]);
        Assert.AreEqual(12, back[1, 2]);
    }

    [TestMethod]
    public void AnArrayOfAnything_IsAnArrayOfAnything_WhoseElementsAreEachWhatTheyAre()
    {
        // CS0618: a Currency is a CurrencyWrapper on the wire, as the IDispatch marshaller is given one.
#pragma warning disable CS0618
        var back = Assert.IsInstanceOfType<object?[]>(RoundTrip(new object?[] { 1, "two", null, new CurrencyWrapper(3m) }));

        Assert.AreEqual(1, back[0]);
        Assert.AreEqual("two", back[1]);
        Assert.IsNull(back[2]);
        Assert.IsInstanceOfType<CurrencyWrapper>(back[3]);
#pragma warning restore CS0618
    }

    [TestMethod]
    public void AnArrayWithNoElements_CrossesAsOne()
    {
        var back = Assert.IsInstanceOfType<string[]>(RoundTrip(Array.Empty<string>()));
        Assert.IsEmpty(back);
        Assert.IsEmpty(Assert.IsInstanceOfType<object?[]>(AcrossTheChannel(Array.Empty<object?>())));
    }

    [TestMethod]
    public void APackedArray_CrossesAsOneByteForEachKind_AndEightForEachNumber()
    {
        var wire = ExternalValues.ToWire(new object?[] { 1.5, null, "duck", true, DBNull.Value }, _ => 0);
        byte[] kinds =
        [
            (byte)ExternalValueKind.Double, (byte)ExternalValueKind.Empty, (byte)ExternalValueKind.String,
            (byte)ExternalValueKind.Boolean, (byte)ExternalValueKind.Null,
        ];
        var numbers = new byte[16];
        BinaryPrimitives.WriteDoubleLittleEndian(numbers, 1.5);
        BinaryPrimitives.WriteDoubleLittleEndian(numbers.AsSpan(8), 1);

        // as the channel writes a call.
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(wire, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.AreEqual(Convert.ToBase64String(kinds), json.RootElement.GetProperty("elementKinds").GetString());
        Assert.AreEqual(Convert.ToBase64String(numbers), json.RootElement.GetProperty("numbers").GetString());
    }

    // the kinds, numbers and texts of a packed array are the other end's: ones that don't agree, or don't fill the array, are refused.
    [TestMethod]
    [DataRow(3, 15, 1, DisplayName = "a number short of a byte")]
    [DataRow(3, 8, 1, DisplayName = "a number missing")]
    [DataRow(3, 17, 1, DisplayName = "a byte after the numbers")]
    [DataRow(3, 24, 1, DisplayName = "a number too many")]
    [DataRow(3, 16, 0, DisplayName = "a text missing")]
    [DataRow(3, 16, 2, DisplayName = "a text too many")]
    [DataRow(2, 8, 1, DisplayName = "fewer kinds than elements")]
    [DataRow(4, 16, 1, DisplayName = "more kinds than elements")]
    public void APackedArray_WhosePartsDoNotFillIt_IsATypeMismatch(int kindCount, int numberBytes, int textCount)
    {
        // the first three are the kinds of the array's own elements, and the fourth is one that takes neither a number nor a text.
        byte[] kinds = [(byte)ExternalValueKind.Double, (byte)ExternalValueKind.String, (byte)ExternalValueKind.Double, (byte)ExternalValueKind.Empty];
        var wire = ExternalValues.ToWire(new object?[] { 1.5, "duck", 2.5 }, _ => 0) with
        {
            ElementKinds = kinds[..kindCount],
            Numbers = new byte[numberBytes],
            Texts = [.. Enumerable.Repeat("duck", textCount)],
        };

        var refused = Assert.ThrowsExactly<AutomationException>(() => ExternalValues.FromWire(wire, _ => new object()));

        Assert.AreEqual(unchecked((int)0x80020005), refused.HResult);
    }

    private static object? AcrossTheChannel(object? value, Func<object, long>? handleOf = null, Func<long, object>? objectOf = null)
        => ExternalValues.FromWire(Echoed(ExternalValues.ToWire(value, handleOf ?? (_ => 0))), objectOf ?? (_ => new object()));

    // what crosses the external host's channel is what its JSON writes and reads back: a channel in the test's own process, answering a value with itself.
    private static ExternalValue Echoed(ExternalValue sent)
    {
        var name = $"RDCore.Tests.{Guid.NewGuid():N}";
        var accepting = CallChannel.ListenAsync(name);
        using var calling = CallChannel.Connect(name, TimeSpan.FromSeconds(30));
        // the listening end completes on a thread of its own once both pipes are connected, and never needs this one.
#pragma warning disable VSTHRD002
        using var answering = accepting.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        answering.Handle<ExternalValue, ExternalValue>("echo", crossed => crossed);
        answering.Start();
        calling.Start();

        return calling.Call<ExternalValue, ExternalValue>("echo", sent);
    }

    // a number reads back with its sign and every digit, a Currency and an Error as what they wrap, an array with its bounds and each element where it was, and
    // anything else as an equal value.
    private static void AssertCrossed(object? sent, object? back, string where)
    {
        Assert.AreEqual(sent?.GetType(), back?.GetType(), where);
        switch (sent)
        {
            case Array array:
                var crossed = (Array)back!;
                for (var dimension = 0; dimension < array.Rank; dimension++)
                {
                    Assert.AreEqual(array.GetLowerBound(dimension), crossed.GetLowerBound(dimension), $"{where}: the lower bound of dimension {dimension}");
                    Assert.AreEqual(array.GetLength(dimension), crossed.GetLength(dimension), $"{where}: the length of dimension {dimension}");
                }

                // two arrays of one shape enumerate their elements in the same order.
                var sentElements = array.Cast<object?>().ToArray();
                var crossedElements = crossed.Cast<object?>().ToArray();
                for (var index = 0; index < sentElements.Length; index++)
                {
                    AssertCrossed(sentElements[index], crossedElements[index], $"{where}, element {index}");
                }

                break;

            case double number:
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(number), BitConverter.DoubleToInt64Bits((double)back!), where);
                break;

            case float number:
                Assert.AreEqual(BitConverter.SingleToInt32Bits(number), BitConverter.SingleToInt32Bits((float)back!), where);
                break;

            // CS0618: a Currency is a CurrencyWrapper on the wire, as the IDispatch marshaller is given one.
#pragma warning disable CS0618
            case CurrencyWrapper currency:
                Assert.AreEqual(currency.WrappedObject, ((CurrencyWrapper)back!).WrappedObject, where);
                break;
#pragma warning restore CS0618

            case ErrorWrapper error:
                Assert.AreEqual(error.ErrorCode, ((ErrorWrapper)back!).ErrorCode, where);
                break;

            default:
                Assert.AreEqual(sent, back, where);
                break;
        }
    }

    // every scalar at the edges of its type: the values a block of cells, or the data of an array a Declare'd function is given, can hold.
    private static object?[] ScalarsAtTheirEdges()
    {
        // CS0618: a Currency is a CurrencyWrapper on the wire, as the IDispatch marshaller is given one.
#pragma warning disable CS0618
        return
        [
            true, false, byte.MinValue, byte.MaxValue, sbyte.MinValue, sbyte.MaxValue, short.MinValue, short.MaxValue, ushort.MaxValue,
            int.MinValue, int.MaxValue, uint.MaxValue, long.MinValue, long.MaxValue, ulong.MaxValue,
            0.1f, 1f / 3, float.Epsilon, float.MaxValue, -0f, 0.1 + 0.2, 1.0 / 3, Math.PI, double.Epsilon, double.MaxValue, -0.0,
            decimal.MaxValue, decimal.MinValue, 123.456789m, new CurrencyWrapper(922337203685477.5807m), new CurrencyWrapper(-922337203685477.5808m),
            new DateTime(2026, 10, 10, 14, 30, 15), new DateTime(1850, 3, 1, 6, 15, 30), new DateTime(9999, 12, 31, 23, 59, 59),
            "quack", string.Empty, "éàç€", new ErrorWrapper(unchecked((int)0x800A07D7)), new ErrorWrapper(448), null, DBNull.Value,
        ];
#pragma warning restore CS0618
    }

    [TestMethod]
    public void EveryScalar_AtTheEdgesOfItsType_CrossesTheChannel_InABlockOfCells_AsTheSameValue_OfTheSameType_WhereItWas()
    {
        var values = ScalarsAtTheirEdges();

        // a block of cells is numbered from 1, both ways. The second column holds the values in the other order, so each kind sits beside every other.
        var block = Array.CreateInstance(typeof(object), [values.Length, 2], [1, 1]);
        for (var row = 0; row < values.Length; row++)
        {
            block.SetValue(values[row], row + 1, 1);
            block.SetValue(values[values.Length - 1 - row], row + 1, 2);
        }

        AssertCrossed(block, AcrossTheChannel(block), "the block");
    }

    [TestMethod]
    public void AnArrayOfOneDimension_CrossesTheChannel_WithItsLowerBound_AndWhereEachElementIs()
    {
        var values = ScalarsAtTheirEdges();
        var fromOne = Array.CreateInstance(typeof(object), [values.Length], [1]);
        Array.Copy(values, 0, fromOne, 1, values.Length);

        AssertCrossed(values, AcrossTheChannel(values), "from 0");
        AssertCrossed(fromOne, AcrossTheChannel(fromOne), "from 1");
    }

    // the data of a Byte() a Declare'd function is given the address of, 4 KB of it, holding every value a byte has.
    [TestMethod]
    public void FourKilobytes_CrossTheChannel_AsTheSameBytes()
    {
        var bytes = new byte[4096];
        for (var index = 0; index < bytes.Length; index++)
        {
            bytes[index] = (byte)(index * 7);
        }

        AssertCrossed(bytes, AcrossTheChannel(bytes), "the bytes");
        AssertCrossed(bytes.Cast<object?>().ToArray(), AcrossTheChannel(bytes.Cast<object?>().ToArray()), "the bytes, each as a value of its own");
    }

    [TestMethod]
    [DataRow(0, 3)]
    [DataRow(1, 3)]
    [DataRow(0, 0)]
    public void AnArrayOfBytes_CrossesAsItsBytesAlone(int lowerBound, int length)
    {
        var body = Array.CreateInstance(typeof(byte), [length], [lowerBound]);
        for (var index = 0; index < length; index++)
        {
            body.SetValue((byte)(253 + index), lowerBound + index);
        }

        var wire = ExternalValues.ToWire(body, _ => 0);

        CollectionAssert.AreEqual(body.Cast<byte>().ToArray(), wire.Bytes);
        Assert.IsNull(wire.Elements, "no value for each byte");
        Assert.IsNull(wire.ElementKinds, "no kind for each byte");
        Assert.IsNull(wire.Numbers, "no number for each byte");
        AssertCrossed(body, RoundTrip(body), "the bytes");
    }

    // .NET lays out an array of two dimensions the last subscript varying fastest, the other way from a SAFEARRAY: its memory isn't what crosses.
    [TestMethod]
    public void AnArrayOfBytesOfTwoDimensions_KeepsEachByteWhereItWas()
    {
        var bytes = (byte[,])Array.CreateInstance(typeof(byte), [2, 3], [1, 0]);
        for (var row = 1; row <= 2; row++)
        {
            for (var column = 0; column <= 2; column++)
            {
                bytes[row, column] = (byte)((row * 10) + column);
            }
        }

        AssertCrossed(bytes, RoundTrip(bytes), "the bytes");
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(4)]
    public void AnArrayOfBytes_WhoseBytesAreNotItsLength_IsATypeMismatch(int count)
    {
        var wire = ExternalValues.ToWire(new byte[3], _ => 0) with { Bytes = new byte[count] };

        var refused = Assert.ThrowsExactly<AutomationException>(() => ExternalValues.FromWire(wire, _ => new object()));

        Assert.AreEqual(unchecked((int)0x80020005), refused.HResult);
    }

    [TestMethod]
    public void AnArrayOfCurrency_CrossesAsOne()
    {
        // CS0618: a Currency is a CurrencyWrapper on the wire, as the IDispatch marshaller is given one.
#pragma warning disable CS0618
        var amounts = new[] { new CurrencyWrapper(12.5m), new CurrencyWrapper(-0.0001m) };
#pragma warning restore CS0618

        AssertCrossed(amounts, AcrossTheChannel(amounts), "the amounts");
    }

    [TestMethod]
    public void AnArrayOfObjects_CrossesAsOne_EachElementAsItsHandle_AndNothingAsNoObject()
    {
        var held = new object();
        var other = new object();

        var back = Assert.IsInstanceOfType<UnknownWrapper[]>(AcrossTheChannel(
            new[] { new UnknownWrapper(null), new UnknownWrapper(held) },
            handleOf: value => ReferenceEquals(value, held) ? 42 : -1,
            objectOf: handle => handle == 42 ? other : new object()));

        Assert.HasCount(2, back);
        Assert.IsNull(back[0].WrappedObject);
        Assert.AreSame(other, back[1].WrappedObject);
    }

    // the memory of a record's runs that cross as their memory (NativeField.AsBytes) crosses beside the values of its other fields.
    [TestMethod]
    public void TheBytesOfARecordsRuns_CrossTheChannel_BesideItsValues_AsTheSameBytes()
    {
        var bytes = new byte[4096];
        for (var index = 0; index < bytes.Length; index++)
        {
            bytes[index] = (byte)(index * 7);
        }

        var crossed = Echoed(ExternalValues.ToWire(new object?[] { 7, "quack" }, _ => 0) with { Bytes = bytes });

        CollectionAssert.AreEqual(bytes, crossed.Bytes);
        CollectionAssert.AreEqual(new object?[] { 7, "quack" }, (object?[])ExternalValues.FromWire(crossed, _ => new object())!);
    }

    // a record whose every field crosses as its memory crosses as its bytes alone: no array of values, and no value of a field reads back.
    [TestMethod]
    public void ARecordWhoseEveryFieldCrossesAsItsMemory_CrossesTheChannelAsItsBytesAlone()
    {
        byte[] bytes = [1, 2, 3, 255];

        var crossed = Echoed(ExternalValues.FieldsToWire([], bytes, _ => 0));

        Assert.AreEqual(ExternalValueKind.Empty, crossed.Kind, "no array of values crosses");
        CollectionAssert.AreEqual(bytes, crossed.Bytes);
        CollectionAssert.AreEqual(Array.Empty<object?>(), ExternalValues.FieldsFromWire(crossed, _ => new object()), "no field holds a value");
    }

    // the fields of a record that cross as values cross as an array of them beside its bytes; a value that is not one reads back as no record's fields.
    [TestMethod]
    public void ARecordsFieldsThatCrossAsValues_CrossTheChannelInOrder_AndAValueThatIsNotOneReadsBackAsNone()
    {
        var crossed = Echoed(ExternalValues.FieldsToWire([7, "quack"], [9], _ => 0));

        CollectionAssert.AreEqual(new object?[] { 7, "quack" }, ExternalValues.FieldsFromWire(crossed, _ => new object()));
        CollectionAssert.AreEqual(new byte[] { 9 }, crossed.Bytes);
        Assert.IsNull(ExternalValues.FieldsFromWire(ExternalValues.ToWire(7, _ => 0), _ => new object()), "a number holds no record's fields");
    }

    // a value with no bytes, and a field that crosses as values, write neither property: what crosses for them is what crossed before there were bytes.
    [TestMethod]
    public void AValueWithNoBytes_AndAFieldThatCrossesAsValues_WriteNeitherProperty()
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web); // as the channel writes a call
        var value = ExternalValues.ToWire(new object?[] { 7 }, _ => 0);
        var field = new NativeField { Offset = 4, Slot = NativeSlot.Int32 };

        Assert.DoesNotContain("\"bytes\"", JsonSerializer.Serialize(value, json));
        Assert.DoesNotContain("\"asBytes\"", JsonSerializer.Serialize(field, json));
        Assert.Contains("\"bytes\"", JsonSerializer.Serialize(value with { Bytes = [1] }, json), "premise: the property's name");
        Assert.Contains("\"asBytes\"", JsonSerializer.Serialize(field with { AsBytes = true }, json), "premise: the property's name");
    }

    [TestMethod]
    public void ATypedArrayOfTwoDimensions_CrossesTheChannel_WithItsBounds_AndWhereEachElementIs()
    {
        var numbers = Array.CreateInstance(typeof(double), [3, 2], [-1, 1]);
        for (var row = -1; row <= 1; row++)
        {
            numbers.SetValue(row + 0.1, row, 1);
            numbers.SetValue(row / 3.0, row, 2);
        }

        AssertCrossed(numbers, AcrossTheChannel(numbers), "the numbers");
    }

    [TestMethod]
    public void AnArrayOfThreeDimensions_CrossesTheChannel_WithItsBounds_AndWhereEachElementIs()
    {
        var cube = Array.CreateInstance(typeof(object), [2, 3, 2], [1, 0, 5]);
        var next = 0;
        for (var first = 1; first <= 2; first++)
        {
            for (var second = 0; second <= 2; second++)
            {
                for (var third = 5; third <= 6; third++)
                {
                    cube.SetValue(next % 3 == 0 ? $"#{next}" : (object)(next * 1.5), first, second, third);
                    next++;
                }
            }
        }

        AssertCrossed(cube, AcrossTheChannel(cube), "the cube");
    }

    [TestMethod]
    public void AnArrayHoldingANumberThatIsNotFinite_CrossesTheChannel_AsTheSameValues()
    {
        object?[] values = [1.5, double.NaN, double.PositiveInfinity, double.NegativeInfinity, float.NaN, float.PositiveInfinity, (byte)3];
        AssertCrossed(values, AcrossTheChannel(values), "the numbers");
    }

    [TestMethod]
    public void AnArrayHoldingAnObject_CrossesTheChannel_WithTheObjectAsItsHandle()
    {
        var held = new object();
        var other = new object();
        object?[] values = [1.5, held, "duck", null];

        var back = Assert.IsInstanceOfType<object?[]>(AcrossTheChannel(
            values, handleOf: value => ReferenceEquals(value, held) ? 42 : -1, objectOf: handle => handle == 42 ? other : new object()));

        Assert.AreSame(other, back[1]);
        AssertCrossed(new object?[] { 1.5, "duck", null }, new[] { back[0], back[2], back[3] }, "the values");
    }

    [TestMethod]
    public void AnArrayHoldingAnArrayOrAnArgumentLeftOut_CrossesTheChannel_WithIt()
    {
        object?[] values = [1.5, new int[] { 1, 2, 3 }, Missing.Value, "duck"];
        AssertCrossed(values, AcrossTheChannel(values), "the values");
    }

    [TestMethod]
    public void AFontOfTheSessions_CrossesWithItsValues()
    {
        var host = NSubstitute.Substitute.For<RDCore.External.Automation.ISessionObjectHost>();
        var font = new RDCore.External.Automation.SessionFont("Arial", IsNamed: true, 12.75m, 700, 2, Italic: true, Underline: false, Strikethrough: true);

        var wire = ExternalValues.ToWire(new RDCore.External.Automation.SessionObjectReference("7", host) { Font = font }, _ => 0);
        var back = ExternalValues.FromWire(wire, _ => new object(), name => new RDCore.External.Automation.SessionObjectReference(name, host));

        var reference = Assert.IsInstanceOfType<RDCore.External.Automation.SessionObjectReference>(back);
        Assert.AreEqual("7", reference.SessionObject);
        Assert.AreEqual(font, reference.Font);
    }

    // each message type of the protocol made with no arguments, and each of its value properties that cannot be null.
    private static (Type Message, PropertyInfo Property)[] ValuePropertiesOfMessages()
    {
        var nullability = new NullabilityInfoContext();
        return
        [
            .. typeof(ExternalValue).Assembly.GetTypes()
                .Where(type => type.Namespace == typeof(ExternalValue).Namespace && type.IsClass && !type.IsAbstract
                    && type.GetConstructor(Type.EmptyTypes) is not null)
                .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance), (type, property) => (type, property))
                .Where(pair => pair.property.PropertyType == typeof(ExternalValue) && pair.property.CanWrite
                    && nullability.Create(pair.property).WriteState == NullabilityState.NotNull),
        ];
    }

    [TestMethod]
    public void EveryMessageMadeWithoutItsValue_HoldsTheOneSharedEmptyValue_AsEmptyCrossesAsIt()
    {
        var properties = ValuePropertiesOfMessages();
        Assert.IsTrue(properties.Any(pair => pair.Message == typeof(NativeCallResult) && pair.Property.Name == nameof(NativeCallResult.Returned)),
            "premise: the answer to a native call is among the messages");

        foreach (var (message, property) in properties)
        {
            Assert.AreSame(ExternalValue.Empty, property.GetValue(Activator.CreateInstance(message)), $"{message.Name}.{property.Name}");
        }

        Assert.AreSame(ExternalValue.Empty, ExternalValues.ToWire(null, _ => 0));
        Assert.AreEqual(new ExternalValue(), ExternalValue.Empty);

        // nothing in the shared value can be written into: each of its members is null, a number or a string.
        foreach (var member in typeof(ExternalValue).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var held = member.GetValue(ExternalValue.Empty);
            Assert.IsTrue(held is null or string || member.PropertyType.IsValueType, $"ExternalValue.Empty.{member.Name} holds a {held?.GetType().Name}");
        }
    }

    // both ends of a channel in the test's own process read each message: the answering end the call, the calling end the answer. Each value read is one of
    // its own, and the shared empty value, which every value property starts as before its JSON is read, is never written through.
    [TestMethod]
    public void AMessageReadFromTheChannel_HoldsAValueOfItsOwn_AndTheSharedEmptyValueStaysEmpty()
    {
        var properties = ValuePropertiesOfMessages();
        var name = $"RDCore.Tests.{Guid.NewGuid():N}";
        var accepting = CallChannel.ListenAsync(name);
        using var calling = CallChannel.Connect(name, TimeSpan.FromSeconds(30));
        // the listening end completes on a thread of its own once both pipes are connected, and never needs this one.
#pragma warning disable VSTHRD002
        using var answering = accepting.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        foreach (var message in properties.Select(pair => pair.Message).Distinct())
        {
            _ = Generic(nameof(Echo), message).Invoke(null, [answering, message.FullName]);
        }

        answering.Start();
        calling.Start();

        foreach (var (message, property) in properties)
        {
            var sent = Activator.CreateInstance(message)!;
            property.SetValue(sent, ExternalValues.ToWire("quack", _ => 0));
            var back = (ExternalValue)property.GetValue(Generic(nameof(Call), message).Invoke(null, [calling, message.FullName, sent]))!;

            Assert.AreNotSame(ExternalValue.Empty, back, $"{message.Name}.{property.Name}");
            Assert.AreEqual("quack", back.Text, $"{message.Name}.{property.Name}");
        }

        Assert.AreEqual(new ExternalValue(), ExternalValue.Empty);
    }

    private static MethodInfo Generic(string name, Type message)
        => typeof(ExternalValuesTests).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(message);

    private static void Echo<T>(CallChannel channel, string method) => channel.Handle<T, T>(method, message => message);

    private static T Call<T>(CallChannel channel, string method, T message) => channel.Call<T, T>(method, message);
}
