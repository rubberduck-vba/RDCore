using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Diagnostics.CodeAnalysis;

namespace RDCore.Runtime.Execution;

/// <summary>
/// A live object instance: the activation record of one <c>New</c>-created object. Each instance field its class module declares is held in a slot of
/// its own, numbered by the class's layout (<see cref="ObjectLayout"/>), as <see cref="Frames.CallStackFrame"/> holds a procedure's locals: this is
/// what gives two instances of the same class module independent bindings for the "same" declared field. A field holds its initial value until its binding
/// is asked for (<see cref="TryResolve(Symbol, out IBindingHandle?)"/>), and is given an address in the <see cref="ISessionStorage"/> the session's
/// module/global symbols and call-stack frames use only when one is asked for (<see cref="TryGetAddress"/>).
/// </summary>
/// <remarks>
/// Given the table its class is declared in, the instance is an instance of the class as it is declared now: a class module defined again while the object
/// lives - an edit made while the program waits - gives it the members the class has now.
/// </remarks>
public sealed class ObjectInstance : IObjectInstance
{
    private readonly VBRuntimeObjectId _objectId;
    private readonly ObjectLayout _layout;

    // the slots of the layout's fields, then one for each field or Static local declared on the object since it was created (Push), whose numbers _added
    // keeps. A slot is empty while its field holds what every object's starts as (ObjectLayout.StartOf); then it holds, in turn, the field's own initial
    // value, its bytes (RecordBytes) or its cell, and the address it was given (Placed) from then on.
    private object?[] _slots;
    private Added? _added;

    // the outermost activation that runs a member on the object without being counted among its holders; none when there is none. It is counted once nothing
    // else holds the object (RuntimeSession.ReleaseReference).
    internal Compiled.CompiledActivation? Lent { get; set; }

    // what was declared on the object since it was created: few objects have any.
    private sealed class Added
    {
        public readonly Dictionary<SemanticId, (int Slot, int Size)> Slots = [];
        public List<Symbol>? Fields;
        public List<Symbol>? StaticLocals;
    }

    // a field that was given an address, where its binding is read from then on.
    private sealed class Placed(MemoryAddress address)
    {
        public MemoryAddress Address { get; } = address;
    }

    /// <summary>
    /// An instance with no field: each is declared on it with <see cref="Push"/>.
    /// </summary>
    /// <param name="objectId">The identity of the object.</param>
    /// <param name="classModule">Its class.</param>
    /// <param name="storage">The storage a field is given an address in.</param>
    public ObjectInstance(VBRuntimeObjectId objectId, VBClassModuleSymbol classModule, ISessionStorage storage)
        : this(objectId, new ObjectLayout(classModule, storage, table: null, [], static field => ((ITypedSymbol)field).ResolvedType.DefaultValue))
    {
    }

    // an instance of the class of the layout, each of whose fields holds what it starts as.
    internal ObjectInstance(VBRuntimeObjectId objectId, ObjectLayout layout)
    {
        _objectId = objectId;
        _layout = layout;
        _slots = layout.NewSlots();
    }

    public VBRuntimeObjectId ObjectId => _objectId;

    // a class the table does not declare (the library's, a late-bound server's) is the one the object was created as. The class the table declares is
    // looked up again only after the table changes (SymbolTable.Version): a member is called on an object far more often than a module is defined.
    public VBClassModuleSymbol ClassModule => Declared.Class;

    // what its class is now (ClassTraits).
    internal ClassTraits Traits => Declared.Traits;

    // the objects of a layout are of one class, which each finds at a version as the first found it. The version is read before the class is, so a class found
    // while another thread changes the table has the number from before the change, and is found again.
    internal DeclaredClass Declared
    {
        get
        {
            var table = _layout.Table;
            if (_layout.Declared is { } known && (table is null || known.Version == table.Version))
            {
                return known;
            }

            var version = table?.Version ?? 0;
            var created = _layout.Created;
            var found = table is not null && table.TryGet(created, created.ScopeKind, out var current) && current is VBClassModuleSymbol declared ? declared : created;
            return _layout.Declared = new DeclaredClass(version, found, ClassTraits.Of(found));
        }
    }

    // the class the layout's table declared, at a version, kept together so a thread that reads them while another replaces them reads them as one; and the
    // types its objects are known to be of (SetCoercionRuntimeSemantics.IsObjectOf), which go with it when the table changes.
    internal sealed class DeclaredClass(int version, VBClassModuleSymbol classModule, ClassTraits traits)
    {
        private const int Places = 8;

