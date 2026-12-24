using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Diagnostics.CodeAnalysis;

namespace RDCore.Runtime.Execution.Memory;

/// <summary>
/// The <see cref="ISessionStorage"/>: binds a value's <see cref="IBindingHandle"/> to the address
/// reserved for it through an <see cref="ISessionMemoryAllocator"/>.
/// </summary>
/// <param name="allocator">The session's memory allocator; reserves address space only, never values.</param>
/// <param name="pointerSize">The size of an address in the session's memory, in bytes: what a variable that holds nothing is given.</param>
internal sealed partial class SessionStorage(ISessionMemoryAllocator allocator, int pointerSize = sizeof(long)) : ISessionStorage
{
    private readonly Dictionary<MemoryAddress, IBindingHandle> _handleByAddress = [];
    private readonly Dictionary<MemoryAddress, byte[]> _bytesByAddress = [];

    // the blocks the elements of arrays are laid out in (ArrayBlock), by the address each starts at, and by the array: an array that is gone is not kept
    // alive by its block, which is freed once a block is made (FreeBlocksOfArraysThatAreGone).
    private readonly Dictionary<MemoryAddress, ArrayBlock> _arrayBlocks = [];
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SDK.Model.Values.Intrinsic.VBArrayValue, System.Runtime.CompilerServices.StrongBox<MemoryAddress>> _blockOfArray = new();

    // how many blocks there are when the blocks of the arrays that are gone are looked for next: twice as many as were left the last time, so that a block
    // made at each call of a procedure, for a local array of it, costs no look at every other block.
    private const int FewestBlocksLookedAt = 16;
    private int _blocksLookedAtNext = FewestBlocksLookedAt;

    /// <summary>
    /// The address of the element at <paramref name="flatIndex"/> of <paramref name="array"/>, in the order <see cref="SDK.Model.Values.Intrinsic.VBArrayValue.IndexOf"/>
    /// numbers them: in the block the array's elements are laid out in side by side (<see cref="ArrayBlock"/>), made the first time the address of one of
    /// them is asked for. Every element of the array is at the start of the block plus its index times the width of an element (<c>VarPtr</c>).
    /// </summary>
    /// <returns><see langword="false"/> when there is no element at the index, or no room for the block.</returns>
    public bool TryAddressOfElement(SDK.Model.Values.Intrinsic.VBArrayValue array, int flatIndex, out MemoryAddress address)
    {
        address = default;
        if (flatIndex < 0 || flatIndex >= array.Length)
        {
            return false;
        }

        if (!_blockOfArray.TryGetValue(array, out var start))
        {
            var made = new ArrayBlock(array, pointerSize);

            // the blocks of the arrays that are gone are freed once this one is made, so that it is never where one of them was: an array ReDim'd is
            // elsewhere (observed in Excel), whenever the one it was is collected. With no room for it, they are freed first.
            if (!allocator.TryAllocate(made.Size, out var at) && !(FreeBlocksOfArraysThatAreGone() && allocator.TryAllocate(made.Size, out at)))
            {
                return false;
            }

            if (_arrayBlocks.Count >= _blocksLookedAtNext)
            {
                FreeBlocksOfArraysThatAreGone();
            }

            _arrayBlocks[at] = made;
            _blockOfArray.Add(array, start = new System.Runtime.CompilerServices.StrongBox<MemoryAddress>(at));
            Generation++;
        }

        address = new MemoryAddress(start.Value.Value + flatIndex * _arrayBlocks[start.Value].ElementWidth);
        return true;
    }

    // the arrays an element of which is passed by reference, by the address the element was lent at: each is held, once for each call it is lent to, until
    // the address is given back.
    private readonly Dictionary<MemoryAddress, (SDK.Model.Values.Intrinsic.VBArrayValue Array, int Calls)> _lentElements = [];

