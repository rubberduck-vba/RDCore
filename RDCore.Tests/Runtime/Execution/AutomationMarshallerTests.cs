using RDCore.External.Automation;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using System.Runtime.InteropServices;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// The values of the language as an automation server is given them.
/// </summary>
[TestClass]
public sealed class AutomationMarshallerTests
{
    // a server's event can declare a parameter of a class of a library that is not referenced: the object it holds is one to the server all the same, as the
    // object the server passed there was one to the program.
    [TestMethod]
    public void AnObjectDeclaredOfAClassNobodyHas_IsGivenToTheServerAsTheObjectItIs()
    {
        var handle = new object();
        var passed = AutomationMarshaller.FromAutomation(handle, new VBUnresolvedType("Other.Thing"), RegionalSettings.Default, (_, _) => new VBObjectValue(new VBRuntimeObjectId()));
        var held = new VBUnresolvedType("Other.Thing").CreateValue(new ValueBindingHandle(passed.RuntimeValue));

        Assert.AreSame(handle, AutomationMarshaller.ToAutomation(held, identity => identity == ((VBObjectValue)passed).Value ? handle : null));
    }

    // a server that leaves Nothing in a String it was given leaves no text there, and not the name of what stands for Nothing.
    [TestMethod]
    public void NothingGivenBackForAString_IsAnEmptyString()
    {
#pragma warning disable CA1416
        var value = AutomationMarshaller.FromAutomation(new DispatchWrapper(null), VBStringType.TypeInfo, RegionalSettings.Default, (_, _) => VBObjectValue.Nothing);
#pragma warning restore CA1416

        Assert.AreEqual(string.Empty, Assert.IsInstanceOfType<VBStringValue>(value).Value);
    }

    private static VBTypedValue Taken(object? value, VBType declared, RegionalSettings? regional = null)
        => AutomationMarshaller.FromAutomation(value, declared, regional ?? RegionalSettings.Default, (_, _) => VBObjectValue.Nothing);

    // MS-VBAL §5.5.1.2.2, §5.5.1.2.3, §5.5.1.2.4 and §5.5.1.2.6: what a server answers of another type than the declared one, as a Let makes it.
    [TestMethod]
    public void AValueOfAnotherType_IsLetCoercedToTheDeclaredOne()
    {
        (object? Sent, VBType Declared, object Expected)[] rows =
        [
            (true, VBLongType.TypeInfo, -1),
            (true, VBByteType.TypeInfo, (byte)255),
            (true, VBLongPtrType_x64.TypeInfo, -1L),
            (true, VBLongPtrType_x86.TypeInfo, -1L),
            (2.5, VBLongType.TypeInfo, 2),
            ("$1,000", VBDoubleType.TypeInfo, 1000d),
            ("2", VBBooleanType.TypeInfo, true),
            (new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), VBLongType.TypeInfo, 36526),
            (36526, VBDateType.TypeInfo, 36526d),
            (0.1f, VBStringType.TypeInfo, "0.1"),
            (new byte[] { 65, 0 }, VBStringType.TypeInfo, "A"),
            // the integers automation has and the language has not.
            ((sbyte)-5, VBLongType.TypeInfo, -5),
            ((ushort)65535, VBLongType.TypeInfo, 65535),
            (4000000000u, VBDoubleType.TypeInfo, 4000000000d),
            (5ul, VBLongType.TypeInfo, 5),
            // where the server said nothing.
            (null, VBLongType.TypeInfo, 0),
            (DBNull.Value, VBLongType.TypeInfo, 0),
            (DBNull.Value, VBStringType.TypeInfo, string.Empty),
            (null, VBDateType.TypeInfo, 0d),
        ];

