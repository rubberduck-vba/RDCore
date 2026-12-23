using RDCore.Runtime.Compiled;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution.Frames;

/// <summary>
/// The cell of a variable of a scalar type (<c>Byte</c>, <c>Integer</c>, <c>Long</c>, <c>LongLong</c>, <c>LongPtr</c>, <c>Single</c>, <c>Double</c>,
/// <c>Boolean</c>, <c>Currency</c> or <c>Date</c>) that holds its value as a payload rather than a boxed runtime value: what an expression
/// evaluated on payloads reads and writes, without making a value of it.
/// </summary>
/// <remarks>
/// <para>
/// It is a cell like any other to whatever reads it as one: <see cref="Value"/> boxes the payload, once for each value written, and a value stored as a
/// runtime value is read back as that very value.
/// </para>
/// <para>
/// A value it cannot hold as a payload - one of another representation than its type's - is held as it is, and the payload is not valid until a payload
/// is written again: <see cref="TryRead"/> says so.
/// </para>
/// </remarks>
internal sealed class ScalarCell : ICopyableBinding, IAddressedCell
{
    private IRuntimeValue? _boxed;
    private ScalarPayload _payload;
    private bool _hasPayload;

    private ScalarCell(VBType type) => Type = ScalarKinds.SharedOf(type);

    /// <summary>
    /// A cell for <paramref name="value"/>, if its type is one a payload holds.
    /// </summary>
    /// <param name="type">The declared type of the variable.</param>
    /// <param name="value">What it holds to begin with.</param>
    /// <param name="cell">The cell.</param>
    public static bool TryCreate(VBType type, IRuntimeValue value, out ScalarCell? cell)
    {
        cell = null;
        if (!ScalarPayload.IsScalar(type))
        {
            return false;
        }

        cell = new ScalarCell(type);
        cell.Store(value, isKnown: true);
        return true;
    }

    /// <summary>
    /// A cell holding <paramref name="payload"/>, of the type of its value (<see cref="Type"/>): a known value, boxed when it is first read as one.
    /// </summary>
    public static ScalarCell Of(ScalarPayload payload)
    {
        var cell = new ScalarCell(payload.Type);
        cell.Write(payload with { Type = cell.Type });
        return cell;
    }

    // a copy of an element of an array that is assigned is a payload cell too: a scalar is immutable, so the boxed value, if any, is shared.
    public IBindingHandle Copy()
        => new ScalarCell(Type) { _boxed = _boxed, _payload = _payload, _hasPayload = _hasPayload, IsKnown = IsKnown };

    /// <summary>
    /// The type of the values the variable holds, which its payload is of: its declared type, or, of a variable declared <c>As LongPtr</c>, the type that is
    /// an alias of (<strong>MS-VBAL §2.2</strong>, <see cref="ScalarKinds.SharedOf"/>).
    /// </summary>
    public VBType Type { get; }

    /// <summary>
    /// The address the cell is bound at in the session's memory (<see cref="Memory.SessionStorage"/>), if it is: what a second name for its variable -
    /// a <c>ByRef</c> parameter given the cell (<see cref="CellReference"/>) - finds the variable's address by. A copy is bound nowhere.
    /// </summary>
    public RDCore.SDK.Runtime.Shared.MemoryAddress? Address { get; set; }

    /// <summary>
    /// Whether compiled code made the cell of a value given to a parameter passed by reference (MS-VBAL §5.3.1.11), a value that is no variable of
    /// the caller's. The activation the cell is given to takes it as its own and clears the flag, as the interpreter's callee owns the cell it makes
    /// of such a value.
    /// </summary>
    public bool IsGivenValue { get; set; }

    /// <inheritdoc/>
    public bool IsKnown { get; private set; } = true;

    /// <inheritdoc/>
    public IRuntimeValue Value => _boxed ??= _payload.Box();

    /// <inheritdoc/>
    public BindingCapabilities BindingCapabilities => BindingCapabilities.GetValue | BindingCapabilities.SetValue;

    /// <summary>
    /// The payload, when the cell holds one and its value is known.
    /// </summary>
    public bool TryRead(out ScalarPayload payload)
    {
        payload = _payload;
        return _hasPayload && IsKnown;
    }

    /// <summary>
    /// Writes a payload of the cell's type: the value is known, and is boxed when it is read as a value.
    /// </summary>
    public void Write(ScalarPayload payload)
    {
        _payload = payload;
        _hasPayload = true;
        _boxed = null;
        IsKnown = true;
    }

    /// <inheritdoc/>
    public void Store(IRuntimeValue value, bool isKnown)
    {
        _boxed = value;
        _hasPayload = ScalarPayload.TryOf(Type, value, out _payload);
        IsKnown = isKnown;
    }

    /// <inheritdoc/>
    public void Forget() => IsKnown = false;

    /// <inheritdoc/>
    public IRuntimeValue GetValue(IRuntimeSymbolResolver resolver) => Value;

    /// <inheritdoc/>
    public void SetValue(IRuntimeSymbolResolver resolver, IRuntimeValue value) => Store(value, isKnown: true);