    /// <summary>
    /// The address of the element at <paramref name="flatIndex"/> of <paramref name="array"/> (<see cref="TryAddressOfElement"/>), lent to a call the element
    /// is passed to by reference: a parameter bound there reads and writes the element (<see cref="TryRead"/>), and the array is held until the address is
    /// given back (<see cref="TryGiveBackElement"/>), whatever the variable that held it is assigned meanwhile.
    /// </summary>
    /// <param name="array">The array.</param>
    /// <param name="flatIndex">The element's index, as <see cref="SDK.Model.Values.Intrinsic.VBArrayValue.IndexOf"/> numbers it.</param>
    /// <param name="address">Where the element is.</param>
    /// <returns><see langword="false"/> when there is no element at the index, or no room for the array's block.</returns>
    public bool TryLendElement(SDK.Model.Values.Intrinsic.VBArrayValue array, int flatIndex, out MemoryAddress address)
    {
        if (!TryAddressOfElement(array, flatIndex, out address))
        {
            return false;
        }

        _lentElements[address] = (array, _lentElements.TryGetValue(address, out var lent) ? lent.Calls + 1 : 1);
        return true;
    }

    /// <summary>
    /// Gives back an address an element was lent at (<see cref="TryLendElement"/>): the call it was lent to is over. The element stays where it is.
    /// </summary>
    /// <param name="address">The address.</param>
    /// <returns><see langword="false"/> when no element was lent at the address.</returns>
    public bool TryGiveBackElement(MemoryAddress address)
    {
        if (!_lentElements.TryGetValue(address, out var lent))
        {
            return false;
        }

        if (lent.Calls > 1)
        {
            _lentElements[address] = lent with { Calls = lent.Calls - 1 };
        }
        else
        {
            _lentElements.Remove(address);
        }

        return true;
    }

    /// <summary>
    /// Whether an element is lent at <paramref name="address"/> (<see cref="TryLendElement"/>), to a call that has not given it back: its array is held, and
    /// is not resized or freed, until then.
    /// </summary>
    /// <param name="address">The address.</param>
    public bool IsLentElement(MemoryAddress address) => _lentElements.ContainsKey(address);

    /// <summary>
    /// Frees the block every array's elements were laid out in (<see cref="TryAddressOfElement"/>), the next address of an element of one being in a new one:
    /// in native memory, when the session enters address mode (<see cref="GivesProcessAddresses"/>) after a program it ran was given such addresses. No
    /// element is lent then: no program runs.
    /// </summary>
    public void ForgetElementBlocks()
    {
        System.Diagnostics.Debug.Assert(_lentElements.Count == 0, "an element is lent while no program runs");
        foreach (var (at, block) in _arrayBlocks.ToList())
        {
            FreeStringBlocksIn(at, block.Size);
            FreeDescriptorsIn(at, block.Size);
            _arrayBlocks.Remove(at);
            TryFree(at);
        }

        _blockOfArray.Clear();
        Generation++;
    }

    // whether any was freed.
    private bool FreeBlocksOfArraysThatAreGone()
    {
        var gone = _arrayBlocks.Where(block => !block.Value.TryGetArray(out _)).ToList();
        foreach (var (at, block) in gone)
        {
            FreeStringBlocksIn(at, block.Size);
            FreeDescriptorsIn(at, block.Size);
            _arrayBlocks.Remove(at);
            TryFree(at);
            Generation++;
        }

        _blocksLookedAtNext = Math.Max(FewestBlocksLookedAt, 2 * _arrayBlocks.Count);
        return gone.Count > 0;
    }

    private static SDK.Model.Values.Intrinsic.VBUserDefinedTypeValue? RecordOf(IBindingHandle handle)
        => handle is ValueBindingHandle { Value: SDK.Model.Values.Runtime.VBRuntimeValue<SDK.Model.Values.Runtime.VBRuntimeUserDefinedTypeValue> { StoredValue.UserDefinedType: var record } }
            ? record
            : null;

