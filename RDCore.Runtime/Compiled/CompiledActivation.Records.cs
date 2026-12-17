using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Values.Bindings;

namespace RDCore.Runtime.Compiled;

public sealed partial class CompiledActivation
{
    /// <summary>
    /// The cell the frame holds the record parameter or variable in <paramref name="slot"/> in: the holder compiled code finds the record
    /// in, and its fields (<see cref="RecordOperations"/>), for as long as the interpreter runs nothing of the activation. A parameter, which a record always
    /// is passed by reference (MS-VBAL §5.3.1.11), is in the cell of its caller's variable, as a <c>Variant</c>'s is (<see cref="VariantCellOf"/>): the one
    /// a call made directly gave an activation without a frame (<see cref="TakeAlias"/>).
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when the frame holds it in no cell: compiled code reads nothing of it, and the interpreter runs each statement that does.
    /// </returns>
    public object? RecordCellOf(int slot)
    {
        if (TryGetAlias(slot, out var given))
        {
            return given;
        }

        var frame = Frame;
        return (frame.TryGetSlotCell(slot, out var cell) || frame.TryResolve(_body.SlotSymbols[slot], out cell)) && cell is IBindingHandle handle ? handle : null;
    }

    // the cell of the caller's variable each record and array parameter of an activation without a frame is a second name for (CompiledBody.AliasSlots), by
    // its number: given by the call (TakeAlias), and to the frame when it is made (MakeFrame), or at once when the call gives it to a frame already made (a debugged run). What it holds is the caller's: the activation lets go of nothing
    // of it when it returns.
    private readonly IBindingHandle?[] _aliases;

    /// <summary>
    /// Gives the record or array parameter in <paramref name="slot"/> of a call compiled code makes directly (<see cref="EnterDirectly"/>) the cell of the
    /// caller's variable, which the parameter is a second name for (MS-VBAL §5.3.1.11): a field or an element the callee writes, or an array it
    /// <c>ReDim</c>s, is the variable's after the call.
    /// </summary>
    /// <param name="slot">The parameter's slot (<see cref="CompiledCallee.AliasSlots"/>).</param>
    /// <param name="cell">The cell of the caller's variable, as <see cref="RecordCellOf"/> or <see cref="ArrayCellOf"/> found it.</param>
    public void TakeAlias(int slot, object cell)
    {
        _aliases[Array.IndexOf(_body.AliasSlots, slot)] = (IBindingHandle)cell;

        // a debugged run makes the callee's frame as the call is made (EnterDirectly), before its caller gives the cell: nobody else gives it to the frame then.
        if (_frame is { } frame)
        {
            GiveAliases(frame);
        }
    }

    // the cell the call gave the record or array parameter in slot, in an activation without a frame.
    private bool TryGetAlias(int slot, out IBindingHandle? cell)
    {
        cell = _frame is null ? TryGetGivenAlias(slot) : null;
        return cell is not null;
    }

    // the cell the call gave the record or array parameter in slot, with or without a frame; null when the slot holds another kind of value, or the call
    // gave it none.
    private IBindingHandle? TryGetGivenAlias(int slot) => Array.IndexOf(_body.AliasSlots, slot) is >= 0 and var number ? _aliases[number] : null;

    // the frame given the cell of each record and array parameter, as it is made (MakeFrame): the parameter is a second name for the caller's variable there.
    private void GiveAliases(CallStackFrame frame)
    {
        for (var number = 0; number < _aliases.Length; number++)
        {
            var slot = _body.AliasSlots[number];
            if (_aliases[number] is { } cell && !frame.IsSlotFilled(slot))
            {
                frame.PushAlias(_body.SlotSymbols[slot], cell, slot);
            }
        }
    }
}