    /// <inheritdoc/>
    public IRuntimeValue Invoke(IRuntimeSymbolResolver resolver, IRuntimeValue[] args) => throw new NotSupportedException();
}

/// <summary>
/// A value of a scalar type, as the payload of a <see cref="ScalarCell"/> or of an expression evaluated on payloads: an integer type in
/// <see cref="Integral"/> - a <c>Boolean</c> as its -1 or 0, a <c>Currency</c> as its ten-thousandths - and a floating-point one in <see cref="Floating"/>,
/// a <c>Date</c> as its serial.
/// </summary>
/// <param name="Type">The type of the value: <c>Byte</c>, <c>Integer</c>, <c>Long</c>, <c>LongLong</c>, <c>LongPtr</c>, <c>Single</c>, <c>Double</c>,
/// <c>Boolean</c>, <c>Currency</c> or <c>Date</c>.</param>
/// <param name="Integral">The value of an integer type, of a <c>Boolean</c>, or of a <c>Currency</c> scaled by 10,000.</param>
/// <param name="Floating">The value of a floating-point type, or the serial of a <c>Date</c>.</param>
internal readonly record struct ScalarPayload(VBType Type, long Integral, double Floating)
{
    /// <summary>
    /// The kind of <see cref="Type"/> (<see cref="ScalarKinds.Of"/>): what an operation on payloads is chosen by. <see langword="null"/> of a type that is
    /// not a scalar type, of which no payload is ever read.
    /// </summary>
    /// <remarks>
    /// It is found when it is read, not kept: a payload is made far more often than its kind is read, and is copied by value.
    /// </remarks>
    public ScalarKind? Kind => ScalarKinds.Of(Type);

    /// <summary>What a <c>Currency</c> is scaled by, to be held in <see cref="Integral"/>.</summary>
    public const long CurrencyScale = 10000;

    /// <summary>
    /// Whether a value of <paramref name="type"/> is held as a payload. A <c>LongPtr</c> is: it is the integer type it is an alias of (MS-VBAL §2.2), which
    /// the session's environment decides when the declaration is resolved.
    /// </summary>
    public static bool IsScalar(VBType type)
        => type is VBByteType or VBIntegerType or VBLongType or VBLongLongType or VBSingleType or VBDoubleType or VBBooleanType or VBCurrencyType or VBDateType
            or VBLongPtrType_x64 or VBLongPtrType_x86;

    /// <summary>
    /// The payload as a <c>Variant</c> holds it: of the type <see cref="IntrinsicVBTypes.AliasedTypeOf"/> gives of its type,
    /// the type a <c>LongPtr</c> is an alias of (MS-VBAL §2.2).
    /// </summary>
    /// <remarks>
    /// A payload of the shared instance of a type is held as it is, which nearly every one is: only another is looked at any further.
    /// </remarks>
    public ScalarPayload HeldByAVariant() => ScalarKinds.OfShared(Type) is null && Kind is (ScalarKind.Long or ScalarKind.LongLong)
        ? this with { Type = IntrinsicVBTypes.AliasedTypeOf(Type) }
        : this;

    /// <summary>Whether the value is held in <see cref="Integral"/>: one of the integer types, a <c>Boolean</c> or a <c>Currency</c>.</summary>
    public bool IsIntegral => ScalarKinds.IsIntegral(Type);

    /// <summary>
    /// The payload of <paramref name="type"/> an element of an array of <c>Variant</c>s holds in place (<see cref="VBArrayValue.TryReadVariantAt"/>).
    /// </summary>
    public static ScalarPayload OfBits(VBType type, long bits)
        => ScalarKinds.IsIntegral(type) ? new(type, bits, 0) : new(type, 0, BitConverter.Int64BitsToDouble(bits));

    /// <summary>
    /// The value as an array of <c>Variant</c>s holds it in place (<see cref="VBArrayValue.TryWriteVariantAt"/>).
    /// </summary>
    public long Bits => IsIntegral ? Integral : BitConverter.DoubleToInt64Bits(Floating);

    /// <summary>Whether the value is not zero: what it is let-coerced to a <c>Boolean</c> as (MS-VBAL §5.5.1.2.2, §5.5.1.2.3).</summary>
    public bool IsTrue => IsIntegral ? Integral != 0 : Floating != 0;

    /// <summary>
    /// The type of the payload of an element of <paramref name="array"/> held as bytes (<see cref="VBArrayValue.ElementEncoding"/>): the element type, an
    /// enumeration's being <c>Long</c> (MS-VBAL §5.2.3.4) and a <c>LongPtr</c>'s the type it is an alias of (§2.2); <see langword="null"/> when the
    /// elements are held in cells.
    /// </summary>
    public static VBType? ElementTypeOf(VBArrayValue array)
        => array.ElementEncoding == RecordFieldEncoding.None ? null : ScalarKinds.SharedOf(VBEnumType.AsDeclaredType(array.ItemType));

    /// <summary>
    /// The payload of the element at <paramref name="flatIndex"/> of <paramref name="array"/>, held as bytes, read where the array holds it: no cell is
    /// made of the element.
    /// </summary>
    /// <returns><see langword="false"/> when the elements are held in cells, or there is no element at the index.</returns>
    public static bool TryOfElement(VBArrayValue array, int flatIndex, out ScalarPayload payload)
    {
        if (ElementTypeOf(array) is { } type && array.TryReadElementAt(flatIndex, array.ElementEncoding, out var integral, out var floating))
        {
            payload = new ScalarPayload(type, integral, floating);
            return true;
        }

        payload = default;
        return false;
    }

    /// <summary>
    /// Let-assigns the payload, of the element type (<see cref="ElementTypeOf"/>), to the element at <paramref name="flatIndex"/> of
    /// <paramref name="array"/>, held as bytes, where the array holds it: a cell made of the element reads it.
    /// </summary>
    /// <returns><see langword="false"/> when the elements are held in cells, or there is no element at the index.</returns>
    public bool TryWriteElement(VBArrayValue array, int flatIndex) => array.TryWriteElementAt(flatIndex, array.ElementEncoding, Integral, Floating);

    /// <summary>
    /// The payload of <paramref name="value"/>, a runtime value of <paramref name="type"/>.
    /// </summary>
    /// <returns><see langword="false"/> when the value is not of the representation of the type.</returns>
    public static bool TryOf(VBType type, IRuntimeValue value, out ScalarPayload payload)
    {
        payload = (type, value) switch
        {
            (VBByteType, VBRuntimeValue<byte> b) => new(type, b.Value, 0),
            (VBIntegerType, VBRuntimeValue<short> i) => new(type, i.Value, 0),
            (VBLongType, VBRuntimeValue<int> l) => new(type, l.Value, 0),
            (VBLongLongType, VBRuntimeValue<long> ll) => new(type, ll.Value, 0),
            (VBSingleType, VBRuntimeValue<float> s) => new(type, 0, s.Value),
            (VBDoubleType, VBRuntimeValue<double> d) => new(type, 0, d.Value),
            (VBBooleanType, VBRuntimeBooleanValue b) => new(type, b.StoredValue, 0),
            (VBCurrencyType, VBRuntimeValue<VBRuntimeCurrencyValue> c) => new(type, c.Value.StoredValue, 0),
            (VBDateType, VBRuntimeValue<double> d) => new(type, 0, d.Value),
            (VBLongPtrType_x64, VBRuntimeValue<long> p) => new(type, p.Value, 0),
            (VBLongPtrType_x86, VBRuntimeValue<int> p) => new(type, p.Value, 0),
            _ => default,
        };

        return payload.Type is not null;
    }

    /// <summary>
    /// The payload of an integer of <paramref name="type"/>, if it is in its range.
    /// </summary>
    public static bool TryIntegral(VBType type, long value, out ScalarPayload payload)
    {
        payload = new(type, value, 0);
        return type switch
        {
            VBByteType => value is >= byte.MinValue and <= byte.MaxValue,
            VBIntegerType => value is >= short.MinValue and <= short.MaxValue,
            VBLongType or VBLongPtrType_x86 => value is >= int.MinValue and <= int.MaxValue,
            VBLongLongType or VBLongPtrType_x64 => true,
            VBBooleanType => value is 0 or -1,
            _ => false,
        };
    }

    /// <summary>The <c>Boolean</c> payload of <paramref name="value"/>.</summary>
    public static ScalarPayload OfBoolean(bool value) => new(VBBooleanType.TypeInfo, value ? -1 : 0, 0);

    /// <summary>The <c>Currency</c> payload of a value scaled by <see cref="CurrencyScale"/>, which any <c>long</c> is.</summary>
    public static ScalarPayload OfCurrency(long scaled) => new(VBCurrencyType.TypeInfo, scaled, 0);

    /// <summary>The runtime value the payload is the value of.</summary>
    public IRuntimeValue Box() => Type switch
    {
        VBByteType => new VBRuntimeValue<byte>((byte)Integral),
        VBIntegerType => new VBRuntimeValue<short>((short)Integral),
        VBLongType or VBLongPtrType_x86 => new VBRuntimeValue<int>((int)Integral),
        VBLongLongType or VBLongPtrType_x64 => new VBRuntimeValue<long>(Integral),
        VBSingleType => new VBRuntimeValue<float>((float)Floating),
        VBBooleanType => new VBRuntimeBooleanValue((short)Integral),
        VBCurrencyType => new VBRuntimeValue<VBRuntimeCurrencyValue>(new VBRuntimeCurrencyValue(Integral)),
        // a Double, or the serial of a Date.
        _ => new VBRuntimeValue<double>(Floating),
    };

    /// <summary>
    /// The value of <see cref="Type"/> the payload is: a <c>LongPtr</c> of the environment's width, made from the integer it is, as
    /// <see cref="DeclaredValues"/> makes one.
    /// </summary>
    public VBTypedValue Typed() => Type switch
    {
        VBLongPtrType_x86 => new VBLongPtrValue((int)Integral),
        VBLongPtrType_x64 => new VBLongPtrValue(Integral),
        _ => Type.CreateValue(new ValueBindingHandle(Box())),
    };
}