    // the block of an array that an address falls in, and where in it.
    private bool TryFindArrayBlock(MemoryAddress address, [NotNullWhen(true)] out ArrayBlock? block, out int offset)
    {
        block = null;
        offset = 0;
        if (_arrayBlocks.Count == 0 || !allocator.TryFindBlock(address, out var found) || !_arrayBlocks.TryGetValue(found.Address, out block))
        {
            return false;
        }

        offset = (int)(address.Value - found.Address.Value);
        return true;
    }

    /// <summary>
    /// The array or the record of a variable that <paramref name="address"/> falls in: what a reference parameter given an element or a field, by any number
    /// of calls, is bound inside.
    /// </summary>
    /// <param name="address">The address.</param>
    /// <param name="holder">The array (<see cref="SDK.Model.Values.Intrinsic.VBArrayValue"/>) or the record
    /// (<see cref="SDK.Model.Values.Intrinsic.VBUserDefinedTypeValue"/>).</param>
    /// <param name="index">The flat index of the element the address falls in; 0 in a record.</param>
    /// <param name="within">How many bytes the address is from the start of that element, or of the record, as MS-VBA lays it out.</param>
    /// <returns><see langword="false"/> when the address is of neither: a variable of another type, or a place lent an address of its own.</returns>
    public bool TryFindPlace(MemoryAddress address, [NotNullWhen(true)] out object? holder, out int index, out int within)
    {
        (holder, index, within) = (null, 0, 0);
        if (TryFindArrayBlock(address, out var block, out var offset))
        {
            if (block.TryGetArray(out var array) && offset / block.ElementWidth < array.Length)
            {
                (holder, index, within) = (array, offset / block.ElementWidth, offset % block.ElementWidth);
            }
        }
        else if (allocator.TryFindBlock(address, out var found) && _handleByAddress.TryGetValue(found.Address, out var variable)
            && RecordOf(variable) is { } record)
        {
            (holder, within) = (record, (int)(address.Value - found.Address.Value));
        }

        return holder is not null;
    }

    /// <summary>
    /// The array of records whose elements are held in <paramref name="elements"/>: what a record a reference parameter names is in, when it is an element of
    /// an array or a record inside one.
    /// </summary>
    /// <param name="elements">The block a record is a view of.</param>
    /// <returns><see langword="null"/> when no address was given in such an array.</returns>
    public SDK.Model.Values.Intrinsic.VBArrayValue? ArrayHeldIn(SDK.Model.Values.Intrinsic.ValueBlock elements)
    {
        // a block with a shape is one record.
        if (elements.Shape is not null)
        {
            return null;
        }

        foreach (var block in _arrayBlocks.Values)
        {
            if (block.TryGetArray(out var array) && array.TryGetRecordAt(0, out var first) && ReferenceEquals(first.Block, elements))
            {
                return array;
            }
        }

        return null;
    }

    /// <summary>
    /// How many times what is bound at an address has changed: an allocation, a deallocation, a rebinding (a <c>POKE</c>). A binding read through an
    /// address is the binding there for as long as this has not changed.
    /// </summary>
    public int Generation { get; private set; }

