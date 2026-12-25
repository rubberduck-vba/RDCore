using RDCore.SDK.Model.Types;
using System.Collections.Immutable;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Execution.Memory;

/// <summary>
/// The <c>SAFEARRAY</c> a dynamic array, and a <c>Variant</c> holding an array, is a pointer to in the session's memory, as <strong>MS-VBA</strong> lays one
/// out (observed in Excel): how many dimensions, its features, how wide an element is, how many locks it has, the address of its
/// elements, then each dimension's count and lower bound - the last dimension first.
/// </summary>
/// <remarks>
/// <para>
/// A descriptor is made for what holds the array (a variable in address mode, a field of a record, an element, a <c>Variant</c>) the first time its
/// address is asked for or, in address mode, the first time the pointer to it is written to native memory. A dynamic
/// array's is the same for as long as it holds an array, <c>ReDim</c> or not (A06), and is freed when it holds none, after an <c>Erase</c>; a
/// <c>Variant</c>'s is the array's, and another array assigned to it has another (B11).
/// </para>
/// <para>
/// Its bytes are what the array is as they are read: the address of the elements is the block they are laid out in (<see cref="ArrayBlock"/>), its locks
/// the <c>For Each</c> statements and the calls that lock it (A07).
/// </para>
/// </remarks>
internal sealed class ArrayDescriptor(MemoryAddress start, MemoryAddress holder, int rank, VBArrayValue array)
{
    /// <summary>Where the descriptor begins: what the pointer a dynamic array is, is.</summary>
    public MemoryAddress Start { get; } = start;

    /// <summary>
    /// What holds the array: each address whose bytes are the pointer to the descriptor - the one it was made for, and any other given it (B12).
    /// </summary>
    public HashSet<MemoryAddress> Holders { get; } = [holder];

    /// <summary>How many dimensions the descriptor has room for.</summary>
    public int Rank { get; } = rank;

    /// <summary>The array the descriptor was made for, which a <c>Variant</c>'s is the descriptor of for as long as it holds it.</summary>
    public VBArrayValue Array { get; set; } = array;

    /// <summary>
    /// The descriptor's bytes for <paramref name="array"/>.
    /// </summary>
    /// <param name="array">The array.</param>
    /// <param name="elements">The address of its elements.</param>
    /// <param name="locks">How many times it is locked.</param>
    /// <param name="pointerWidth">The session's pointer width.</param>
    /// <param name="forNativeCode">
    /// Whether native code reads the descriptor. An array of objects then doesn't say that it has an interface identifier (<c>FADF_HAVEIID</c>): the flag
    /// means the 16 bytes before the descriptor are one, and nothing is written there.
    /// </param>
    public byte[] Image(VBArrayValue array, long elements, int locks, int pointerWidth, bool forNativeCode)
    {
        // room for the header and the bounds of Rank dimensions.
        var image = new byte[SafeArrayLayout.SizeFor(Rank, pointerWidth)];

        // a 4-byte pointer holds the low 32 bits of the elements' address.
        var data = pointerWidth == sizeof(int) ? unchecked((uint)elements) : elements;

        var features = Features(array.ItemType);
        if (forNativeCode)
        {
            features &= ~SafeArrayLayout.FadfHaveIid;
        }

        // the last dimension first (A02).
        var bounds = array.Dimensions.Reverse().Select(bound => (Count: bound.Length, bound.LowerBound)).ToImmutableArray();
        SafeArrayLayout.Write(image, pointerWidth, new SafeArrayHeader(
            (short)array.Rank, features, ElementWidth(array, pointerWidth), locks, new MemoryAddress(data), bounds));
        return image;
    }

    /// <summary>
    /// The dimensions <paramref name="image"/> says <paramref name="array"/> has, when they are the only bytes of it that a <c>POKE</c> changed and they do
    /// not make the array more elements than it was made with (A11, A12): a lower bound moves the elements to other subscripts, a count makes the array
    /// shorter, or gives it back elements that a smaller count took from it.
    /// </summary>
    /// <param name="array">The array.</param>
    /// <param name="elements">How many elements there are where the array's are (<see cref="ArrayBlock.Elements"/>).</param>
    /// <param name="image">The descriptor's bytes, changed.</param>
    /// <param name="was">The descriptor's bytes for <paramref name="array"/>.</param>
    /// <param name="pointerWidth">The session's pointer width.</param>
    /// <returns><see langword="null"/> when the change is to anything else, or makes the array more elements than there are, which would be memory it is
    /// not.</returns>
    public System.Collections.Immutable.ImmutableArray<VBArrayValue.VBArrayDimension>? Reshaped(
        VBArrayValue array, int elements, byte[] image, byte[] was, int pointerWidth)
    {
        var bounds = SafeArrayLayout.BoundsOffset(pointerWidth);
        if (!image.AsSpan(0, bounds).SequenceEqual(was.AsSpan(0, bounds)) || array.Rank != Rank || !SafeArrayLayout.TryRead(image, pointerWidth, out var header))
        {
            return null;
        }

        var dimensions = new VBArrayValue.VBArrayDimension[Rank];
        var count = 1L;
        for (var dimension = 0; dimension < Rank; dimension++)
        {
            var (length, lower) = header.Bounds[dimension];
            if (length < 1)
            {
                return null;
            }

            // an upper bound that is not a Long, which would wrap to one below the lower bound.
            if ((long)lower + length - 1 > int.MaxValue)
            {
                return null;
            }

            // at each dimension: the product of counts that native code wrote over could pass what a long holds, and be a small number again.
            count *= length;
            if (count > elements)
            {
                return null;
            }

            dimensions[Rank - 1 - dimension] = new VBArrayValue.VBArrayDimension(lower, lower + length - 1);
        }

        return [.. dimensions];
    }

    // what MS-VBA says of the elements (FADF_*, B01-B10): a String's are BSTRs, a Variant's VARIANTs, an object's interfaces - IUnknown's or IDispatch's -
    // and every one but a record's says its VarType.
    private static short Features(VBType itemType) => itemType switch
    {
        VBUserDefinedType => 0,
        // the order matters: a fixed-length String is a VBStringType, and is its characters.
        VBFixedStringType => SafeArrayLayout.FadfHaveVarType,
        VBStringType => SafeArrayLayout.FadfHaveVarType | SafeArrayLayout.FadfBstr,
        VBVariantType => SafeArrayLayout.FadfHaveVarType | SafeArrayLayout.FadfVariant,
        VBClassType { Symbol.Name: "IUnknown" } => SafeArrayLayout.FadfUnknown | SafeArrayLayout.FadfHaveIid,
        VBObjectType or VBClassType => SafeArrayLayout.FadfDispatch | SafeArrayLayout.FadfHaveIid,
        _ => SafeArrayLayout.FadfHaveVarType,
    };

    // how wide an element is: a record's as the elements' own layout says (ArrayBlock).
    private static int ElementWidth(VBArrayValue array, int pointerWidth)
        => array.ItemType is VBUserDefinedType && array.ElementAt(0) is VBUserDefinedTypeValue record
            ? VBUserDefinedTypeLayout.Of(record, pointerWidth).Size
            : Math.Max(1, VBUserDefinedTypeLayout.WidthOf(array.ItemType, pointerWidth));
}
