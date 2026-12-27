using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution;

/// <summary>
/// The variable an element of a param array is (<strong>MS-VBAL §5.3.1.5</strong>), read as what it held where the argument is written: a later argument of
/// the call that assigns the variable does not change what the element reads.
/// </summary>
/// <remarks>
/// MS-VBA gives a variable declared as a class, and a fixed-length <c>String</c>, to a <c>ParamArray</c> of a standard module's procedure or of a library
/// function so (observed in Excel). What is assigned to the element is assigned to the variable, which the element then reads. The variable keeps what the
/// later argument assigned to it, unless the element is assigned.
/// </remarks>
internal sealed class KeptArgument : IKnowledgeBinding
{
    private readonly IKnowledgeBinding _variable;
    private IRuntimeValue? _kept;

    /// <summary>
    /// The variable, read as what it holds now.
    /// </summary>
    /// <param name="variable">The cell of the variable.</param>
    public KeptArgument(IKnowledgeBinding variable)
    {
        _variable = variable;
        _kept = variable.Value;
    }

    /// <summary>
    /// The cell of the variable, which holds what is written through this binding.
    /// </summary>
    public IBindingHandle Variable => _variable;

    /// <inheritdoc/>
    public IRuntimeValue Value => _kept ?? _variable.Value;

    /// <inheritdoc/>
    public bool IsKnown => _kept is not null || _variable.IsKnown;

    /// <inheritdoc/>
    public BindingCapabilities BindingCapabilities => _variable.BindingCapabilities;

    /// <inheritdoc/>
    public IRuntimeValue GetValue(IRuntimeSymbolResolver resolver) => Value;

    /// <inheritdoc/>
    public void SetValue(IRuntimeSymbolResolver resolver, IRuntimeValue value) => Store(value, isKnown: true);

    /// <inheritdoc/>
    public void Store(IRuntimeValue value, bool isKnown)
    {
        _kept = null;
        _variable.Store(value, isKnown);
    }

    /// <inheritdoc/>
    public void Forget()
    {
        _kept = null;
        _variable.Forget();
    }

    /// <inheritdoc/>
    public IRuntimeValue Invoke(IRuntimeSymbolResolver resolver, IRuntimeValue[] args) => throw new NotSupportedException();
}
