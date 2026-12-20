using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;

namespace RDCore.Runtime.Execution.Memory;

/// <summary>
/// The slots of the variables of the modules of a session in address mode (<see cref="SessionStorage.GivesProcessAddresses"/>): each module's variables of
/// a scalar type in one <see cref="NativeSlab"/>, a slot of <see cref="SlotCell.SlotWidth"/> bytes each, in the order the session's table lists them. The
/// session owns them: a variable keeps its slot, and its address, for as long as the session lives, a variable that starts again (an edit, a reset) in
/// the same slot.
/// </summary>
/// <remarks>
/// The slabs are freed when the session is let go of (the finalizer), or by <see cref="Dispose"/>: no cell of them is used after. A variable the table did
/// not have when the session was composed, and a <c>Static</c> local, have no slot: they are held as outside address mode.
/// </remarks>
internal sealed class ModuleSlots : IDisposable
{
    private readonly Dictionary<SemanticId, (Uri Module, int Offset)> _offsets = [];
    private readonly Dictionary<Uri, int> _counts = [];
    private readonly Dictionary<Uri, NativeSlab> _slabs = [];
    private bool _disposed;

    /// <summary>
    /// The slots of <paramref name="variables"/>, the module-level symbols of the session: the variables of a module or global scope among them get one.
    /// </summary>
    public ModuleSlots(IEnumerable<Symbol> variables)
    {
        foreach (var variable in variables)
        {
            if (variable is ITypedSymbol { ResolvedType: { } type } && variable.ScopeKind is ScopeKind.Module or ScopeKind.Global
                && variable.Kind is SymbolKindExt.Field or SymbolKindExt.Variable && ScalarPayload.IsScalar(type)
                && variable.ParentUri is { } module && !_offsets.ContainsKey(variable.SemanticId))
            {
                _counts.TryGetValue(module, out var count);
                _offsets[variable.SemanticId] = (module, count * SlotWidth);
                _counts[module] = count + 1;
            }
        }
    }

    private const int SlotWidth = SlotCell.SlotWidth;

    /// <summary>
    /// Whether <paramref name="variable"/> has a slot.
    /// </summary>
    public bool HasSlot(Symbol variable) => _offsets.ContainsKey(variable.SemanticId);

    /// <summary>
    /// The cell of <paramref name="variable"/> in its slot, holding <paramref name="value"/>.
    /// </summary>
    /// <returns><see langword="false"/> when the variable has no slot, or the value is none of its type's (<see cref="SlotCell.TryCreate"/>).</returns>
    public bool TryCellOf(Symbol variable, VBTypedValue value, out SlotCell? cell)
    {
        cell = null;
        return _offsets.TryGetValue(variable.SemanticId, out var slot) && !value.IsIndeterminate
            && SlotCell.TryCreate(() => SlabOf(slot.Module), slot.Offset, ((ITypedSymbol)variable).ResolvedType, value.RuntimeValue, out cell);
    }

    private NativeSlab SlabOf(Uri module)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_slabs.TryGetValue(module, out var slab))
        {
            _slabs[module] = slab = new NativeSlab(_counts[module] * SlotWidth);
        }

        return slab;
    }

    /// <summary>
    /// The slabs of the modules one of whose variables was given its cell.
    /// </summary>
    internal IReadOnlyCollection<NativeSlab> Slabs => _slabs.Values;

    /// <summary>
    /// Frees every slab: the cells they gave are not to be read or written after.
    /// </summary>
    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    ~ModuleSlots() => Free();

    private void Free()
    {
        _disposed = true;
        foreach (var slab in _slabs.Values)
        {
            slab.Dispose();
        }
    }
}