    public bool TryAllocate(int size, IBindingHandle handle, out MemoryAddress address)
    {
        // a value whose Size is 0 (vbNullString, Null, an array with no elements yet, an empty ParamArray) is held by a variable all the same, and a
        // variable has an address a program can take (VarPtr): MS-VBA's String or dynamic array is a pointer that is 0, which is a pointer's size. A record
        // occupies its layout for the session's pointer width, which its own Size is not (VBUserDefinedTypeLayout.DefaultPointerWidth).
        if (handle is ValueBindingHandle { Value: SDK.Model.Values.Runtime.VBRuntimeValue<SDK.Model.Values.Runtime.VBRuntimeUserDefinedTypeValue> { StoredValue.UserDefinedType: var record } })
        {
            size = Math.Max(size, SDK.Model.Types.VBUserDefinedTypeLayout.Of(record, pointerSize).Size);
        }

        // a Variant is a VARIANT, whatever it holds (V16), and whatever cell holds it.
        if (handle is Frames.VariantCell or ValueBindingHandle { Value: VBRuntimeVariantValue })
        {
            size = Math.Max(size, VariantSize);
        }

        // a Boolean is two bytes and an object variable a pointer, which their values' Size is not: a block is aligned for what it is as wide as
        // (SessionMemory.AlignmentFor), so a pointer the size of a Long would be on a Long's boundary only.
        if (handle is Frames.ScalarCell { Type: SDK.Model.Types.VBBooleanType } or ValueBindingHandle { Value: VBRuntimeBooleanValue })
        {
            size = SDK.Model.Types.VBUserDefinedTypeLayout.WidthOf(SDK.Model.Types.VBBooleanType.TypeInfo, pointerSize);
        }
        else if (handle is ValueBindingHandle { Value: VBRuntimeValue<VBRuntimeObjectId> } || IsArrayPointer(handle))
        {
            size = pointerSize;
        }

        if (!allocator.TryAllocate(size <= 0 ? pointerSize : size, out address))
        {
            return false;
        }

        _handleByAddress[address] = handle;
        Bind(handle, address);
        Generation++;
        return true;
    }

    // a cell knows the address it is bound at, so that a second name for its variable - a ByRef parameter given the cell (Frames.CellReference, the cell of
    // a String a call compiled code makes directly is given) - finds the address the variable has, whichever of them was asked for it first.
    private static void Bind(IBindingHandle handle, MemoryAddress address)
    {
        if (handle is Frames.IAddressedCell cell)
        {
            cell.Address = address;
        }
    }

    private void Unbind(MemoryAddress address)
    {
        if (_handleByAddress.TryGetValue(address, out var handle) && handle is Frames.IAddressedCell { Address: { } bound } cell && bound == address)
        {
            cell.Address = null;
        }
    }

    public bool TryRead(MemoryAddress address, [NotNullWhen(true)][MaybeNullWhen(false)] out IBindingHandle? handle)
    {
        if (_handleByAddress.TryGetValue(address, out handle))
        {
            return true;
        }

        // an element of an array, at its place in the array's block.
        handle = TryFindArrayBlock(address, out var block, out var offset) ? block.CellAt(offset) : null;
        return handle is not null;
    }

    /// <summary>
    /// The binding of a field of a record that is a record itself, a <c>Variant</c> or an array, which has no cell of its own (<see cref="RecordFieldBinding"/>): what
    /// a place of one read at its address is (<see cref="TryRead(MemoryAddress, SDK.Model.Types.Abstract.VBType?, out IBindingHandle?)"/>). The session
    /// gives it, since what the field holds is the session's to count.
    /// </summary>
    public Func<SDK.Model.Values.Intrinsic.VBUserDefinedTypeValue, int, SDK.Model.Types.Abstract.VBType, IBindingHandle>? FieldOfRecord { get; set; }

    // what is bound at an address, or the place of the type inside it that starts there: a record's first field, a field of a record that starts inside it,
    // an element of a fixed-size array field (RecordPlaces), in a record variable or a record element of an array.
    public bool TryRead(MemoryAddress address, SDK.Model.Types.Abstract.VBType? type, [NotNullWhen(true)][MaybeNullWhen(false)] out IBindingHandle? handle)
    {
        if (type is null)
        {
            return TryRead(address, out handle);
        }

        if (_handleByAddress.TryGetValue(address, out handle))
        {
            if (RecordOf(handle) is { } bound && !RecordPlaces.IsRecordOf(type, bound)
                && RecordPlaces.TryFind(bound, 0, type, pointerSize, FieldOfRecord, out var first))
            {
                handle = first;
            }

            return true;
        }

        if (!allocator.TryFindBlock(address, out var found))
        {
            return false;
        }

        var offset = (int)(address.Value - found.Address.Value);
        if (_arrayBlocks.TryGetValue(found.Address, out var block))
        {
            return block.TryGetElements(offset / block.ElementWidth, out var array)
                && RecordPlaces.TryFindElement(array, block.ElementWidth, offset, type, pointerSize, FieldOfRecord, out handle);
        }

        return _handleByAddress.TryGetValue(found.Address, out var outer) && CanRead(outer) && RecordOf(outer) is { } record
            && RecordPlaces.TryFind(record, offset, type, pointerSize, FieldOfRecord, out handle);
    }

