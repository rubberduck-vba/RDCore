using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Diagnostics.CodeAnalysis;

namespace RDCore.Runtime.Execution;

/// <summary>
/// Maps a <see cref="Symbol"/> to the <see cref="MemoryAddress"/> an <see cref="ISessionStorage"/>
/// reserved for it, freeing any previous allocation before rebinding so re-allocating the same symbol
/// never leaks its old block. Shared by <see cref="RuntimeSymbolResolver"/> (one instance, session
/// lifetime — module/global symbols) and <see cref="Frames.CallStackFrame"/> (one instance per
/// activation — a procedure's locals and parameters): the address bookkeeping is identical between
/// them, only the owning table's lifetime differs.
/// </summary>
internal sealed class SymbolAddressTable(ISessionStorage storage)
{
    private readonly Dictionary<SemanticId, MemoryAddress> _addressBySymbol = [];

    /// <summary>
    /// The addresses currently tracked by this table.
    /// </summary>
    public IReadOnlyCollection<MemoryAddress> Addresses => _addressBySymbol.Values;

    /// <summary>
    /// Gets the address reserved for <paramref name="symbol"/>, if any.
    /// </summary>
    public bool TryGetAddress(Symbol symbol, out MemoryAddress address)
        => _addressBySymbol.TryGetValue(symbol.SemanticId, out address);

    /// <summary>
    /// Reserves storage sized for <paramref name="value"/> and binds it to <paramref name="symbol"/>.
    /// A symbol already tracked here has its previous storage freed first, so re-allocating never
    /// leaks the old block or leaves it readable with a stale handle.
    /// </summary>
    /// <returns><c>false</c> if the underlying storage is exhausted.</returns>
    public bool TryAllocate(Symbol symbol, VBTypedValue value, out MemoryAddress address)
    {
        if (_addressBySymbol.TryGetValue(symbol.SemanticId, out var previous))
        {
            storage.TryDeallocate(previous);
        }

        // a variable of a scalar type (or a Variant holding one) is held as a payload, as a local is (Frames.CallStackFrame.CellFor); one of a module, in
        // address mode, in its slot (Memory.ModuleSlots).
        var cell = storage is Memory.SessionStorage { ModuleSlots: { } slots } && slots.TryCellOf(symbol, value, out var slot)
            ? slot!
            : Frames.CallStackFrame.CellFor(value);
        if (!storage.TryAllocate(value.Size, cell, out address))
        {
            _addressBySymbol.Remove(symbol.SemanticId);
            return false;
        }

        _addressBySymbol[symbol.SemanticId] = address;
        return true;
    }

    /// <summary>
    /// Reserves <paramref name="size"/> bytes of storage for a binding that already exists, and binds it to <paramref name="symbol"/>: the address is then
    /// another way to reach that very binding, as a variable that is given one only when something asks for it is.
    /// </summary>
    /// <returns><c>false</c> if the underlying storage is exhausted.</returns>
    public bool TryAllocate(Symbol symbol, int size, IBindingHandle binding, out MemoryAddress address)
    {
        if (!storage.TryAllocate(size, binding, out address))
        {
            return false;
        }

        _addressBySymbol[symbol.SemanticId] = address;
        return true;
    }

    /// <summary>
    /// Binds <paramref name="symbol"/> to an address that is already allocated, which this table frees from then on: a variable's cell that a second name
    /// for it was given an address for first (<see cref="Frames.CallStackFrame"/>, a <c>ByRef</c> parameter of a call the activation made).
    /// </summary>
    public void Adopt(Symbol symbol, MemoryAddress address) => _addressBySymbol[symbol.SemanticId] = address;

    /// <summary>
    /// A caller's <see cref="VBTypedValue.Handle"/> may be a cached, shared instance — a type's
    /// <c>DefaultValue</c> chiefly, reused by every caller that hasn't assigned that variable yet.
    /// Binding it here directly would let a write through THIS address mutate every other allocation
    /// that started from the same shared instance (both <see cref="ValueBindingHandle"/> and
    /// <see cref="ReferenceBindingHandle"/> mutate their value in place). A fresh handle of the same
    /// kind, wrapping the same (value-type) runtime value, gives each address its own independent,
    /// safely-mutable binding; a <see cref="ConstantBindingHandle"/> (or anything else that can never
    /// be mutated) is safe to share as-is.
    /// </summary>
    /// <remarks>
    /// A <see cref="VBArrayValue"/> is location-identified, not value-identified: its real storage is
    /// the element cells on the array object itself, which a scalar <c>IRuntimeValue</c> (an
    /// <c>int</c>, a <see cref="VBRuntimeReference"/>, …) has nowhere to hold. It gets its own fresh
    /// <see cref="ValueBindingHandle"/> boxing a <see cref="VBRuntimeArrayValue"/> around the array
    /// itself, so <see cref="RDCore.SDK.Model.Types.VBArrayType.CreateValue"/> can hand back the very
    /// same instance — cells intact — on every subsequent read. A <see cref="VBVariantValue"/> has the
    /// same problem one level up: its own wrapped <see cref="VBVariantValue.TypedValue"/> is a whole
    /// <c>VBTypedValue</c>, not a bare <c>IRuntimeValue</c> a scalar handle could hold, so it gets the
    /// same treatment, boxed as a fresh <see cref="VBRuntimeVariantValue"/>. A
    /// <see cref="VBUserDefinedTypeValue"/> is the third of the same kind: its real content is the field
    /// cells on the UDT itself, so it is boxed as a <see cref="VBRuntimeUserDefinedTypeValue"/> for
    /// <see cref="RDCore.SDK.Model.Types.VBUserDefinedType.CreateValue"/> to hand back intact — without
    /// which reading a UDT variable would return one with every field at its default, whatever had been
    /// assigned to it.
    /// </remarks>
    /// <summary>
    /// What a binding holds for <paramref name="value"/>: the runtime value a <see cref="VBTypedValue"/> that is identified by
    /// its location has to be boxed in, as <see cref="FreshBinding"/> does, so that reading the binding hands back the same instance.
    /// </summary>
    internal static IRuntimeValue BoxedValue(VBTypedValue value) => value switch
    {
        VBArrayValue array => new VBRuntimeValue<VBRuntimeArrayValue>(new VBRuntimeArrayValue(array)),
        VBUserDefinedTypeValue udt => new VBRuntimeValue<VBRuntimeUserDefinedTypeValue>(new VBRuntimeUserDefinedTypeValue(udt)),
        VBVariantValue variant => new VBRuntimeVariantValue(variant.TypedValue.TypeInfo.VarType(), variant.TypedValue),
        _ => value.Handle.Value,
    };

