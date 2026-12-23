using RDCore.External.Automation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RDCore.External.Windows.Automation;

// The VARIANTs of a call made through IDispatch::Invoke: what the server is given, and what it returns. The runtime's own converter
// (Marshal.GetObjectForNativeVariant) reads most of them as MS-VBA does, and is what is used for those. The ones it reads otherwise are read here: an
// Error (VT_ERROR), which it makes an Int32 that nothing tells from a Long, also as an element of an array of Variants; a Missing argument, which is a
// VT_ERROR of DISP_E_PARAMNOTFOUND; a null BSTR, which MS-VBA reads as ""; a reference to a VARIANT, which is the VARIANT it refers to; and a Currency
// (VT_CY), which it makes a decimal that nothing tells from a Decimal (VT_DECIMAL), also as an element of an array; and an array of objects (VT_DISPATCH or
// VT_UNKNOWN), which it makes one that nothing tells from an array of Variants.
[SupportedOSPlatform("windows")]
internal static class NativeVariant
{
    // the size of a VARIANT, and of the union of its value, which is where its value starts.
    public static readonly int Size = IntPtr.Size == 8 ? 24 : 16;
    public const int ValueOffset = 8;

    private const ushort Empty = 0;
    private const ushort Currency = 6;
    private const ushort Bstr = 8;
    private const ushort Dispatch = 9;
    private const ushort Error = 10;
    private const ushort Variant = 12;
    private const ushort Unknown = 13;
    private const ushort ArrayFlag = 0x2000;
    private const ushort ByReference = 0x4000;

    private const int ParameterNotFound = unchecked((int)0x80020004);
    private const int TypeMismatch = unchecked((int)0x80020005);

    // count VARIANTs, each VT_EMPTY.
    public static IntPtr Allocate(int count)
    {
        var block = Marshal.AllocCoTaskMem(Math.Max(1, count) * Size);
        for (var index = 0; index < count; index++)
        {
            Clear(block + (index * Size), owned: false);
        }

        return block;
    }

    // into a VARIANT that holds nothing.
    public static void Write(object? value, IntPtr location) => Marshal.GetNativeVariantForObject(value, location);

    /// <summary>
    /// Puts <paramref name="value"/> in a VARIANT that is the server's, and lets go of what it held.
    /// </summary>
    public static void Replace(object? value, IntPtr location)
    {
        // written before what the VARIANT holds is let go of: that may be all that holds the value.
        var written = Allocate(1);
        try
        {
            Write(value, written);
            Clear(location);
            for (var offset = 0; offset < Size; offset += sizeof(int))
            {
                Marshal.WriteInt32(location, offset, Marshal.ReadInt32(written, offset));
            }
        }
        finally
        {
            // what it holds is the location's now, or was never written.
            Marshal.FreeCoTaskMem(written);
        }
    }

    /// <summary>
    /// Puts the object <paramref name="value"/> is in a location that holds an interface pointer (VT_DISPATCH or VT_UNKNOWN by reference), and lets go of the one it
    /// held.
    /// </summary>
    /// <param name="value">The value to leave: an object, <c>Nothing</c> or <c>Empty</c>.</param>
    /// <param name="location">The location that holds the interface pointer.</param>
    /// <param name="identifier">The interface the location's pointer is to.</param>
    /// <exception cref="AutomationException">The value is not an object, or is one without the interface: the location is as it was.</exception>
    public static void ReplaceObject(object? value, IntPtr location, Guid identifier)
    {
        var written = Allocate(1);
        try
        {
            Write(value, written);
            var pointer = IntPtr.Zero;
            switch ((ushort)Marshal.ReadInt16(written))
            {
                case Empty:
                    break;

                case Dispatch or Unknown:
                    var unknown = Marshal.ReadIntPtr(written, ValueOffset);
                    if (unknown != IntPtr.Zero && Marshal.QueryInterface(unknown, in identifier, out pointer) is < 0 and var refused)
                    {
                        throw new AutomationException(refused, "The object does not have the interface the argument is passed as.");
                    }

                    break;

                default:
                    throw new AutomationException(TypeMismatch, "A value that is no object cannot be left in an argument that is one.");
            }

            var replaced = Marshal.ReadIntPtr(location);
            Marshal.WriteIntPtr(location, pointer);
            if (replaced != IntPtr.Zero)
            {
                _ = Marshal.Release(replaced);
            }
        }
        finally
        {
            Clear(written);
            Marshal.FreeCoTaskMem(written);
        }
    }

