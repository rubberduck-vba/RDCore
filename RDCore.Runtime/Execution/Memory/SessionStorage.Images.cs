using RDCore.SDK.Model.Types;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Execution.Memory;

// the images of a session in address mode: its blocks whose addresses native code was given or finds in another such block, kept in native memory with what
// the session holds there, and the BSTRs its Strings are in. Native code runs only between SyncBeforeNative and SyncAfterNative, so nothing else changes them.
internal sealed partial class SessionStorage
{
    private NativeImages? _native;

    /// <summary>
    /// The session's native memory in address mode; <see langword="null"/> outside it.
    /// </summary>
    internal NativeImages? Native => _native;

    // the blocks whose address was given (TryGetProcessAddress), or is in the bytes of one of them (a SAFEARRAY, its elements), each with the bytes last
    // written to its native memory or read from it: none until it is first written. A block that is freed leaves them (TryFree).
    private readonly Dictionary<MemoryAddress, byte[]> _images = [];

    /// <summary>
    /// How many blocks have an image native code reads.
    /// </summary>
    internal int ImagedBlocks => _images.Count;

    // the block that starts at an address is written before native code runs, when it is in native memory.
    private void KeepImageOf(MemoryAddress start)
    {
        if (IsInNativeMemory(start))
        {
            _images.TryAdd(start, []);
        }
    }

    private bool IsInNativeMemory(MemoryAddress address) => _native is not null && allocator is SessionMemory memory && memory.IsNative(address);

    /// <summary>
    /// Writes what the session holds into the native memory of each image that differs from it, before native code runs (a <c>Declare</c> call). The
    /// <c>BSTR</c> of a <c>String</c> whose characters the session changed in place (the <c>Mid</c> statement) is written too. Nothing outside address mode.
    /// </summary>
    public void SyncBeforeNative()
    {
        if (_native is null)
        {
            return;
        }

        // the blocks first: the pointer a String is makes the BSTR of what it holds now. The pointer a dynamic array is adds its SAFEARRAY to the blocks, which
        // may add its elements, and they more arrays: each block added is written in its turn, until there is none.
        var blocks = _images.Keys.ToList();
        while (blocks.Count > 0)
        {
            foreach (var start in blocks)
            {
                if (!allocator.TryFindBlock(start, out var found) || found.Address != start || !TryFindImage(start, out var image, out _, out _))
                {
                    _images.Remove(start);
                    continue;
                }

                // rendering a slot may have freed the block, and allocated another where it was that has no image.
                if (!_images.TryGetValue(start, out var written))
                {
                    continue;
                }

                var rendered = new byte[found.Size];
                image.AsSpan(0, Math.Min(image.Length, rendered.Length)).CopyTo(rendered);
                if (!rendered.AsSpan().SequenceEqual(written))
                {
                    _ = ProcessAddressSpace.Instance.TryWriteRange(start, rendered);
                    _images[start] = rendered;
                }
            }

            blocks = [.. _images.Where(static image => image.Value.Length == 0).Select(static image => image.Key)];
        }

        foreach (var block in _stringBlocks.Values)
        {
            if (block.Written is { } written && !block.Bytes.AsSpan().SequenceEqual(written))
            {
                WriteNative(block);
            }
        }
    }