    // a record let to a cell that holds a record of its type is written into that record, where it is (VBUserDefinedTypeValue.TryLetFrom): a ByRef
    // parameter given one of its fields is bound to the field's cell (MS-VBAL §5.3.1.11). A record not known, or let to one that is not, is stored as it is.
    internal static bool TryLetRecordInPlace(IBindingHandle cell, VBTypedValue value)
        => value is VBUserDefinedTypeValue { IsIndeterminate: false } record && RecordLetInPlace(cell) is { } held && held.TryLetFrom(record);

    // the record a record let to cell is written into, where it is (TryLetRecordInPlace): none in a cell not known, or of a record not known.
    internal static VBUserDefinedTypeValue? RecordLetInPlace(IBindingHandle cell)
        => cell is not (IndeterminateBindingHandle or IKnowledgeBinding { IsKnown: false })
            && cell.Value is VBRuntimeValue<VBRuntimeUserDefinedTypeValue> { StoredValue.UserDefinedType: { IsIndeterminate: false } held } ? held : null;

    internal static IBindingHandle FreshBinding(VBTypedValue value)
    {
        var cell = FreshCell(value);

        // the cell is known unless the value it starts as is not: it holds the value assumed in its place, and can be assigned.
        if (value.IsIndeterminate && cell is IKnowledgeBinding knowledge)
        {
            knowledge.Forget();
        }

        return cell;
    }

    private static IBindingHandle FreshCell(VBTypedValue value) => value switch
    {
        VBArrayValue array => new Frames.AggregateCell(new VBRuntimeValue<VBRuntimeArrayValue>(new VBRuntimeArrayValue(array))),
        VBUserDefinedTypeValue udt => new Frames.AggregateCell(new VBRuntimeValue<VBRuntimeUserDefinedTypeValue>(new VBRuntimeUserDefinedTypeValue(udt))),
        VBVariantValue variant => new ValueBindingHandle(new VBRuntimeVariantValue(variant.TypedValue.TypeInfo.VarType(), variant.TypedValue)),
        _ => value.Handle switch
        {
            ValueBindingHandle => new ValueBindingHandle(value.Handle.Value),
            ReferenceBindingHandle => new ReferenceBindingHandle((VBRuntimeReference)value.Handle.Value),
            IndeterminateBindingHandle { Assumed: ReferenceBindingHandle } => new ReferenceBindingHandle((VBRuntimeReference)value.Handle.Value),
            IndeterminateBindingHandle => new ValueBindingHandle(value.Handle.Value),
            // a value read from a variable's payload cell is that variable's cell: the new one holds a copy of what it holds.
            Frames.ScalarCell => new ValueBindingHandle(value.Handle.Value),
            _ => value.Handle,
        }
    };

    /// <summary>
    /// Frees the storage bound to <paramref name="symbol"/> and removes the address mapping.
    /// </summary>
    public bool TryDeallocate(Symbol symbol)
        => _addressBySymbol.Remove(symbol.SemanticId, out var address) && storage.TryDeallocate(address);

    /// <summary>
    /// Removes the address mapping of <paramref name="symbol"/> without freeing its storage, which the caller frees: the name is another variable's from then on.
    /// </summary>
    /// <returns>The address it was bound to; none when it was bound to none.</returns>
    public MemoryAddress? Forget(Symbol symbol) => _addressBySymbol.Remove(symbol.SemanticId, out var address) ? address : null;

    /// <summary>
    /// Gets the <see cref="IBindingHandle"/> currently bound to <paramref name="symbol"/>.
    /// </summary>
    public IBindingHandle GetValue(Symbol symbol)
        => TryGetAddress(symbol, out var address) && storage.TryRead(address, out var handle)
            ? handle
            : throw new KeyNotFoundException($"No runtime binding exists yet for '{symbol.Uri}'.");

    /// <summary>
    /// Gets the <see cref="IBindingHandle"/> currently bound to <paramref name="symbol"/>, if any.
    /// </summary>
    public bool TryRead(Symbol symbol, [NotNullWhen(true)][MaybeNullWhen(false)] out IBindingHandle? value)
    {
        if (TryGetAddress(symbol, out var address))
        {
            return storage.TryRead(address, out value);
        }

        value = null;
        return false;
    }

    /// <summary>
    /// Frees every address this table tracks and clears the mapping.
    /// </summary>
    public void ReleaseAll()
    {
        foreach (var address in _addressBySymbol.Values)
        {
            storage.TryDeallocate(address);
        }

        _addressBySymbol.Clear();
    }
}