        foreach (var (sent, declared, expected) in rows)
        {
            object? taken = Taken(sent, declared) switch
            {
                VBByteValue number => number.Value,
                VBLongValue number => number.Value,
                VBLongPtrValue number => number.Value,
                VBDoubleValue number => number.Value,
                VBBooleanValue boolean => (bool)boolean.Value,
                VBDateValue date => date.SerialValue,
                VBStringValue text => text.Value,
                var other => other,
            };
            Assert.AreEqual(expected, taken, $"{sent} ({sent?.GetType().Name}) as {declared.Name}");
        }
    }

    [TestMethod]
    public void ANumberAndItsText_AreReadAndWritten_InTheRegionalSettingsOfTheSession()
    {
        var comma = RegionalSettings.Default with { DecimalSymbol = ",", DigitGroupingSymbol = "." };

        Assert.AreEqual("1,5", ((VBStringValue)Taken(1.5, VBStringType.TypeInfo, comma)).Value);
        Assert.AreEqual(1.5, ((VBDoubleValue)Taken("1,5", VBDoubleType.TypeInfo, comma)).Value);
    }

    [TestMethod]
    public void AValueTheDeclaredTypeCannotHold_IsATypeMismatchOrAnOverflow()
    {
        const int TypeMismatch = unchecked((int)0x80020005);
        const int Overflow = unchecked((int)0x8002000A);
        (object Sent, VBType Declared, int Error)[] rows =
        [
            ("x", VBLongType.TypeInfo, TypeMismatch),
            ("NaN", VBDoubleType.TypeInfo, TypeMismatch),
            (" True ", VBBooleanType.TypeInfo, TypeMismatch),
            (new object(), VBStringType.TypeInfo, TypeMismatch),
            (new ErrorWrapper(unchecked((int)0x800A07D7)), VBStringType.TypeInfo, TypeMismatch),
            (new[] { 1 }, VBLongType.TypeInfo, TypeMismatch),
            (70000, VBIntegerType.TypeInfo, Overflow),
            (1E+39, VBSingleType.TypeInfo, Overflow),
            (3000000000u, VBLongType.TypeInfo, Overflow),
            // a Variant's number that no Date holds, as a server's answer is (VariantNumberPastTheDatesTests).
            (2958466d, VBDateType.TypeInfo, TypeMismatch),
        ];

        foreach (var (sent, declared, error) in rows)
        {
            var failure = Assert.ThrowsExactly<AutomationException>(() => Taken(sent, declared), $"{sent} as {declared.Name}");
            Assert.AreEqual(error, failure.HResult, $"{sent} as {declared.Name}");
        }
    }

    // .NET lays out two dimensions the last subscript varying fastest, the language the first.
    [TestMethod]
    [DataRow(typeof(int))]
    [DataRow(typeof(string))]
    [DataRow(typeof(decimal))]
    public void AnArrayOfTwoDimensions_KeepsItsElementType_AndEachElementWhereItWas(Type elementType)
    {
        var array = Array.CreateInstance(elementType, [2, 3], [1, 0]);
        for (var row = 1; row <= 2; row++)
        {
            for (var column = 0; column <= 2; column++)
            {
                array.SetValue(Convert.ChangeType((row * 10) + column, elementType, System.Globalization.CultureInfo.InvariantCulture), row, column);
            }
        }

        var held = Assert.IsInstanceOfType<VBVariantValue>(AutomationMarshaller.FromAutomation(array, VBVariantType.TypeInfo, RegionalSettings.Default, (_, _) => VBObjectValue.Nothing));
        var value = Assert.IsInstanceOfType<VBArrayValue>(held.TypedValue);

        VBType expected = elementType == typeof(int) ? VBLongType.TypeInfo : elementType == typeof(string) ? VBStringType.TypeInfo : VBDecimalType.TypeInfo;
        Assert.AreEqual(expected, value.ItemType);
        for (var row = 1; row <= 2; row++)
        {
            for (var column = 0; column <= 2; column++)
            {
                Assert.AreEqual($"{(row * 10) + column}", $"{value[row, column]!.RuntimeValue.BoxedValue}", $"({row}, {column})");
            }
        }
    }

    // and Nothing left there is Nothing to the server, whatever the platform.
    [TestMethod]
    public void NothingDeclaredOfAClassNobodyHas_IsGivenToTheServerAsNothing()
    {
        var held = new VBUnresolvedType("Other.Thing").CreateValue(new ValueBindingHandle(VBObjectValue.Nothing.RuntimeValue));

#pragma warning disable CA1416
        Assert.IsNull(Assert.IsInstanceOfType<DispatchWrapper>(AutomationMarshaller.ToAutomation(held, _ => null)).WrappedObject);
#pragma warning restore CA1416
    }
}