    /// <summary>
    /// Reads back what native code wrote into each image, as a <c>POKE</c> of it would be: after native code ran, whether it returned or failed. The pointers
    /// in the blocks first, then the <c>BSTR</c>s they still point at: one whose pointer left its slot is never read again, as native code may have freed it.
    /// The cells of a pinned array or record an address was given in, which native code writes in place, read their bytes again.
    /// Nothing outside address mode. A Debug build then checks every image against native memory (<c>AssertCoherent</c>).
    /// </summary>
    public void SyncAfterNative()
    {
        RereadGivenBlocks();
        if (_native is null)
        {
            return;
        }

        ForgetRefusals();
        foreach (var (start, written) in _images.ToList())
        {
            var now = new byte[written.Length];
            if (!_images.ContainsKey(start) || !ProcessAddressSpace.Instance.TryReadRange(start, now) || now.AsSpan().SequenceEqual(written))
            {
                continue;
            }

            _images[start] = now;

            // a SAFEARRAY is read whole: a bound native code changed is never one with some of its bytes only.
            if (_descriptors.TryGetValue(start, out var descriptor))
            {
                if (!TryPokeDescriptor(descriptor, now))
                {
                    Refused(start);
                }

                continue;
            }

            for (var at = 0; at < now.Length; at++)
            {
                var address = new MemoryAddress(start.Value + at);
                if (at + pointerSize <= now.Length && TryFindSlot(address, out var holder, out var within, out var type) && within == 0
                    && type is VBStringType or VBArrayType)
                {
                    // the whole pointer at once: a BSTR the session does not hold is taken as native code left it, and the address of a SAFEARRAY it did not
                    // make is kept in the slot, the array what it was.
                    var pointer = now[at..(at + pointerSize)];
                    if (!pointer.AsSpan().SequenceEqual(written.AsSpan(at, pointerSize))
                        && !(type is VBStringType ? TrySetPointer(holder, pointer, adopt: true) : TrySetArrayPointer(holder, pointer)))
                    {
                        Refused(start);
                    }

                    at += pointerSize - 1;
                }
                else if (now[at] != written[at] && !TryPoke(address, now[at]))
                {
                    Refused(start);
                }
            }
        }

        foreach (var block in _stringBlocks.Values.ToList())
        {
            if (block.Written is not { } written || block.Holders.Count == 0)
            {
                continue;
            }

            // as long as its prefix says now: native code may have grown it in place (SysReAllocString that keeps the pointer).
            if (ReadNative(block.Start) is not { } now)
            {
                Refused(block.Start);
            }
            else if (!now.AsSpan().SequenceEqual(written))
            {
                if (TryPokeCharacters(block, (byte[])now.Clone()))
                {
                    block.Written = now;
                }
                else
                {
                    Refused(block.Start);
                }
            }
        }

        CheckCoherence();
    }

    // DEBUG only (SessionStorage.Check.cs): what native code wrote that the session refused is noted, and after the read-back every image is compared with
    // native memory. Without an implementation these calls are not made.
    partial void Refused(MemoryAddress start);

    partial void ForgetRefusals();

    partial void CheckCoherence();

    // a BSTR of the session's in native memory holds the block's bytes.
    private static void WriteNative(StringBlock block)
    {
        if (ProcessAddressSpace.Instance.TryWriteRange(block.Start, block.Bytes))
        {
            block.Written = (byte[])block.Bytes.Clone();
        }
    }

    // the BSTR native code left in a String's slot that the session holds no block of: the String is what it says, at that address, which the session never
    // frees (leaked, never freed twice; MS-VBA frees it at the next assignment, oracle M2).
    private StringBlock? Adopt(MemoryAddress holder, long characters)
    {
        var start = new MemoryAddress(characters - StringBlock.PrefixSize);
        if (ReadNative(start) is not { } bytes)
        {
            return null;
        }

        var text = SDK.Model.Values.Runtime.VBRuntimeByteStringValue.FromBytes(bytes.AsSpan(StringBlock.PrefixSize, bytes.Length - StringBlock.SizeFor(0)));
        var block = new StringBlock(start, holder, text) { Written = bytes };
        _stringBlocks[block.Start] = block;
        return block;
    }

    // the bytes of the BSTR at start in native memory, as long as its length prefix says: the prefix, the data and the null character. null for one that
    // cannot be read: a prefix that is not a String's length (native code freed or corrupted the BSTR) is refused before anything is allocated or read, as
    // an unreadable BSTR is.
    private static byte[]? ReadNative(MemoryAddress start)
    {
        var prefix = new byte[StringBlock.PrefixSize];
        if (!ProcessAddressSpace.Instance.TryReadRange(start, prefix) || BitConverter.ToInt32(prefix) is var length && !StringBlock.IsPossibleLength(length))
        {
            return null;
        }

        var bytes = new byte[checked(StringBlock.SizeFor(length))];
        return ProcessAddressSpace.Instance.TryReadRange(start, bytes) ? bytes : null;
    }
}