        // the types last accepted, searched in order; _next goes round them. Two threads that write at once can lose one, which is asked about again.
        private VBType?[]? _accepted;
        private int _next;

        public int Version { get; } = version;

        public VBClassModuleSymbol Class { get; } = classModule;

        public ClassTraits Traits { get; } = traits;

        // by reference: record equality compares what the types hold, at a cost, and only the type asked about is known to be accepted.
        public bool Accepts(VBType type)
        {
            if (_accepted is { } accepted)
            {
                foreach (var known in accepted)
                {
                    if (ReferenceEquals(known, type))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public void Accept(VBType type)
        {
            var next = _next;
            (_accepted ??= new VBType?[Places])[next] = type;
            _next = (next + 1) % Places;
        }
    }

    /// <summary>
    /// Whether none of the object's variables, the <c>Static</c> locals of its members included, can hold an object: it lets go of nothing as it is destroyed.
    /// </summary>
    internal bool HoldsNoObject => _layout.HoldsNoObject
        && (_added is not { } added || ObjectReferences.HoldNoObject(added.Fields ?? []) && ObjectReferences.HoldNoObject(added.StaticLocals ?? []));

    /// <inheritdoc/>
    public IReadOnlyCollection<Symbol> StaticLocals => (IReadOnlyCollection<Symbol>?)_added?.StaticLocals ?? [];

    /// <inheritdoc/>
    public IReadOnlyList<Symbol> Fields => (IReadOnlyList<Symbol>?)_added?.Fields ?? _layout.Fields;

    /// <inheritdoc/>
    public void Push(Symbol field, VBTypedValue value)
    {
        if (TryGetSlot(field, out _))
        {
            throw new InvalidOperationException($"'{field.Uri}' is already declared on this instance.");
        }

        var (before, slot) = (_slots, _slots.Length);
        Array.Resize(ref _slots, slot + 1);
        Array.Clear(before);
        _slots[slot] = value;
        var added = _added ??= new();
        added.Slots[field.SemanticId] = (slot, value.Size);
        if (field is VBLocalVariableSymbol { IsStatic: true })
        {
            (added.StaticLocals ??= []).Add(field);
        }
        else
        {
            (added.Fields ??= [.. _layout.Fields]).Add(field);
        }
    }

    /// <summary>
    /// Whether the object holds <paramref name="local"/>, a <c>Static</c> of one of its class's members, given storage by a call of it.
    /// </summary>
    /// <param name="local">The <c>Static</c>.</param>
    internal bool HoldsStatic(Symbol local) => _added?.StaticLocals is { } held && held.Exists(one => one.SemanticId == local.SemanticId);

    /// <summary>
    /// Lets go of <paramref name="local"/>, a <c>Static</c> of one of its class's members whose edited definition declares it as another type, or no longer
    /// declares it: what it holds is let go of, its storage is freed, and the member's next call on the object gives it storage again.
    /// </summary>
    /// <param name="local">The <c>Static</c>.</param>
    /// <param name="letGo">What lets go of what it holds.</param>
    /// <returns>Whether the object held it.</returns>
    internal bool ForgetStatic(Symbol local, Action<IBindingHandle>? letGo)
    {
        var index = _added?.StaticLocals?.FindIndex(held => held.SemanticId == local.SemanticId) ?? -1;
        if (index < 0 || !TryGetSlot(local, out var slot))
        {
            return false;
        }

        if (letGo is not null && TryGetBinding(local, out var cell))
        {
            letGo(cell);
        }

        Free(_slots[slot]);
        _slots[slot] = null;
        _ = _added!.Slots.Remove(local.SemanticId);
        _added.StaticLocals!.RemoveAt(index);
        return true;
    }

    /// <inheritdoc/>
    public IBindingHandle GetValue(Symbol field)
        => TryResolve(field, out var value) ? value : throw new KeyNotFoundException($"No runtime binding exists yet for '{field.Uri}'.");

    /// <inheritdoc/>
    public bool TryResolve(Symbol field, [NotNullWhen(true)][MaybeNullWhen(false)] out IBindingHandle? value)
    {
        value = null;
        return TryGetSlot(field, out var slot) && TryResolveSlot(slot, out value);
    }

    /// <inheritdoc/>
    public bool TryResolve(int field, [NotNullWhen(true)][MaybeNullWhen(false)] out IBindingHandle? value)
    {
        value = null;
        var fields = Fields;
        if ((uint)field >= (uint)fields.Count)
        {
            return false;
        }

        // a field of the layout is held in the slot of its number; one declared since, in the slot Push gave it.
        return field < _layout.Fields.Length
            ? field < _slots.Length && TryResolveSlot(field, out value)
            : TryGetSlot(fields[field], out var slot) && TryResolveSlot(slot, out value);
    }

    /// <summary>
    /// The layout the object's fields are held by, when <paramref name="field"/> is one of them, and the number of its slot there: the same for every
    /// object of the layout.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <param name="slot">The number of its slot.</param>
    /// <returns><see langword="null"/> for a field declared on the object since it was made (<see cref="Push"/>), which no layout numbers.</returns>
    internal ObjectLayout? LayoutHolding(Symbol field, out int slot) => _layout.TryGetSlot(field, out slot) ? _layout : null;

    /// <summary>
    /// The binding of the field in <paramref name="slot"/> of <paramref name="layout"/> (<see cref="LayoutHolding"/>), found with no lookup of the field.
    /// </summary>
    /// <param name="layout">The layout the slot is numbered in.</param>
    /// <param name="slot">The number of the slot.</param>
    /// <param name="value">The binding, as <see cref="TryResolve(Symbol, out IBindingHandle?)"/> finds it.</param>
    /// <returns><see langword="false"/> when the object is of another layout, or was destroyed.</returns>
    internal bool TryResolve(ObjectLayout layout, int slot, [NotNullWhen(true)][MaybeNullWhen(false)] out IBindingHandle? value)
    {
        value = null;
        return ReferenceEquals(layout, _layout) && (uint)slot < (uint)_slots.Length && TryResolveSlot(slot, out value);
    }

    /// <inheritdoc/>
    public bool TryGetBinding(Symbol field, [NotNullWhen(true)][MaybeNullWhen(false)] out IBindingHandle? value)
    {
        value = null;
        return TryGetSlot(field, out var slot) && _slots[slot] is not (null or VBTypedValue or RecordBytes { IsMade: false }) && TryResolveSlot(slot, out value);
    }

    /// <summary>
    /// What the slot of the field numbered <paramref name="field"/> among <see cref="Fields"/> holds that compiled code reads and writes it in: a record's
    /// bytes, while nothing asked for the record, or the cell made for the field the first time its binding was asked for, which the slot holds from then on.
    /// </summary>
    /// <param name="field">The number of the field.</param>
    /// <returns>
    /// <see langword="null"/> when the slot holds neither: the field was given an address, holds what it starts as, or was declared since the object was
    /// made. Its binding is then asked for (<see cref="TryResolve(int, out IBindingHandle?)"/>).
    /// </returns>
    internal object? HeldCellOf(int field)
    {
        if ((uint)field >= (uint)_slots.Length || field >= _layout.Fields.Length)
        {
            return null;
        }

        ref var held = ref _slots[field];
        if (held is null && _layout.StartOf(field).Record is { } start)
        {
            held = new RecordBytes(start);
        }

        return held is RecordBytes or Frames.ScalarCell or IBindingHandle ? held : null;
    }

    /// <summary>
    /// Whether the slot of the field numbered <paramref name="field"/> still holds <paramref name="held"/>, what <see cref="HeldCellOf"/> gave for it. The
    /// cell compiled code found from it is then still the field's cell.
    /// </summary>
    /// <param name="field">The number of the field.</param>
    /// <param name="held">What <see cref="HeldCellOf"/> gave.</param>
    /// <returns><see langword="true"/> when the slot holds that same object.</returns>
    internal bool StillHolds(int field, object held) => (uint)field < (uint)_slots.Length && ReferenceEquals(_slots[field], held);

    /// <summary>
    /// The slots <see cref="StillHolds"/> looks in, for what looks in them without keeping the object: they are emptied when it is destroyed
    /// (<see cref="ReleaseAll"/>), and when it has others (<see cref="Push"/>), so they then hold no field's cell.
    /// </summary>
    internal object?[] Slots => _slots;

    // the binding of the field in slot: the cell it holds, made the first time it is asked for, or what is bound at the address it was given.
    private bool TryResolveSlot(int slot, [NotNullWhen(true)] out IBindingHandle? value)
    {
        if (_slots[slot] is Placed placed)
        {
            return _layout.Storage.TryRead(placed.Address, out value);
        }

        value = CellOf(slot);
        return true;
    }

    // the cell of a field that was given no address, which it holds from then on: a field of a scalar type (or a Variant holding one) is held as a payload,
    // as a local is (Frames.CallStackFrame.CellFor), which the code of the class evaluates its fields on.
    private IBindingHandle CellOf(int slot)
    {
        ref var held = ref _slots[slot];
        if (held is IBindingHandle known)
        {
            return known;
        }

        var cell = held switch
        {
            VBTypedValue initial => Frames.CallStackFrame.CellFor(initial),
            RecordBytes bytes => bytes.Cell,
            _ when _layout.StartOf(slot) is { Shared: { } shared } => Frames.CallStackFrame.CellFor(shared),
            _ => new RecordBytes(_layout.StartOf(slot).Record!).Cell,
        };
        held = cell;
        return cell;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A field is given its address the first time one is asked for, and keeps it for as long as the object lives. A field whose cell a <c>ByRef</c>
    /// parameter of a call was asked the address of first has that address, which is its own from then on: <c>VarPtr</c> of a <c>ByRef</c> parameter is
    /// its variable's (<strong>MS-VBA</strong>).
    /// </remarks>
    public bool TryGetAddress(Symbol field, out MemoryAddress address)
    {
        address = default;
        if (!TryGetSlot(field, out var slot))
        {
            return false;
        }

        if (_slots[slot] is Placed placed)
        {
            address = placed.Address;
            return true;
        }

        // the cell is bound at its address, and read there from then on: something other than a cell may be bound at an address (a POKE rebinds one that is
        // not a cell), which a slot that held the cell would not see.
        var cell = CellOf(slot);
        if (cell is Frames.IAddressedCell { Address: { } bound })
        {
            address = bound;
        }
        else if (!_layout.Storage.TryAllocate(slot < _layout.Fields.Length ? _layout.StartOf(slot).Size : _added!.Slots[field.SemanticId].Size, cell, out address))
        {
            return false;
        }

        _slots[slot] = new Placed(address);
        return true;
    }

    /// <summary>
    /// Frees the address every field of the instance was given (<see cref="TryGetAddress"/>), each holding its binding again: the next address asked for is
    /// a new one, in native memory, when the session enters address mode after a program it ran was given such addresses
    /// (<see cref="Memory.SessionStorage.GivesProcessAddresses"/>).
    /// </summary>
    internal void ForgetAddresses()
    {
        for (var slot = 0; slot < _slots.Length; slot++)
        {
            if (_slots[slot] is Placed placed)
            {
                _slots[slot] = _layout.Storage.TryRead(placed.Address, out var bound) ? bound : null;
                _ = _layout.Storage.TryDeallocate(placed.Address);
            }
            else if (GivenCellOf(_slots[slot]) is { Address: { } given })
            {
                _ = _layout.Storage.TryDeallocate(given);
            }
        }
    }

    /// <summary>
    /// Frees every field this instance allocated. Called once the instance's reference count reaches
    /// zero and <see cref="ISessionObjects.TryRemoveObject"/> succeeds — an instance is never partially
    /// torn down.
    /// </summary>
    public void ReleaseAll()
    {
        foreach (var held in _slots)
        {
            Free(held);
        }

        Array.Clear(_slots);
        _slots = [];
        _added?.Slots.Clear();
    }

    // a field is found by its number in the layout, or among those declared since; a slot of a layout is the object's only while it holds its fields
    // (ReleaseAll).
    private bool TryGetSlot(Symbol field, out int slot)
    {
        if (!_layout.TryGetSlot(field, out slot))
        {
            if (_added is not { } added || !added.Slots.TryGetValue(field.SemanticId, out var found))
            {
                return false;
            }

            slot = found.Slot;
        }

        return slot < _slots.Length;
    }

    // the address a field was given: by the object, or by a ByRef parameter of a call that was given the field's cell and asked for its address. A field
    // whose cell nothing asked for was given none.
    private void Free(object? held)
    {
        if (held is Placed placed)
        {
            _ = _layout.Storage.TryDeallocate(placed.Address);
        }
        else if (GivenCellOf(held) is { Address: { } given })
        {
            _ = _layout.Storage.TryDeallocate(given);
        }
    }

    // the cell of a field a call can have been given: the one its slot holds, or the one made of a record's bytes, which the slot still holds as those.
    private static Frames.IAddressedCell? GivenCellOf(object? held)
        => (held is RecordBytes { IsMade: true } bytes ? bytes.Cell : held) as Frames.IAddressedCell;
}
