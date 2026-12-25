using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Execution.Frames;

/// <summary>
/// The cell of a record or an array variable, which knows the address it is bound at, as a <see cref="TextCell"/> does: a <c>ByRef</c> parameter given the
/// cell (a call compiled code makes directly) finds the variable's address by it, so the variable has one address whichever of its names is asked for it
/// first.
/// </summary>
internal sealed record class AggregateCell : ValueBindingHandle, IAddressedCell
{
    /// <summary>
    /// A cell holding <paramref name="value"/>.
    /// </summary>
    /// <param name="value">The record or the array the variable holds.</param>
    public AggregateCell(IRuntimeValue value)
        : base(value)
    {
    }

    // a copy is bound nowhere.
    private AggregateCell(AggregateCell original)
        : base(original)
    {
    }

    /// <inheritdoc/>
    public MemoryAddress? Address { get; set; }
}
