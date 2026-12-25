using RDCore.External.Automation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RDCore.External.Windows.Automation;

// An argument a server passes by reference (VT_BYREF): a VARIANT that holds the address of a location of the server's, which holds a value of the type the
// VARIANT says.
//
// Who owns what:
// - The location is the server's. It is written in, never allocated, freed or kept.
// - What the location holds is the server's too, before and after. A write lets go of what was there, once, as the server would have: SysFreeString for a text,
//   Release for an interface pointer, VariantClear for a VARIANT. What it puts there is the server's to let go of from then on: a BSTR made for it, a reference
//   counted for it, a VARIANT whose content is its own.
// - The new value is made first, in a VARIANT of this side's, and moved. One that cannot be made leaves the location as it was, and what was made and not moved
//   is let go of here.
// - An argument that has no location - passed by value, or by a null address - is not written: there is nowhere the server would look.
[SupportedOSPlatform("windows")]
internal static class ByReferenceArgument
{
    private const ushort SmallInt = 2;
    private const ushort Int = 3;
    private const ushort Real4 = 4;
    private const ushort Real8 = 5;
    private const ushort Currency = 6;
    private const ushort Date = 7;
    private const ushort Bstr = 8;
    private const ushort Dispatch = 9;
    private const ushort Error = 10;
    private const ushort Bool = 11;
    private const ushort Variant = 12;
    private const ushort Unknown = 13;
    private const ushort DecimalNumber = 14;
    private const ushort SignedByte = 16;
    private const ushort UnsignedByte = 17;
    private const ushort UnsignedSmallInt = 18;
    private const ushort UnsignedInt = 19;
    private const ushort BigInt = 20;
    private const ushort UnsignedBigInt = 21;
    private const ushort MachineInt = 22;
    private const ushort UnsignedMachineInt = 23;
    private const ushort ArrayFlag = 0x2000;
    private const ushort ByReference = 0x4000;

    private const int TypeMismatch = unchecked((int)0x80020005);

    private static readonly Guid DispatchInterface = new("00020400-0000-0000-C000-000000000046");
    private static readonly Guid UnknownInterface = new("00000000-0000-0000-C000-000000000046");

    // whether an argument is passed by reference and gives no location: there is nothing to read or to write.
    public static bool HasNoLocation(IntPtr argument)
        => ((ushort)Marshal.ReadInt16(argument) & ByReference) != 0 && LocationOf(argument) == IntPtr.Zero;

    /// <summary>
    /// Puts <paramref name="value"/> where the server will look for what is left in <paramref name="argument"/>, as the type the location has.
    /// </summary>
    /// <param name="value">The value, as <see cref="IAutomationServer"/> has them.</param>
    /// <param name="argument">The VARIANT the server passed. An array's location is left as it is.</param>
    /// <param name="freeText">What lets go of the text the location held: SysFreeString unless given.</param>
    /// <exception cref="AutomationException">The location cannot hold the value, or is of a type that is not known: it is as it was.</exception>
    public static void Write(object? value, IntPtr argument, Action<IntPtr>? freeText = null)
    {
        var passed = (ushort)Marshal.ReadInt16(argument);
        if ((passed & ByReference) == 0 || HasNoLocation(argument))
        {
            return;
        }

        var location = LocationOf(argument);
        var kind = (ushort)(passed & ~ByReference);
        switch (kind)
        {
            case Variant:
                NativeVariant.Replace(value, location);
                break;

            case Dispatch:
                NativeVariant.ReplaceObject(value, location, DispatchInterface);
                break;

            case Unknown:
                NativeVariant.ReplaceObject(value, location, UnknownInterface);
                break;

            case Bstr:
                ReplaceText(value, location, freeText);
                break;

            case var array when (array & ArrayFlag) != 0:
                break;

            default:
                ReplaceNumber(value, location, kind);
                break;
        }
    }

    private static IntPtr LocationOf(IntPtr argument) => Marshal.ReadIntPtr(argument, NativeVariant.ValueOffset);

    private static void ReplaceText(object? value, IntPtr location, Action<IntPtr>? freeText)
    {
        var made = NativeVariant.Allocate(1);
        try
        {
            NativeVariant.Write(value, made);
            NativeVariant.ChangeType(made, Bstr);

            var replaced = Marshal.ReadIntPtr(location);
            Marshal.WriteIntPtr(location, Marshal.ReadIntPtr(made, NativeVariant.ValueOffset));
            Marshal.WriteIntPtr(made, NativeVariant.ValueOffset, IntPtr.Zero);
            (freeText ?? Marshal.FreeBSTR)(replaced);
        }
        finally
        {
            NativeVariant.Clear(made);
            Marshal.FreeCoTaskMem(made);
        }
    }

    // a value that is all in the location: nothing is let go of.
    private static void ReplaceNumber(object? value, IntPtr location, ushort kind)
    {
        // the type the value is made, and how many bytes of it the location has. The language has no unsigned number but Byte: an unsigned location is given the
        // bits of the signed number its library's parameter is declared as.
        var (type, size) = kind switch
        {
            SignedByte or UnsignedByte => (UnsignedByte, sizeof(byte)),
            SmallInt or UnsignedSmallInt => (SmallInt, sizeof(short)),
            Bool => (Bool, sizeof(short)),
            Int or UnsignedInt or MachineInt or UnsignedMachineInt => (Int, sizeof(int)),
            Error => (Error, sizeof(int)),
            BigInt or UnsignedBigInt => (BigInt, sizeof(long)),
            Real4 => (Real4, sizeof(float)),
            Real8 or Currency or Date => (kind, sizeof(long)),
            DecimalNumber => (DecimalNumber, sizeof(decimal)),
            _ => throw new AutomationException(TypeMismatch, $"An argument of the type 0x{kind:X4} cannot be written."),
        };

        var made = NativeVariant.Allocate(1);
        try
        {
            NativeVariant.Write(value, made);
            NativeVariant.ChangeType(made, type);

            var from = made + NativeVariant.ValueOffset;
            if (type == DecimalNumber)
            {
                // a DECIMAL is all of its VARIANT, whose type is in the two bytes that a DECIMAL reserves.
                Marshal.WriteInt16(made, 0);
                from = made;
            }

            for (var offset = 0; offset < size; offset++)
            {
                Marshal.WriteByte(location, offset, Marshal.ReadByte(from, offset));
            }
        }
        finally
        {
            NativeVariant.Clear(made);
            Marshal.FreeCoTaskMem(made);
        }
    }
}
