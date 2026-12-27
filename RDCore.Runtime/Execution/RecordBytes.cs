using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Execution;

/// <summary>
/// A field of an object that is a record, as the object holds it until something asks for the record: the bytes of its numbers, Booleans and dates alone,
/// which compiled code reads and writes a field in (<see cref="Compiled.RecordOperations"/>). A record of numbers is most often never asked for: its object
/// is made, read and let go of with nothing else made of it.
/// </summary>
/// <remarks>
/// The record is made the first time its cell is asked for (<see cref="Cell"/>), a copy of what the field starts as that takes the bytes over: each field is
/// read and written in the record after that, whoever held the bytes before. What the record holds that is not bytes, a String or an object, is asked for
/// through the record, so none of it was assigned before that.
/// </remarks>
/// <param name="start">What the field starts as in every object of the class, which nothing changes.</param>
internal sealed class RecordBytes(VBUserDefinedTypeValue start)
{
    // the bytes, then the cell of the record made of them.
    private object _held = start.Block.Bytes.AsSpan().ToArray();

    /// <summary>
    /// The cell that holds the record, as the interpreter resolves the field: the same one each time.
    /// </summary>
    public ValueBindingHandle Cell
    {
        get
        {
            if (_held is ValueBindingHandle made)
            {
                return made;
            }

            var record = start.DataCopy() with { Handle = new ValueBindingHandle(new VBRuntimeReference(MemoryAddress.Zero)) };
            ((byte[])_held).CopyTo(record.Block.Bytes, 0);
            var cell = new Frames.AggregateCell(SymbolAddressTable.BoxedValue(record));
            _held = cell;
            return cell;
        }
    }

    /// <summary>
    /// Whether the record was made: until then, it holds no object.
    /// </summary>
    public bool IsMade => _held is ValueBindingHandle;

    /// <summary>
    /// The bytes, to read a field of the shape in or write one; <see langword="false"/> once a record was made of them, which holds them.
    /// </summary>
    /// <param name="bytes">The bytes.</param>
    /// <param name="of">The shape of the record they are.</param>
    public bool TryGetBytes(out Span<byte> bytes, out RecordShape of)
    {
        of = start.Shape;
        bytes = _held as byte[];
        return _held is byte[];
    }
}
