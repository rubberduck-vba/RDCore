using RDCore.SDK.Model.Values.Intrinsic;
using System.Runtime.InteropServices;

namespace RDCore.Runtime.Execution.External.Native;

/// <summary>
/// An element of an array, or a place in a record, given by reference to a function called in the process that runs the program: its <see cref="Address"/>
/// in the bytes the array holds its elements as, or the record its fields, which stay where they are until <see cref="Release"/>, whatever the garbage
/// collector does and whatever code of the program the function runs does to the variable that holds the array or the record.
/// </summary>
/// <remarks>
/// The function reads and writes the array or the record itself, what is around the place it is given too, as in MS-VBA. An array a <c>ReDim</c> made
/// meanwhile is another array: the function still has the elements of the one it was given.
/// </remarks>
internal readonly struct PinnedElement
{
    private readonly ValueBlock? _block;
    private readonly GCHandle _pinned;
    private readonly RecordFieldEncoding _encoding;
    private readonly RecordShape? _record;

    /// <summary>
    /// The element at <paramref name="offset"/> of <paramref name="block"/>, whose bytes do not move until <see cref="Release"/>.
    /// </summary>
    /// <param name="block">The block of the array's elements, or of the record.</param>
    /// <param name="offset">Where in its bytes the element, or a field of it, starts.</param>
    /// <param name="encoding">How each element is encoded; <see cref="RecordFieldEncoding.None"/> when the block holds records.</param>
    /// <param name="record">The shape of each element when the elements are records, or of the one record.</param>
    public PinnedElement(ValueBlock block, int offset, RecordFieldEncoding encoding, RecordShape? record = null)
    {
        (_block, _encoding, _record) = (block, encoding, record);

        // the bytes of a session in address mode never move (ValueBlock.PinsNewBlocks).
        if (block.TryGetAddress(offset, out var address))
        {
            Address = address.Value;
            return;
        }

        _pinned = GCHandle.Alloc(block.Bytes, GCHandleType.Pinned);
        Address = (long)Marshal.UnsafeAddrOfPinnedArrayElement(block.Bytes, offset);
    }

    /// <summary>
    /// The address the function is given.
    /// </summary>
    public long Address { get; }

    /// <summary>
    /// Whether it is an element of <paramref name="holder"/>, an array whose elements are held as bytes.
    /// </summary>
    /// <param name="holder">An array or a record a function is given a copy of.</param>
    public bool IsIn(object holder) => holder is VBArrayValue array && array.CellAt(0) is BlockBytesCell cell && ReferenceEquals(cell.Block, _block);

    /// <summary>
    /// Lets the bytes move again, the call being over, and has each cell of the array or the record read what the function left there. Called once; does
    /// nothing for the default value.
    /// </summary>
    public void Release()
    {
        if (_block is not { } block)
        {
            return;
        }

        if (_pinned.IsAllocated)
        {
            _pinned.Free();
        }

        // a Boolean is -1 or 0 to the operators of both engines, whatever a function that has a BOOL of its own left in it.
        if (_encoding is RecordFieldEncoding.Boolean)
        {
            NativeRecords.TrueAsMinusOne(block.Bytes);
        }
        else if (_record is { ByteSize: > 0 } record)
        {
            for (var at = 0; at + record.ByteSize <= block.Bytes.Length; at += record.ByteSize)
            {
                TrueAsMinusOne(block.Bytes.AsSpan(at, record.ByteSize), record);
            }
        }

        block.Written();
    }

    private static void TrueAsMinusOne(Span<byte> bytes, RecordShape record)
    {
        foreach (var field in record.Fields)
        {
            if (field.Nested is { } nested)
            {
                TrueAsMinusOne(bytes.Slice(field.Offset, nested.ByteSize), nested);
            }
            else if (field.Encoding is RecordFieldEncoding.Boolean)
            {
                NativeRecords.TrueAsMinusOne(bytes.Slice(field.Offset, sizeof(short)));
            }
        }
    }
}
