using RDCore.External.Windows.Native;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RDCore.Tests.External;

/// <summary>
/// What a <c>Declare</c>d function leaves in a <c>Variant</c>, read back as the neutral value it is.
/// </summary>
[TestClass]
[SupportedOSPlatform("windows")]
public sealed class WindowsNativePlatformTests
{
    private const short CurrencyKind = 6;
    private const short ArrayFlag = 0x2000;
    private const short ByReference = 0x4000;

    [DllImport("oleaut32.dll")]
    private static extern IntPtr SafeArrayCreateVector(ushort kind, int lowerBound, uint count);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayPutElement(IntPtr array, in int index, in long element);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayDestroy(IntPtr array);

    [DllImport("oleaut32.dll", EntryPoint = "SafeArrayPutElement")]
    private static extern int SafeArrayPutObject(IntPtr array, in int index, IntPtr element);

    // CS0618: a Currency is a CurrencyWrapper, as the automation servers' values have one.
#pragma warning disable CS0618
    private static void AssertCurrency(decimal expected, object? value)
        => Assert.AreEqual(expected, Assert.IsInstanceOfType<CurrencyWrapper>(value).WrappedObject);

    private static object? RoundTrip(object value)
    {
        var platform = new WindowsNativePlatform();
        var variant = Marshal.AllocCoTaskMem(platform.VariantSize);
        try
        {
            platform.WriteVariant(value, variant);
            var read = platform.ReadVariant(variant);
            platform.ClearVariant(variant);
            return read;
        }
        finally
        {
            Marshal.FreeCoTaskMem(variant);
        }
    }

    // a VARIANT of a kind whose value is one pointer.
    private static object? ReadPointerOf(short kind, IntPtr pointer)
    {
        var platform = new WindowsNativePlatform();
        var variant = Marshal.AllocCoTaskMem(platform.VariantSize);
        try
        {
            Marshal.Copy(new byte[platform.VariantSize], 0, variant, platform.VariantSize);
            Marshal.WriteInt16(variant, kind);
            Marshal.WriteIntPtr(variant, 8, pointer);
            return platform.ReadVariant(variant);
        }
        finally
        {
            Marshal.FreeCoTaskMem(variant);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void ACurrencyIsACurrency_AndADecimalOfTheSameNumberADecimal_AloneAndInAnArrayOfVariants()
    {
        AssertCurrency(12.5m, RoundTrip(new CurrencyWrapper(12.5m)));
        Assert.AreEqual(12.5m, RoundTrip(12.5m));

        var array = Assert.IsInstanceOfType<object?[]>(RoundTrip(new object[] { 12.5m, new CurrencyWrapper(12.5m) }));
        Assert.AreEqual(12.5m, array[0]);
        AssertCurrency(12.5m, array[1]);
    }
#pragma warning restore CS0618

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void ACurrencyGivenByReference_IsACurrency()
    {
        var target = Marshal.AllocCoTaskMem(sizeof(long));
        try
        {
            Marshal.WriteInt64(target, -125000);
            AssertCurrency(-12.5m, ReadPointerOf(ByReference | CurrencyKind, target));
        }
        finally
        {
            Marshal.FreeCoTaskMem(target);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void AnArrayOfCurrency_IsAnArrayOfCurrencies_WithItsBounds()
    {
        var native = SafeArrayCreateVector((ushort)CurrencyKind, 1, 2);
        try
        {
            Assert.AreEqual(0, SafeArrayPutElement(native, 1, 125000));
            Assert.AreEqual(0, SafeArrayPutElement(native, 2, 1));

            var array = Assert.IsInstanceOfType<Array>(ReadPointerOf(ArrayFlag | CurrencyKind, native));
#pragma warning disable CS0618
            Assert.AreEqual(typeof(CurrencyWrapper), array.GetType().GetElementType());
#pragma warning restore CS0618
            Assert.AreEqual((1, 2), (array.GetLowerBound(0), array.GetUpperBound(0)));
            AssertCurrency(12.5m, array.GetValue(1));
            AssertCurrency(0.0001m, array.GetValue(2));
        }
        finally
        {
            _ = SafeArrayDestroy(native);
        }
    }

    // VT_DISPATCH and VT_UNKNOWN: each element is the object, and one that was never set is Nothing.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [DataRow((ushort)9)]
    [DataRow((ushort)13)]
    public void AnArrayOfObjects_IsAnArrayOfObjects_WhoseUnsetElementIsNothing(ushort kind)
    {
        var held = new System.Text.StringBuilder("held");
        var pointer = Marshal.GetIUnknownForObject(held);
        var native = SafeArrayCreateVector(kind, 0, 2);
        try
        {
            Assert.AreEqual(0, SafeArrayPutObject(native, 1, pointer));

            var array = Assert.IsInstanceOfType<UnknownWrapper[]>(ReadPointerOf((short)(ArrayFlag | (short)kind), native));
            Assert.HasCount(2, array);
            Assert.IsNull(array[0].WrappedObject);
            Assert.AreSame(held, array[1].WrappedObject);
        }
        finally
        {
            _ = SafeArrayDestroy(native);
            _ = Marshal.Release(pointer);
        }
    }
}