    /// <summary>
    /// Makes what a VARIANT of this side's holds a value of the type <paramref name="kind"/>, as Automation converts one, in English (United States).
    /// </summary>
    /// <param name="location">The VARIANT, which is converted in place.</param>
    /// <param name="kind">The VARENUM type to convert to.</param>
    /// <exception cref="AutomationException">It cannot be made one: the VARIANT is as it was.</exception>
    public static void ChangeType(IntPtr location, ushort kind)
    {
        // an object is not asked for its default member (VARIANT_NOVALUEPROP), and a Boolean's text is a word (VARIANT_ALPHABOOL).
        const ushort Flags = 0x01 | 0x02;
        const uint EnglishUnitedStates = 0x0409;

        if ((ushort)Marshal.ReadInt16(location) != kind && VariantChangeTypeEx(location, location, EnglishUnitedStates, Flags, kind) is < 0 and var refused)
        {
            throw new AutomationException(refused, "The value cannot be made one of the type the argument is passed as.");
        }
    }

    public static object? Read(IntPtr location)
    {
        var kind = (ushort)Marshal.ReadInt16(location);
        var data = DataOf(location, kind);
        switch (kind & ~ByReference)
        {
            case Error:
                var code = Marshal.ReadInt32(data);
                return code == ParameterNotFound ? Missing.Value : new ErrorWrapper(code);

            case Bstr:
                var text = Marshal.ReadIntPtr(data);
                return text == IntPtr.Zero ? string.Empty : Marshal.PtrToStringBSTR(text);

            case Dispatch or Unknown:
                var unknown = Marshal.ReadIntPtr(data);
                return unknown == IntPtr.Zero ? null : Marshal.GetObjectForIUnknown(unknown);

            default:
                return Convert(location, Read);
        }
    }

    /// <summary>
    /// Reads what a server left in a VARIANT it was given by reference. A reference to no object is <c>Nothing</c>, returned as an empty
    /// <see cref="DispatchWrapper"/>; anything else is as <see cref="Read"/> reads it.
    /// </summary>
    /// <param name="location">The VARIANT the server was given a reference to.</param>
    public static object? ReadBack(IntPtr location)
        => (ushort)Marshal.ReadInt16(location) is Dispatch or Unknown && Marshal.ReadIntPtr(location, ValueOffset) == IntPtr.Zero
            ? new DispatchWrapper(null)
            : Read(location);

    // what the runtime's converter makes of a VARIANT, but a Currency is a CurrencyWrapper, and an array of Currency or of objects one of the
    // wrappers that say so (IAutomationServer). A VARIANT that this one refers to, and each element of an array of them, is read by `read`.
    public static object? Convert(IntPtr location, Func<IntPtr, object?> read)
    {
        var kind = (ushort)Marshal.ReadInt16(location);
        var data = DataOf(location, kind);
        return kind switch
        {
            Currency or (ByReference | Currency) => CurrencyAt(data),
            ByReference | Variant => read(data),
            (ArrayFlag | Currency) or (ByReference | ArrayFlag | Currency) => ArrayOfCurrencyAt(data),
            (ArrayFlag | Variant) or (ByReference | ArrayFlag | Variant) => ArrayAt(data, Size, read, typeof(object)),
            (ArrayFlag | Dispatch) or (ByReference | ArrayFlag | Dispatch) or (ArrayFlag | Unknown) or (ByReference | ArrayFlag | Unknown)
                => ArrayAt(data, IntPtr.Size, ObjectAt, typeof(UnknownWrapper)),
            _ => Marshal.GetObjectForNativeVariant(location),
        };
    }

