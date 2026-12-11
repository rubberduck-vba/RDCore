using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution;

/// <summary>
/// A place given by reference to a <c>Declare</c> that is inside a variable it is not the whole of: a field of a record that is a field or an element
/// itself (<c>r.P.Y</c>, <c>a(0).Y</c>, <c>.Y</c> in <c>With r.P</c>), given to <c>As Any</c>, or an element of a fixed-size array field (<c>r.Data(3)</c>).
/// MS-VBA gives the function the place where it is in the variable, so what it writes past the place is the variable's (<c>DeclaredProcedureProvider</c>).
/// The place is read and written as itself.
/// </summary>
/// <param name="place">The place's own binding: a <see cref="RecordFieldBinding"/>, or the element's cell.</param>
/// <param name="outermost">
/// The variable the place is in: the record or the array it holds.
/// </param>
internal sealed class PlaceInVariableBinding(IBindingHandle place, object outermost) : IBindingHandle
{
    /// <summary>
    /// The place's own binding.
    /// </summary>
    public IBindingHandle Place => place;

    /// <summary>
    /// The variable the place is in.
    /// </summary>
    public object Outermost => outermost;

    /// <inheritdoc/>
    public IRuntimeValue Value => place.Value;

    /// <inheritdoc/>
    public BindingCapabilities BindingCapabilities => place.BindingCapabilities;

    /// <inheritdoc/>
    public IRuntimeValue GetValue(IRuntimeSymbolResolver resolver) => place.GetValue(resolver);

    /// <inheritdoc/>
    public void SetValue(IRuntimeSymbolResolver resolver, IRuntimeValue value) => place.SetValue(resolver, value);

    /// <inheritdoc/>
    public IRuntimeValue Invoke(IRuntimeSymbolResolver resolver, IRuntimeValue[] args) => place.Invoke(resolver, args);
}
