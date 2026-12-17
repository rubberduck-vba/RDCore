using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution;

// what the objects of a class share (ObjectInstance): the instance fields one is made with, in the order the class declares them, the number of the slot each
// is held in, and what each starts as. Found once for each class and version of the session's table (SessionSymbols.LayoutOf), as a procedure's locals are
// numbered once for each definition of it (FrameLayout).
internal sealed class ObjectLayout
{
    private readonly Dictionary<SemanticId, int> _slots;
    private readonly FieldStart[] _starts;
    private readonly Func<Symbol, VBTypedValue> _defaults;

    public ObjectLayout(VBClassModuleSymbol created, ISessionStorage storage, SymbolTable? table, Symbol[] fields, Func<Symbol, VBTypedValue> defaults)
    {
        (Created, Storage, Table, Fields, _defaults) = (created, storage, table, fields, defaults);
        _slots = new(fields.Length);
        _starts = new FieldStart[fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            if (!_slots.TryAdd(fields[i].SemanticId, i))
            {
                throw new InvalidOperationException($"'{fields[i].Uri}' is already declared on this instance.");
            }

            _starts[i] = FieldStart.Of(defaults(fields[i]));
            MakesEach |= _starts[i].Shared is null && _starts[i].Record is null;
        }

        HoldsNoObject = ObjectReferences.HoldNoObject(fields);
    }

    // the class the objects were created as, the storage a field is given an address in, and the table the class is declared in, if any.
    public VBClassModuleSymbol Created { get; }

    public ISessionStorage Storage { get; }

    public SymbolTable? Table { get; }

    public Symbol[] Fields { get; }

    // whether no field can hold an object, or anything that holds one: an object of the class lets go of nothing as it is destroyed.
    public bool HoldsNoObject { get; }

    // the class the objects of the layout found they are of, at a version of the table (ObjectInstance.ClassModule).
    public ObjectInstance.DeclaredClass? Declared { get; set; }

    public bool TryGetSlot(Symbol field, out int slot) => _slots.TryGetValue(field.SemanticId, out slot);

    public ref readonly FieldStart StartOf(int slot) => ref _starts[slot];

    // the slots of a new object, each empty while the field holds what every object's starts as (StartOf); a field whose initial value each object has its
    // own of is given it now.
    public object?[] NewSlots()
    {
        if (Fields.Length == 0)
        {
            return [];
        }

        var slots = new object?[Fields.Length];
        for (var i = 0; MakesEach && i < slots.Length; i++)
        {
            if (_starts[i].Shared is null && _starts[i].Record is null)
            {
                slots[i] = _defaults(Fields[i]);
            }
        }

        return slots;
    }

    private bool MakesEach { get; set; }

    // what a field starts as: a value every object's starts as, which nothing changes in place, since the field's cell is its own; or a record, which each
    // object's field holds a copy of once something asks for it (RecordBytes); or neither, an array, which each object has one of from the start.
    // Size: what the field is given an address for.
    internal readonly record struct FieldStart(VBTypedValue? Shared, VBUserDefinedTypeValue? Record, int Size)
    {
        public static FieldStart Of(VBTypedValue value) => value switch
        {
            VBUserDefinedTypeValue { IsIndeterminate: false } record => new(null, record, value.Size),
            VBUserDefinedTypeValue or VBArrayValue => new(null, null, value.Size),
            _ => new(value, null, value.Size),
        };
    }
}
