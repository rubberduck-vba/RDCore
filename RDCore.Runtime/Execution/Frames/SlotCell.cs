using RDCore.Runtime.Compiled;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Execution.Frames;

/// <summary>
/// The cell of a variable of a scalar type in a session that gives addresses of the process's own memory (address mode): its value is in a slot of a
/// <see cref="NativeSlab"/> (<see cref="NativeSlotCell"/>), the address <c>VarPtr</c> of the variable gives, where native code reads and writes it.
/// </summary>
/// <remarks>
/// It knows the address it is bound at in the session's memory too (<see cref="IAddressedCell"/>), as a <see cref="ScalarCell"/> does, so that a
/// <c>ByRef</c> parameter given the cell finds the variable's address, and the activation that owns the cell releases that address. The slab's owner keeps
/// the slot valid for as long as the cell is used: the activation, for a local (<see cref="CallStackFrame.ReleaseAll"/>); the session, for a variable of a
/// module (<see cref="Memory.ModuleSlots"/>).
/// </remarks>
internal sealed class SlotCell : IKnowledgeBinding, IAddressedCell
{
    /// <summary>
    /// How many bytes each variable of an activation or a module takes in its slab: any scalar fits, aligned to its width.
    /// </summary>
    public const int SlotWidth = 8;

    private readonly NativeSlotCell _slot;
    private readonly int _width;

    private SlotCell(NativeSlotCell slot, RecordFieldEncoding encoding) => (_slot, _width) = (slot, RecordShape.WidthOf(encoding));

    /// <summary>
    /// The cell of a variable of <paramref name="type"/> in the slot at <paramref name="offset"/> of <paramref name="slab"/>, holding
    /// <paramref name="value"/>.
    /// </summary>
    /// <returns><see langword="false"/> when the type is not a scalar type, or the value is not of its representation: the variable is held as it would
    /// be outside address mode.</returns>
    public static bool TryCreate(Func<NativeSlab> slab, int offset, VBType type, IRuntimeValue? value, out SlotCell? cell)
    {
        cell = null;
        if (value is null || !ScalarPayload.IsScalar(type) || !ScalarPayload.TryOf(type, value, out var payload)
            || payload.Kind is not { } kind || ScalarKinds.EncodingOf(kind) is var encoding && encoding == RecordFieldEncoding.None)
        {
            return false;
        }

        cell = new SlotCell(slab().CellAt(offset, encoding), encoding);
        cell.Store(value, isKnown: true);
        return true;
    }

    /// <summary>
    /// The address of the variable's value in the process's memory: what <c>VarPtr</c> of it gives in address mode.
    /// </summary>
    public MemoryAddress ProcessAddress => _slot.Address;

    /// <summary>
    /// The process's address of the byte <paramref name="within"/> bytes into the value, if the value is that wide.
    /// </summary>
    public bool TryGetProcessAddress(int within, out long pointer)
    {
        pointer = (uint)within < (uint)_width ? _slot.Address.Value + within : 0;
        return pointer != 0;
    }

    /// <inheritdoc/>
    public MemoryAddress? Address { get; set; }

    /// <inheritdoc/>
    public IRuntimeValue Value => _slot.Value;

    /// <inheritdoc/>
    public bool IsKnown => _slot.IsKnown;

    /// <inheritdoc/>
    public BindingCapabilities BindingCapabilities => _slot.BindingCapabilities;

    /// <inheritdoc/>
    public IRuntimeValue GetValue(IRuntimeSymbolResolver resolver) => _slot.Value;

    /// <inheritdoc/>
    public void SetValue(IRuntimeSymbolResolver resolver, IRuntimeValue value) => _slot.Store(value, isKnown: true);

    /// <inheritdoc/>
    public void Store(IRuntimeValue value, bool isKnown) => _slot.Store(value, isKnown);

    /// <inheritdoc/>
    public void Forget() => _slot.Forget();

    /// <inheritdoc/>
    public IRuntimeValue Invoke(IRuntimeSymbolResolver resolver, IRuntimeValue[] args) => _slot.Invoke(resolver, args);
}
