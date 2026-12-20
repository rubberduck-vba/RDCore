using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Shared;
using System.Runtime.InteropServices;

namespace RDCore.Runtime.Execution.Memory;

// the addresses of the process's own memory that a session in address mode gives (design: native addresses, part 2): what the session keeps as bytes on
// the pinned object heap, laid out as MS-VBA lays them out, is the memory native code reads and writes there.
internal sealed partial class SessionStorage
{
    /// <summary>
    /// Whether the session gives addresses of the process's own memory (address mode): <c>VarPtr</c> of what is held in a pinned block laid out as MS-VBA
    /// lays it out is the address of its bytes (<see cref="TryGetProcessAddress"/>). Set when the session's program is composed, before any of its values is
    /// made (<see cref="External.Native.SessionTrustedLibraries.GivesProcessAddresses"/>).
    /// </summary>
    public bool GivesProcessAddresses { get; set; }

    /// <summary>
    /// The address in the process's memory of the byte at <paramref name="address"/> of the session's: in an element of an array of a fixed-width type, or
    /// in a record whose fields are all held as bytes, at the offsets MS-VBA gives them, its record or array element pinned (<see cref="ValueBlock.IsPinned"/>).
    /// </summary>
    /// <returns><see langword="false"/> for anything else, whose address stays the session's: a <c>String</c>, a <c>Variant</c>, an object, a record
    /// with a field that is none of these bytes or laid out otherwise, or a block made before the session gave such addresses.</returns>
    public bool TryGetProcessAddress(MemoryAddress address, out long pointer)
    {
        pointer = 0;
        if (!allocator.TryFindBlock(address, out var found))
        {
            return false;
        }

        var within = (int)(address.Value - found.Address.Value);
        if (_arrayBlocks.TryGetValue(found.Address, out var elements))
        {
            if (!elements.TryGetArray(out var array) || array.Length == 0)
            {
                return false;
            }

            var (index, inElement) = (within / elements.ElementWidth, within % elements.ElementWidth);
            if (index >= array.Length)
            {
                return false;
            }

            var cell = array.CellAt(index);
            if (cell is BlockBytesCell bytes)
            {
                return RecordShape.WidthOf(bytes.Encoding) == elements.ElementWidth
                    && TryPointerInto(bytes.Block, bytes.Offset + inElement, elements.ElementWidth - inElement, out pointer);
            }

            return cell?.Value is VBRuntimeValue<VBRuntimeUserDefinedTypeValue> { StoredValue.UserDefinedType: var element }
                && TryPointerIntoRecord(element, inElement, out pointer);
        }

        return _handleByAddress.TryGetValue(found.Address, out var handle) && RecordOf(handle) is { } record
            && TryPointerIntoRecord(record, within, out pointer);
    }

    // the address of a byte of a record whose bytes are the record as MS-VBA lays it out.
    private bool TryPointerIntoRecord(VBUserDefinedTypeValue record, int within, out long pointer)
    {
        pointer = 0;
        return IsLaidOutAsMsVba(record.Shape, VBUserDefinedTypeLayout.Of(record, pointerSize))
            && TryPointerInto(record.Block, record.ByteOffset + within, record.Shape.ByteSize - within, out pointer);
    }

    // the address of the byte at an offset of a pinned block, with at least one byte of what it is in from there on.
    private static bool TryPointerInto(ValueBlock block, int offset, int left, out long pointer)
    {
        pointer = 0;
        if (!block.IsPinned || left <= 0 || offset < 0 || offset >= block.Bytes.Length)
        {
            return false;
        }

        pointer = (long)Marshal.UnsafeAddrOfPinnedArrayElement(block.Bytes, offset);
        return true;
    }

    // whether a record's bytes are all of it, each field where MS-VBA lays it out and the whole as wide: no field is held outside the bytes (a String, a
    // Variant, an object, an array), and every nested record is laid out so too.
    private bool IsLaidOutAsMsVba(RecordShape shape, VBUserDefinedTypeLayout layout)
    {
        if (shape.SlotCount != 0 || shape.ByteSize != layout.Size || shape.Fields.Length != layout.Fields.Count)
        {
            return false;
        }

        for (var index = 0; index < shape.Fields.Length; index++)
        {
            var (field, laidOut) = (shape.Fields[index], layout.Fields[index]);
            if (field.Offset != laidOut.Offset || field.Kind is RecordFieldKind.Reference
                || field.Nested is { } nested && laidOut.Symbol.ResolvedType is VBUserDefinedType nestedType
                    && !IsLaidOutAsMsVba(nested, VBUserDefinedTypeLayout.Of(nestedType, pointerSize)))
            {
                return false;
            }
        }

        return true;
    }
}
