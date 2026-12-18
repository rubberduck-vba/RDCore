using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution;

/// <summary>
/// The field of a record that is a record itself, a <c>Variant</c> or an array, as a variable a <c>ByRef</c> parameter is a second name for (<strong>MS-VBAL §5.3.1.11</strong>):
/// what reads it reads what the field holds - the same record, whose own fields are written in place - and what assigns it replaces what the field holds.
/// </summary>
/// <remarks>
/// A field that is a record has no cell of its own, as a field of an intrinsic type does: the record it holds is the field. Nor is a <c>Variant</c>'s cell what reading the
/// field reads: the record holds the value. This is the cell either is given for as long as a call it is passed to runs (MVVM's
/// <c>ConnectToConnectionPoint Me, This.RefIID, ...</c>; <c>BumpV r.V</c>, observed in Excel). A field of any type given to an <c>As Any</c> parameter of a
/// <c>Declare</c> is given this cell too: the function is given the field where it is in the record (<c>DeclaredProcedureProvider</c>).
/// </remarks>
/// <param name="session">The session whose objects what the field holds are.</param>
/// <param name="record">The record whose field it is.</param>
/// <param name="index">The field's position in declaration order.</param>
/// <param name="fieldType">The type the field is declared as.</param>
internal sealed class RecordFieldBinding(IRuntimeSession session, VBUserDefinedTypeValue record, int index, VBType fieldType) : IBindingHandle
{
    /// <summary>
    /// Whether a field of <paramref name="fieldType"/> has no cell of its own that can be written, so a <c>ByRef</c> parameter is given this binding: the record
    /// holds a record, a <c>Variant</c>'s value or an array itself, and an array's handle is not one a procedure's <c>ReDim</c> or element write can reach.
    /// </summary>
    /// <param name="fieldType">The type the field is declared as.</param>
    internal static bool IsFor(VBType fieldType) => fieldType is VBUserDefinedType or VBVariantType or VBArrayType;

    /// <summary>
    /// The record whose field it is.
    /// </summary>
    public VBUserDefinedTypeValue Record => record;

    /// <summary>
    /// The field's position in declaration order.
    /// </summary>
    public int Index => index;

    /// <inheritdoc/>
    public IRuntimeValue Value => record.StoredFieldAt(index) is { } held ? SymbolAddressTable.BoxedValue(held) : fieldType.DefaultValue.RuntimeValue;

    /// <inheritdoc/>
    public BindingCapabilities BindingCapabilities => BindingCapabilities.GetValue | BindingCapabilities.SetValue;

    /// <inheritdoc/>
    public IRuntimeValue GetValue(IRuntimeSymbolResolver resolver) => Value;

    /// <inheritdoc/>
    public void SetValue(IRuntimeSymbolResolver resolver, IRuntimeValue value)
    {
        // the field holds what it is assigned, and what that holds is the field's now: what it held is let go of.
        var before = ObjectReferences.HeldInField(record, index);
        _ = record.TrySetFieldAt(index, fieldType.CreateValue(new ValueBindingHandle(value)));
        ObjectReferences.RebindField(session, record, index, before);
    }

    /// <inheritdoc/>
    public IRuntimeValue Invoke(IRuntimeSymbolResolver resolver, IRuntimeValue[] args) => throw new NotSupportedException();
}