    public bool TryDeallocate(MemoryAddress address)
    {
        Generation++;
        if (allocator.TryFindBlock(address, out var freed) && freed.Address == address)
        {
            FreeStringBlocksIn(address, freed.Size);
            FreeDescriptorsIn(address, freed.Size);
        }

        _stringVariables.Remove(address);
        _objectVariables.Remove(address);
        Unbind(address);
        return (_handleByAddress.Remove(address) || _bytesByAddress.Remove(address) || _arrayBlocks.Remove(address)) && TryFree(address);
    }

    // frees the block that starts at an address, with its image: the memory is the next block's allocated there, which is written only if it is imaged itself.
    private bool TryFree(MemoryAddress start)
    {
        if (_native is not null)
        {
            _images.Remove(start);
        }

        return allocator.TryDeallocate(start, out _);
    }

    // what is bound at an address is made to hold another value: a variable's cell is written where it is - whatever else holds the cell, the slot of its
    // variable in a frame or a ByRef parameter given it, reads what was written - and anything else is replaced by a binding of the value.
    private bool TryWriteBoundAt(MemoryAddress address, IBindingHandle handle, IRuntimeValue value)
    {
        if (handle is not IKnowledgeBinding cell)
        {
            return TryRebind(address, new ValueBindingHandle(value));
        }

        cell.Store(value, isKnown: true);
        Generation++;
        return true;
    }

    public bool TryRebind(MemoryAddress address, IBindingHandle handle)
    {
        if (!_handleByAddress.ContainsKey(address))
        {
            return false;
        }

        Unbind(address);
        _handleByAddress[address] = handle;
        Bind(handle, address);
        Generation++;
        return true;
    }

    public bool TryAllocateBytes(int size, out MemoryAddress address)
    {
        if (!allocator.TryAllocate(size, out address))
        {
            return false;
        }

        _bytesByAddress[address] = new byte[size];
        return true;
    }

    public bool TryReadBytes(MemoryAddress address, [NotNullWhen(true)][MaybeNullWhen(false)] out byte[]? bytes)
    {
        if (!_bytesByAddress.TryGetValue(address, out var stored))
        {
            bytes = null;
            return false;
        }

        bytes = (byte[])stored.Clone();
        return true;
    }

    public bool TryWriteBytes(MemoryAddress address, ReadOnlySpan<byte> bytes)
    {
        if (!_bytesByAddress.ContainsKey(address))
        {
            return false;
        }

        _bytesByAddress[address] = bytes.ToArray();
        return true;
    }

    public bool TryPeek(MemoryAddress address, out byte value)
    {
        value = 0;
        if (!TryFindImage(address, out var image, out var offset, out _))
        {
            return false;
        }

        // a block can be bigger than the image of what is bound in it (a declared size that rounds up,
        // a String shorter than the space reserved for it); those bytes read as zero rather than as a
        // failure, which is what reading further into an allocation than its value reaches does.
        value = offset < image.Length ? image[offset] : (byte)0;
        return true;
    }

