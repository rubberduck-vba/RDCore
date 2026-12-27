using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using System.Runtime.CompilerServices;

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

    /// <summary>
    /// Let-assigns the record <paramref name="source"/> holds to the record <paramref name="target"/> holds (MS-VBAL §5.4.3.8): a copy of it
    /// (MS-VBAL §5.5.1.2.8) written where the target's record is, as the interpreter lets a record to a variable or to an element of an array of records
    /// (<c>LetAssignmentEvaluator</c>): a <c>ByRef</c> parameter given one of its fields, and a <c>With</c> block of it, read what the copy wrote.
    /// </summary>
    /// <param name="target">The holder of the record assigned: the cell of a record variable, or of an element.</param>
    /// <param name="source">The holder of the record assigned from, the same record included.</param>
    /// <param name="counts">
    /// Whether the record's type can hold an object: the objects the target held before are let go of, and those it holds now counted, as the interpreter
    /// counts them (<c>ObjectReferences.Rebind</c>).
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the interpreter runs the statement: under an analysis, or when either holds no record, or a record or a cell not known.
    /// </returns>
    public bool TryLetRecord(object? target, object? source, bool counts)
        => !FailsAccessAtRandom() && _executor.Observation is null && TryLetRecordInCell(target, source, counts);

    // lets the record source holds to the record the cell target is or holds: the body of TryLetRecord, which the element overloads fall back to for
    // an element the array does not let in place.
    private bool TryLetRecordInCell(object? target, object? source, bool counts)
    {
        if ((target is RecordBytes bytes ? bytes.Cell : target) is not IBindingHandle cell || !cell.BindingCapabilities.HasFlag(BindingCapabilities.SetValue)
            || RecordOperations.RecordIn(source) is not VBUserDefinedTypeValue record)
        {
            return false;
        }

        var before = counts ? ObjectReferences.HeldIn(_session, cell) : ObjectReferences.Held.None;
        if (!SymbolAddressTable.TryLetRecordInPlace(cell, record))
        {
            return false;
        }

        if (counts)
        {
            ObjectReferences.Rebind(_session, cell, before);
        }

        return true;
    }

    /// <summary>
    /// Let-assigns the record <paramref name="source"/> holds to the element at <paramref name="index"/> of <paramref name="array"/>
    /// (MS-VBAL §5.4.3.8), as <see cref="TryLetRecord"/> lets one, of a type whose records hold no object: written where the element's record is, with no
    /// cell made of an element that has none (<see cref="VBArrayValue.TryLetRecordAt(int, VBUserDefinedTypeValue)"/>). An element the array does not let so
    /// (one not known, a record of another shape) is let through its cell, as <see cref="TryLetRecord"/> lets it.
    /// </summary>
    /// <param name="array">The array <see cref="ArrayOperations.HeldElement"/> found; none outside its dimension.</param>
    /// <param name="index">The flat index it found.</param>
    /// <param name="source">The holder of the record assigned from.</param>
    /// <returns><see langword="false"/> when the interpreter runs the statement, as <see cref="TryLetRecord"/> says.</returns>
    public bool TryLetRecordElement(object? array, int index, object? source)
        => !FailsAccessAtRandom() && _executor.Observation is null && array is VBArrayValue target
            && (RecordOperations.RecordIn(source) is VBUserDefinedTypeValue record && target.TryLetRecordAt(index, record)
                || TryLetRecordInCell(target.CellAt(index), source, counts: false));

    /// <summary>
    /// Let-assigns the record of the element at <paramref name="sourceIndex"/> of <paramref name="sourceArray"/> to the element at <paramref name="index"/>
    /// of <paramref name="array"/>, as <see cref="TryLetRecordElement(object?, int, object?)"/> lets a record, with no cell made of either element that has
    /// none (<see cref="VBArrayValue.TryLetRecordAt(int, VBArrayValue, int)"/>), or through their cells.
    /// </summary>
    /// <param name="array">The array of the element assigned, as <see cref="ArrayOperations.HeldElement"/> found it; none outside its dimension.</param>
    /// <param name="index">The flat index of the element assigned.</param>
    /// <param name="sourceArray">The array of the element assigned from, found the same way.</param>
    /// <param name="sourceIndex">The flat index of the element assigned from.</param>
    /// <returns><see langword="false"/> when the interpreter runs the statement, as <see cref="TryLetRecord"/> says.</returns>
    public bool TryLetRecordElement(object? array, int index, object? sourceArray, int sourceIndex)
        => !FailsAccessAtRandom() && _executor.Observation is null && array is VBArrayValue target && sourceArray is VBArrayValue from
            && (target.TryLetRecordAt(index, from, sourceIndex) || TryLetRecordInCell(target.CellAt(index), from.CellAt(sourceIndex), counts: false));

    /// <summary>
    /// Let-assigns the record of the element at <paramref name="sourceIndex"/> of <paramref name="sourceArray"/> to the record <paramref name="target"/>
    /// holds, as <see cref="TryLetRecord"/> lets one, of a type whose records hold no object, with no cell made of an element that has none
    /// (<see cref="VBUserDefinedTypeValue.TryLetFromElement"/>), or through the element's cell.
    /// </summary>
    /// <param name="target">The holder of the record assigned: the cell of a record variable.</param>
    /// <param name="sourceArray">The array of the element assigned from, as <see cref="ArrayOperations.HeldElement"/> found it; none outside its
    /// dimension.</param>
    /// <param name="sourceIndex">The flat index it found.</param>
    /// <returns><see langword="false"/> when the interpreter runs the statement, as <see cref="TryLetRecord"/> says.</returns>
    public bool TryLetRecordElement(object? target, object? sourceArray, int sourceIndex)
        => !FailsAccessAtRandom() && _executor.Observation is null && sourceArray is VBArrayValue from
            && ((target is RecordBytes bytes ? bytes.Cell : target) is IBindingHandle cell && cell.BindingCapabilities.HasFlag(BindingCapabilities.SetValue)
                    && SymbolAddressTable.RecordLetInPlace(cell) is { } held && held.TryLetFromElement(from, sourceIndex)
                || TryLetRecordInCell(target, from.CellAt(sourceIndex), counts: false));

    // the cell of the caller's variable each record and array parameter of an activation without a frame is a second name for (CompiledBody.AliasSlots), by
    // its number: given by the call (TakeAlias), and to the frame when it is made (MakeFrame), or at once when the frame is already made (a debugged run).
    // What it holds is the caller's: the activation lets go of nothing of it when it returns.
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

    /// <summary>
    /// Whether a call made directly can give the cell to a record or array parameter (<see cref="TakeAlias"/>): one whose address can be found, which is
    /// a variable's cell or the binding compiled code makes for an element of an array of records (<see cref="AliasOfElement"/>). A parameter
    /// given any other, the element's own cell included, is given its address, through the invoker.
    /// </summary>
    /// <param name="cell">The cell, as <see cref="RecordCellOf"/> or <see cref="ArrayCellOf"/> found it.</param>
    public static bool IsAliasCell(object? cell) => cell is IAddressedCell or IRecordElementBinding;

    /// <summary>
    /// The cell of the element at <paramref name="index"/> of <paramref name="array"/>, an array of records, which compiled code gives a record parameter
    /// passed by reference (MS-VBAL §5.3.1.11): a call made directly gives it the callee's activation (<see cref="TakeAlias"/>), one made through the
    /// invoker the callee's frame (<see cref="SetAliasReference"/>). The array is locked while the call runs (<see cref="LockArray"/>).
    /// </summary>
    /// <param name="array">The array <see cref="ArrayOperations.HeldElement"/> found.</param>
    /// <param name="index">The element's flat index.</param>
    /// <remarks>
    /// The cell is the array's binding of the element (<see cref="VBArrayValue.RecordElementAt"/>), which holds the element's record, valid for as long as
    /// the call runs since the array is locked meanwhile, and builds no boxed value while the callee reads and writes the record's fields. A frame made for
    /// the callee binds the parameter where the element is (<c>CallStackFrame.TryGiveAddress</c>): <c>VarPtr</c> of the parameter is <c>VarPtr</c> of the
    /// element.
    /// </remarks>
    /// <returns><see langword="null"/> when the interpreter makes the call: no call stack compiled code can lock an array on, or no record known.</returns>
    public object? AliasOfElement(object array, int index)
        => _stack is null || FailsAccessAtRandom() ? null : Unsafe.As<VBArrayValue>(array).RecordElementAt(index);

    /// <summary>
    /// Locks <paramref name="array"/> for the call compiled code is about to make, which is given an element of it by reference: a <c>ReDim</c> or an
    /// <c>Erase</c> of it, or an array assigned to it, raises error 10 until the callee has let go of what its variables hold, as the interpreter's callee
    /// locks it (MS-VBAL §5.4.3.3; <see cref="RuntimeCallStack.Lock"/>). The lock ends with the activation of a call made directly, which is on the
    /// stack already.
    /// </summary>
    /// <param name="array">The array <see cref="AliasOfElement"/> was given.</param>
    public void LockArray(object array) => _stack!.Lock(Unsafe.As<VBArrayValue>(array));

    /// <summary>
    /// Gives the record parameter at <paramref name="index"/> of the call compiled code is about to make through the invoker the cell of an element of an
    /// array (<see cref="AliasOfElement"/>), which the parameter's slot holds: the parameter is a second name for the element.
    /// </summary>
    /// <param name="index">The argument's position in the callee's parameter list.</param>
    /// <param name="cell">The element's cell.</param>
    public void SetAliasReference(int index, object cell) => SetReference(index, new CellReference(Unsafe.As<IBindingHandle>(cell)));

    /// <summary>
    /// The cell a record parameter given a record field by reference is a second name for (MS-VBAL §5.3.1.11): the one the field is held in, or, for a
    /// field its object holds as the bytes of the record, the cell made of them, which is the field's from then on.
    /// </summary>
    /// <param name="held">What holds the record field, as <see cref="FieldCellOf"/> found it.</param>
    /// <returns><see langword="null"/> when the field is held in no cell compiled code reads.</returns>
    public static object? AliasCellOf(object? held) => held is RecordBytes bytes ? bytes.Cell : held;

    /// <summary>
    /// Gives the <c>String</c>, record or array parameter at <paramref name="index"/> of the call compiled code is about to make through the invoker the
    /// cell of a variable that is not the activation's (a field of <c>Me</c>, a variable of a module, a <c>Static</c>), which the parameter's slot holds: the
    /// parameter is a second name for the variable (MS-VBAL §5.3.1.11), and has the address the variable has.
    /// </summary>
    /// <param name="index">The argument's position in the callee's parameter list.</param>
    /// <param name="cell">The cell of the variable, as <see cref="FieldCellOf"/> or <see cref="AliasCellOf"/> found it.</param>
    /// <returns><see langword="false"/> when the cell knows no address: the interpreter then makes the call.</returns>
    public bool SetFieldReference(int index, object? cell)
    {
        if (FailsAccessAtRandom() || cell is not IAddressedCell)
        {
            Array.Clear(_references);
            return false;
        }

        SetAliasReference(index, cell);
        return true;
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