    private static IntPtr DataOf(IntPtr location, ushort kind)
        => (kind & ByReference) != 0 ? Marshal.ReadIntPtr(location, ValueOffset) : location + ValueOffset;

    // CS0618: a CurrencyWrapper is how the automation servers' values tell a Currency from a Decimal.
#pragma warning disable CS0618
    private static object CurrencyAt(IntPtr data) => new CurrencyWrapper(decimal.FromOACurrency(Marshal.ReadInt64(data)));

    private static Array? ArrayOfCurrencyAt(IntPtr data) => ArrayAt(data, sizeof(long), CurrencyAt, typeof(CurrencyWrapper));
#pragma warning restore CS0618

    // an element of an array of objects: no object is Nothing.
    private static object ObjectAt(IntPtr data)
    {
        var unknown = Marshal.ReadIntPtr(data);
        return new UnknownWrapper(unknown == IntPtr.Zero ? null : Marshal.GetObjectForIUnknown(unknown));
    }

    private static Array? ArrayAt(IntPtr data, int elementSize, Func<IntPtr, object?> read, Type elementType)
    {
        var array = Marshal.ReadIntPtr(data);
        return array == IntPtr.Zero ? null : ReadArray(array, elementSize, read, elementType);
    }

    // an array of elementType, each element read by `read`: its bounds are the SAFEARRAY's, and its elements are stored with the first subscript changing fastest.
    private static Array ReadArray(IntPtr safeArray, int elementSize, Func<IntPtr, object?> read, Type elementType)
    {
        var rank = (int)SafeArrayGetDim(safeArray);
        var lengths = new int[rank];
        var lowerBounds = new int[rank];
        for (var dimension = 0; dimension < rank; dimension++)
        {
            Check(SafeArrayGetLBound(safeArray, (uint)(dimension + 1), out var lower));
            Check(SafeArrayGetUBound(safeArray, (uint)(dimension + 1), out var upper));
            lowerBounds[dimension] = lower;
            lengths[dimension] = upper - lower + 1;
        }

        var result = Array.CreateInstance(elementType, lengths, lowerBounds);
        var count = lengths.Aggregate(1L, (total, length) => total * length);
        if (count == 0)
        {
            return result;
        }

        Check(SafeArrayAccessData(safeArray, out var data));
        try
        {
            var subscripts = (int[])lowerBounds.Clone();
            for (var index = 0L; index < count; index++)
            {
                result.SetValue(read(data + (int)(index * elementSize)), subscripts);
                for (var dimension = 0; dimension < rank; dimension++)
                {
                    if (++subscripts[dimension] < lowerBounds[dimension] + lengths[dimension])
                    {
                        break;
                    }

                    subscripts[dimension] = lowerBounds[dimension];
                }
            }
        }
        finally
        {
            _ = SafeArrayUnaccessData(safeArray);
        }

        return result;
    }

    // frees what the VARIANT holds (when it owns it), and makes it VT_EMPTY.
    public static void Clear(IntPtr location, bool owned = true)
    {
        if (owned)
        {
            _ = VariantClear(location);
        }

        Marshal.WriteInt16(location, 0, (short)Empty);
        for (var offset = 2; offset < Size; offset += 2)
        {
            Marshal.WriteInt16(location, offset, 0);
        }
    }

    private static void Check(int status)
    {
        if (status < 0)
        {
            Marshal.ThrowExceptionForHR(status);
        }
    }

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(IntPtr variant);

    [DllImport("oleaut32.dll")]
    private static extern int VariantChangeTypeEx(IntPtr destination, IntPtr source, uint locale, ushort flags, ushort kind);

    [DllImport("oleaut32.dll")]
    private static extern uint SafeArrayGetDim(IntPtr array);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetLBound(IntPtr array, uint dimension, out int bound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetUBound(IntPtr array, uint dimension, out int bound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayAccessData(IntPtr array, out IntPtr data);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayUnaccessData(IntPtr array);
}
