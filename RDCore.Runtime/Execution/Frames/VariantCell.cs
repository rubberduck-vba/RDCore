using RDCore.Runtime.Compiled;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution.Frames;

/// <summary>
/// The cell of a <c>Variant</c> variable that holds a value of a scalar type as a payload: what an expression evaluated on payloads reads
/// and writes, the payload's type being the Variant's subtype - and anything else (<c>Empty</c>, <c>Null</c>, a <c>String</c>, an object, an array,
/// <c>Missing</c>) as the runtime value it is.
/// </summary>
/// <remarks>
/// It is a cell like any other to whatever reads it as one: <see cref="Value"/> is the <see cref="VBRuntimeVariantValue"/> of the payload, made once for
/// each payload written, and a value stored as a runtime value is read back as that very value.
/// </remarks>
internal sealed class VariantCell : ICopyableBinding
{
    private IRuntimeValue? _boxed;
    private ScalarPayload _payload;
    private bool _hasPayload;

    // the subtype of what the cell holds, found by the first read after a write and kept until the next one: Unset after a write, Ask when it is not
    // the cell's to say (an object, an array, a record). Every write resets it, so no read answers for a value the cell no longer holds.
    private const VBVarType Unset = (VBVarType)(-2);
    private const VBVarType Ask = (VBVarType)(-1);
    private VBVarType _subtype = Unset;

    private VariantCell()
    {
    }

    /// <summary>
    /// A cell for <paramref name="value"/>, if it is a Variant's runtime value.
    /// </summary>
    /// <param name="type">The declared type of the variable, which is <c>Variant</c> for there to be a cell.</param>
    /// <param name="value">What it holds to begin with.</param>
    /// <param name="cell">The cell.</param>
    public static bool TryCreate(VBType type, IRuntimeValue value, out VariantCell? cell)
    {
        cell = null;
        if (type is not VBVariantType || value is not VBRuntimeVariantValue)
        {
            return false;
        }

        cell = new VariantCell();
        cell.Store(value, isKnown: true);
        return true;
    }

    /// <summary>
    /// A Variant cell holding <paramref name="payload"/>: a known value of the payload's type, as a Let of it to a Variant makes it hold (MS-VBAL
    /// §5.5.1.2.12) - what a Variant parameter passed a scalar by value starts as.
    /// </summary>
    public static VariantCell Of(ScalarPayload payload)
    {
        var cell = new VariantCell();
        cell.Write(payload);
        return cell;
    }

    /// <summary>
    /// A Variant cell holding <paramref name="value"/>, known, made after a look at what the value holds. <see cref="OfEmpty"/> makes the cell of
    /// <c>Empty</c> without that look.
    /// </summary>
    public static VariantCell Of(VBRuntimeVariantValue value)
    {
        var cell = new VariantCell();
        cell.Store(value, isKnown: true);
        return cell;
    }

    /// <summary>
    /// A Variant cell holding <paramref name="empty"/>, a Variant's <c>Empty</c>, known: the cell <see cref="Of(VBRuntimeVariantValue)"/> makes of it,
    /// without its look at the value. Every cell that holds <c>Empty</c> has no payload and counts no object. Each element of a <c>Variant</c> array
    /// starts as one.
    /// </summary>
    /// <param name="empty">The runtime value of a Variant that holds <c>Empty</c>, which the cell holds as it is.</param>
    public static VariantCell OfEmpty(VBRuntimeVariantValue empty) => new() { _boxed = empty, _subtype = VBVarType.VBEmpty };

    // a copy of an element of an array that is assigned is a Variant's cell too, holding a copy of what this one holds: an array or a
    // record it holds is copied with it, as DataValues.CopyCell copies any cell's value; a payload as it is.
    public IBindingHandle Copy()
    {
        var copy = new VariantCell();
        if (_hasPayload)
        {
            copy.Write(_payload);
            copy.IsKnown = IsKnown;
        }
        else
        {
            copy.Store(DataValues.CopyRuntimeValue(Value), IsKnown);
        }

        return copy;
    }

    /// <inheritdoc/>
    public bool IsKnown { get; private set; } = true;

    /// <inheritdoc/>
    public IRuntimeValue Value => _boxed ??= Box(_payload);

    /// <inheritdoc/>
    public BindingCapabilities BindingCapabilities => BindingCapabilities.GetValue | BindingCapabilities.SetValue;

    /// <summary>
    /// The payload, when the Variant holds one and its value is known: of the Variant's subtype.
    /// </summary>
    public bool TryRead(out ScalarPayload payload)
    {
        payload = _payload;
        return _hasPayload && IsKnown;
    }

