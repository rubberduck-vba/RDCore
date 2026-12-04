using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Values.Bindings;

namespace RDCore.Runtime.Compiled;

// the arrays of an activation, held in the cells its frame holds them in.
public sealed partial class CompiledActivation
{
    /// <summary>
    /// The cell the frame holds the array parameter or variable in <paramref name="slot"/> in: what compiled code finds an element in
    /// (<see cref="ArrayOperations"/>), for as long as the interpreter runs nothing of the activation. A parameter is in its caller's variable's cell, as a
    /// <c>Variant</c>'s is (<see cref="VariantCellOf"/>): the one a call made directly gave an activation without a frame (<see cref="TakeAlias"/>). A
    /// <c>ReDim</c> stores the array it makes in the same cell.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when the frame holds it in no cell of a value: compiled code finds no element in it, and the interpreter runs each statement that
    /// reads or writes one.
    /// </returns>
    public object? ArrayCellOf(int slot)
    {
        if (TryGetAlias(slot, out var given))
        {
            return given as ValueBindingHandle;
        }

        var frame = Frame;
        return (frame.TryGetSlotCell(slot, out var cell) || frame.TryResolve(_body.SlotSymbols[slot], out cell)) && cell is ValueBindingHandle handle ? handle : null;
    }
}
