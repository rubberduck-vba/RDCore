using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Execution.Frames;

/// <summary>
/// The cell compiled code gives a procedure an element of an array of records by reference in: it holds the element's record, so the parameter reads and
/// writes the element, and it is bound where the element is, so <c>VarPtr</c> of the parameter is <c>VarPtr</c> of the element (MS-VBAL §5.3.1.11), as
/// the interpreter binds it (<see cref="Memory.SessionStorage.TryLendElement"/>). The address is asked for the first time a frame made for the callee
/// needs it, so a call that never asks lays out no block of the array.
/// </summary>
internal sealed record class ElementCell : ValueBindingHandle, IAddressedCell
{
    private readonly Memory.SessionStorage? _storage;
    private readonly VBArrayValue? _array;
    private readonly int _index;
    private MemoryAddress? _address;

    /// <summary>
    /// The cell of the element at <paramref name="index"/> of <paramref name="array"/>, holding <paramref name="record"/>.
    /// </summary>
    /// <param name="record">The element's record.</param>
    /// <param name="storage">The session's memory, where the element's address is; <see langword="null"/> when the session has none.</param>
    /// <param name="array">The array.</param>
    /// <param name="index">The element's index, as <see cref="VBArrayValue.IndexOf"/> numbers it.</param>
    public ElementCell(IRuntimeValue record, Memory.SessionStorage? storage, VBArrayValue array, int index)
        : base(record) => (_storage, _array, _index) = (storage, array, index);

    // a copy is bound nowhere.
    private ElementCell(ElementCell original)
        : base(original)
    {
    }

    /// <inheritdoc/>
    public MemoryAddress? Address
    {
        get => _address ??= _storage is not null && _array is not null && _storage.TryAddressOfElement(_array, _index, out var at) ? at : null;
        set => _address = value;
    }
}