    /// <summary>
    /// The subtype of what the Variant holds, as the standard library's <c>VarType</c> says it, when it is the cell's to say: a known value of a scalar
    /// type, <c>Empty</c>, <c>Null</c>, a <c>String</c> or an error (<c>Missing</c> among them), held in the Variant or in a Variant it holds.
    /// </summary>
    /// <param name="subtype">The subtype.</param>
    /// <returns><see langword="false"/> of anything else, and of a value that is not known: the standard library answers.</returns>
    public bool TryGetSubtype(out VBVarType subtype)
    {
        var found = _subtype;
        if (found == Unset)
        {
            found = _subtype = FindSubtype();
        }

        subtype = found;
        return IsKnown && found != Ask;
    }

    private VBVarType FindSubtype()
    {
        if (_hasPayload)
        {
            return _payload.Kind is { } kind ? VariantOperations.PayloadSubtypes[(int)kind] : Ask;
        }

        return Value is VBRuntimeVariantValue { WrappedValue: var wrapped } && VariantOperations.SubtypeOfHeld(wrapped) is { } held ? held : Ask;
    }

    /// <summary>
    /// Whether what the Variant holds is nothing an object is counted for (<see cref="ObjectReferences"/>): a payload, <c>Empty</c>, <c>Null</c>, a
    /// <c>String</c>. A payload is written over it as it is; over an object, an array or a record, the boxed assignment lets go of what it held.
    /// </summary>
    public bool HoldsNoObject { get; private set; } = true;

    /// <summary>
    /// Writes a payload: the Variant holds a value of the payload's type (a Let to a Variant keeps the value's type, MS-VBAL §5.5.1.2.12), known, and boxed
    /// when it is read as a value. A <c>LongPtr</c> is held as the type it is an alias of (<see cref="IntrinsicVBTypes.AliasedTypeOf"/>).
    /// </summary>
    public void Write(ScalarPayload payload) => WriteHeld(payload.HeldByAVariant());

    /// <summary>
    /// Writes a payload of a type a <c>Variant</c> holds (<see cref="ScalarPayload.HeldByAVariant"/>) as it is, as <see cref="Write"/> does once it
    /// has applied the alias of a <c>LongPtr</c>. Compiled code writes this way: none of its kinds (<c>ScalarKinds.TypeOf</c>) is a <c>LongPtr</c>.
    /// </summary>
    /// <param name="payload">The payload, of a type a <c>Variant</c> holds.</param>
    public void WriteHeld(ScalarPayload payload)
    {
        _payload = payload;
        _hasPayload = true;
        _boxed = null;
        _subtype = Unset;
        IsKnown = true;
        HoldsNoObject = true;
    }

    /// <inheritdoc/>
    public void Store(IRuntimeValue value, bool isKnown)
    {
        _boxed = value;
        _subtype = Unset;
        _hasPayload = TryPayloadOf(value, out _payload);
        IsKnown = isKnown;
        HoldsNoObject = _hasPayload || value is VBRuntimeVariantValue { WrappedValue: var held } && !ObjectReferences.CanHoldAnObject(held.TypeInfo);
    }

    /// <inheritdoc/>
    public void Forget() => IsKnown = false;

    /// <inheritdoc/>
    public IRuntimeValue GetValue(IRuntimeSymbolResolver resolver) => Value;

    /// <inheritdoc/>
    public void SetValue(IRuntimeSymbolResolver resolver, IRuntimeValue value) => Store(value, isKnown: true);

    /// <inheritdoc/>
    public IRuntimeValue Invoke(IRuntimeSymbolResolver resolver, IRuntimeValue[] args) => throw new NotSupportedException();

    // what a Variant holds, when it is a known value of a scalar type.
    private static bool TryPayloadOf(IRuntimeValue value, out ScalarPayload payload)
    {
        payload = default;
        return value is VBRuntimeVariantValue { WrappedValue: { IsIndeterminate: false } held }
            && ScalarPayload.IsScalar(held.TypeInfo)
            && ScalarPayload.TryOf(held.TypeInfo, held.RuntimeValue, out payload);
    }

    private static VBRuntimeVariantValue Box(ScalarPayload payload) => Holding(payload.Type, payload.Box());

    /// <summary>
    /// The runtime value of a Variant that holds <paramref name="value"/>, a value of <paramref name="type"/>: what a Let of it to a Variant makes, the
    /// value keeping its type (MS-VBAL §5.5.1.2.12), a <c>LongPtr</c> the type it is an alias of (<see cref="IntrinsicVBTypes.AliasedTypeOf"/>).
    /// </summary>
    public static VBRuntimeVariantValue Holding(VBType type, IRuntimeValue value)
    {
        var held = IntrinsicVBTypes.AliasedTypeOf(type);
        return new(held.VarType(), held.CreateValue(new ValueBindingHandle(value)));
    }
}
