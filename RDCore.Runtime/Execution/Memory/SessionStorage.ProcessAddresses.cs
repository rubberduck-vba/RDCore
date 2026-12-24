using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Shared;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution.Memory;

// the addresses of the process's own memory that a session in address mode gives: what the session keeps as bytes on the pinned object heap, laid out as
// MS-VBA lays them out, is the memory native code reads and writes there.
internal sealed partial class SessionStorage
{
    /// <summary>
    /// Whether the session gives addresses of the process's own memory (address mode): <c>VarPtr</c> of what is held in a pinned block laid out as MS-VBA
    /// lays it out is the address of its bytes (<see cref="TryGetProcessAddress"/>). Set when the session's program is composed, before any of its values is
    /// made (<see cref="External.Native.SessionTrustedLibraries.GivesProcessAddresses"/>). From then on the session's blocks are in native memory, at the
    /// process's addresses, and its <c>String</c>s are in real <c>BSTR</c>s (<see cref="SyncBeforeNative"/>).
    /// </summary>
    public bool GivesProcessAddresses
    {
        get;
        set
        {
            field = value;
            _native ??= value ? (allocator as SessionMemory)?.BackWithNativeMemory() : null;
        }
    }

    /// <summary>
    /// The address in the process's memory of the byte at <paramref name="address"/> of the session's: in an element of an array of a fixed-width type, or
    /// in a record whose bytes are the whole record as MS-VBA lays it out (<see cref="RecordShape.IsLaidOutAs"/>), its record or array element pinned
    /// (<see cref="ValueBlock.TryGetAddress"/>).
    /// </summary>
    /// <param name="address">The address in the session's memory.</param>
    /// <param name="pointer">The address in the process's memory when the result is <see langword="true"/>; otherwise zero.</param>
    /// <returns><see langword="true"/> when <paramref name="pointer"/> is the process's address: of a byte of any block in the session's native memory
    /// too, whose image native code is then given (<see cref="SyncBeforeNative"/>). <see langword="false"/> for anything else, whose address stays the
    /// session's: a block made before the session entered address mode and not pinned.</returns>
    public bool TryGetProcessAddress(MemoryAddress address, out long pointer)
    {
        pointer = 0;
        if (!allocator.TryFindBlock(address, out var found))
        {
            return false;
        }

        var within = (int)(address.Value - found.Address.Value);

        if (_arrayBlocks.TryGetValue(found.Address, out var elements) ? TryPointerIntoElements(elements, within, out pointer)
            : _handleByAddress.TryGetValue(found.Address, out var handle) && RecordOf(handle) is { } record
                && TryPointerIntoRecord(record, within, out pointer))
        {
            return true;
        }

        // a block in native memory is at the process's address, where its image is kept (an image, SyncBeforeNative).
        if (!IsInNativeMemory(found.Address))
        {
            return false;
        }

        _images.TryAdd(found.Address, []);
        pointer = address.Value;
        return true;
    }

    // the address of a byte of an element of an array of a fixed-width type, or of records laid out as MS-VBA lays them out.
    private bool TryPointerIntoElements(ArrayBlock elements, int within, out long pointer)
    {
        pointer = 0;
        var (index, inElement) = (within / elements.ElementWidth, within % elements.ElementWidth);
        if (!elements.TryGetArray(out var array) || index >= array.Length)
        {
            return false;
        }

        var cell = array.CellAt(index);
        if (cell is BlockBytesCell bytes)
        {
            return TryPointerOf(bytes.Block, bytes.Offset + inElement, out pointer);
        }

        return cell?.Value is VBRuntimeValue<VBRuntimeUserDefinedTypeValue> { StoredValue.UserDefinedType: var element }
            && TryPointerIntoRecord(element, inElement, out pointer);
    }

    // the address of a byte of a record whose bytes are the record as MS-VBA lays it out.
    private bool TryPointerIntoRecord(VBUserDefinedTypeValue record, int within, out long pointer)
    {
        pointer = 0;
        return record.Shape.IsLaidOutAs(VBUserDefinedTypeLayout.Of(record, pointerSize))
            && TryPointerOf(record.Block, record.ByteOffset + within, out pointer);
    }

    private bool TryPointerOf(ValueBlock block, int offset, out long pointer)
    {
        var found = block.TryGetAddress(offset, out var address);
        pointer = address.Value;
        if (found)
        {
            _ = (_givenBlocks ??= []).TryAdd(block, block);
        }

        return found;
    }

    // the pinned blocks an address was given in, none kept alive by this table: native code writes their bytes where they are.
    private ConditionalWeakTable<ValueBlock, ValueBlock>? _givenBlocks;

    // a field's or an element's cell keeps the value it last read of its block: each reads again what native code may have written in the bytes.
    private void RereadGivenBlocks()
    {
        if (_givenBlocks is null)
        {
            return;
        }

        foreach (var (block, _) in _givenBlocks)
        {
            block.Written();
        }
    }
}