    public bool TryPoke(MemoryAddress address, byte value)
    {
        if (!TryFindImage(address, out var image, out var offset, out var block) || offset >= image.Length)
        {
            return false;
        }

        // the pointer a String or an object is, a VARIANT: what the session lays out, the value being what the bytes say (StringBlock, ObjectHeader).
        if (TryFindSlot(address, out var holder, out var within, out var slotType))
        {
            return TryPokeSlot(holder, within, slotType, value);
        }

        // an object's interface, and a procedure's address, are the session's, which a program does not write.
        if (_headers.ContainsKey(block) || _vtables.ContainsValue(block) || _stubs.ContainsKey(block))
        {
            return false;
        }

        // a SAFEARRAY: the array is what its bounds say now (ArrayDescriptor).
        if (_descriptors.TryGetValue(block, out var descriptor))
        {
            image[offset] = value;
            return TryPokeDescriptor(descriptor, image);
        }

        image[offset] = value;

        // a BSTR: the String it is held as is what its length says of its characters now, at the same address (observed in Excel).
        if (_stringBlocks.TryGetValue(block, out var characters))
        {
            return TryPokeCharacters(characters, image);
        }

        // a raw byte buffer takes the mutated image as it is. A bound value is rebuilt from it, and
        // this is where being unchecked bites: the image is whatever the caller just made it, so the
        // value becomes whatever that spells - which is the entire point of a POKE.
        if (_bytesByAddress.ContainsKey(block))
        {
            _bytesByAddress[block] = image;
            return true;
        }

        // the element of an array the byte is part of, which the array holds.
        if (_arrayBlocks.TryGetValue(block, out var elements))
        {
            Generation++;
            return elements.Write(image, offset);
        }

        return _handleByAddress.TryGetValue(block, out var handle)
            && CanRead(handle)
            && RuntimeValueBytes.From(handle.Value, image, pointerSize) is { } rebuilt
            && TryWriteBoundAt(block, handle, rebuilt);
    }

    /// <summary>
    /// The byte image of whatever is allocated at <paramref name="address"/>, the offset of that
    /// address within it, and the address the allocation starts at.
    /// </summary>
    private bool TryFindImage(MemoryAddress address, out byte[] image, out int offset, out MemoryAddress block)
    {
        image = [];
        offset = 0;
        block = default;

        if (!allocator.TryFindBlock(address, out var found))
        {
            return false;
        }

        block = found.Address;
        offset = (int)(address.Value - found.Address.Value);

        if (_bytesByAddress.TryGetValue(block, out var bytes))
        {
            image = bytes;
            return true;
        }

        if (_arrayBlocks.TryGetValue(block, out var elements))
        {
            var start = block;
            image = elements.Image(at => HostBytesAt(new MemoryAddress(start.Value + at)));
            return true;
        }

        if (_stringBlocks.TryGetValue(block, out var characters))
        {
            image = (byte[])characters.Bytes.Clone();
            return true;
        }

        if (_headers.TryGetValue(block, out var header))
        {
            image = header.Image(pointerSize);
            return true;
        }

        if (_vtables.ContainsValue(block))
        {
            image = new byte[VTableSize];
            return true;
        }

        if (_stubs.ContainsKey(block))
        {
            image = new byte[StubSize];
            return true;
        }

        if (_descriptors.TryGetValue(block, out var descriptor))
        {
            image = DescriptorImage(descriptor);
            return true;
        }

        if (!_handleByAddress.TryGetValue(block, out var handle) || !CanRead(handle))
        {
            return false;
        }

        // a String variable is the address of its characters, an object variable its interface's, a dynamic array its descriptor's, a Variant its VARIANT; a
        // record its fields, those of these types laid out as they are.
        if (_stringVariables.Contains(block) || _objectVariables.ContainsKey(block) || handle.Value is VBRuntimeVariantValue || IsArrayPointer(handle))
        {
            image = HostBytesAt(block) ?? [];
            return true;
        }

        if (RecordOf(handle) is { } record)
        {
            var start = block;
            image = VBUserDefinedTypeImage.Of(record, pointerSize, at => HostBytesAt(new MemoryAddress(start.Value + at)));
            return true;
        }

        if (RuntimeValueBytes.Of(handle.Value, pointerSize) is { } valueImage)
        {
            image = valueImage;
            return true;
        }

        return false;
    }

    // a handle that resolves its value lazily or through a reference has nothing to read without a
    // resolver, and a byte-level read has no business driving one.
    private static bool CanRead(IBindingHandle handle)
        => handle.BindingCapabilities.HasFlag(BindingCapabilities.GetValue);
}
