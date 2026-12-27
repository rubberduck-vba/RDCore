using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a With block.
public sealed partial class CompiledActivation
{
    /// <summary>
    /// The <c>With</c> statement of the block opened at <paramref name="opener"/> of the object held in <paramref name="cell"/> (MS-VBAL §5.4.2.21), as the
    /// interpreter runs it (<c>ProcedureExecutor.ExecuteWith</c>): the block's object is the reference the cell held, which a <c>Set</c> of the variable
    /// it was read from inside the block does not change, and the block holds it until its <c>End With</c>, wherever the program jumps meanwhile. An
    /// activation without a frame holds it in a cell of its own, which its frame is given if it is given one.
    /// </summary>
    /// <param name="opener">The offset of the <c>With</c> statement.</param>
    /// <param name="cell">The cell of the object variable, or of the object field, the call or the <c>New</c> the statement reads.</param>
    /// <param name="makesObject">
    /// Whether the cell is the one of an object variable declared <c>As New</c>, which the interpreter reads while it holds <c>Nothing</c>: reading it
    /// makes the object the variable is given (MS-VBAL §5.2.3.1.4).
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the interpreter runs the statement: under a debugger or an analysis, a cell that holds no reference compiled code reads,
    /// one of a variable declared <c>As New</c> that holds <c>Nothing</c>, or a block opened again before its <c>End With</c> whose letting go of what it
    /// held would destroy an object, whose <c>Terminate</c> is the interpreter's to run (MS-VBAL §5.3.1.10).
    /// </returns>
    public bool TryWith(int opener, object? cell, bool makesObject)
    {
        if (FailsAccessAtRandom() || _executor.Observation is not null || _halt.Gate is not null || !ObjectOperations.TryRead(cell, out var instance)
            || makesObject && instance.Equals(VBObjectValue.Nothing.Value))
        {
            return false;
        }

        if (_frame is null && OpenBlockAt(opener) < 0)
        {
            OpenBlock(opener, ObjectOperations.ReferenceIn(cell)!);
            return true;
        }

        var frame = Frame;
        if (frame.BlockHolderOf(opener) is { } held && Destroys(ObjectReferences.HeldIn(_session, held)))
        {
            return false;
        }

        var target = instance.Equals(VBObjectValue.Nothing.Value) ? VBObjectValue.Nothing : new VBObjectValue(instance);
        ProcedureExecutor.OpenBlock(_session, frame, opener, target);
        return true;
    }

    /// <summary>
    /// The <c>With</c> statement of the block opened at <paramref name="opener"/> of a record a variable of the activation holds, or of a field of it that is
    /// a record (MS-VBAL §5.4.2.21), as the interpreter runs it (<c>ProcedureExecutor.ExecuteWith</c>): the block's state is the record itself, in
    /// <paramref name="block"/>, whose fields a statement of the block the interpreter runs writes in place. Compiled code reads and writes the fields of
    /// the subject, which is that record. An activation without a frame keeps the state, which its frame is given if it is given one.
    /// </summary>
    /// <param name="opener">The offset of the <c>With</c> statement.</param>
    /// <param name="record">The record the block is of.</param>
    /// <param name="block">The record the variable holds, which <paramref name="record"/> is, or is a field of.</param>
    /// <returns>
    /// <see langword="false"/> when the interpreter runs the statement: under a debugger or an analysis, or when the variable holds no record.
    /// </returns>
    public bool TryWithRecord(int opener, object? record, object? block)
    {
        if (!DefersRecordBlock(record))
        {
            return false;
        }

        OpenRecordBlock(opener, record, block);
        return true;
    }

    /// <summary>
    /// Whether the <c>With</c> statement of a block of <paramref name="record"/>, a record a variable of the activation holds or a field of it that is a
    /// record, leaves the block unopened until the interpreter is given the activation inside it (<see cref="OpenRecordBlock"/>): compiled code reads and
    /// writes the fields of the subject, and a record block holds nothing to let go of, so the block's state is needed only by a statement of the block the
    /// interpreter runs, or by a debugger that shows the frame.
    /// </summary>
    /// <param name="record">The record the block is of.</param>
    /// <returns>
    /// <see langword="false"/> when <see cref="TryWithRecord"/> opens it now: under a debugger or an analysis, or when the variable holds no record.
    /// </returns>
    public bool DefersRecordBlock(object? record)
        => !FailsAccessAtRandom() && _executor.Observation is null && _halt.Gate is null && record is VBUserDefinedTypeValue;

    /// <summary>
    /// Opens the block of <paramref name="record"/> at <paramref name="opener"/>, whose <c>With</c> statement compiled code ran without opening it
    /// (<see cref="DefersRecordBlock"/>), as <see cref="TryWithRecord"/> opens one: before the interpreter is given the activation, which may run a statement
    /// of the block, or show the frame.
    /// </summary>
    /// <param name="opener">The offset of the <c>With</c> statement.</param>
    /// <param name="record">The record the block is of; nothing is opened when it is none.</param>
    /// <param name="block">The record the variable holds, which <paramref name="record"/> is, or is a field of.</param>
    public void OpenRecordBlock(int opener, object? record, object? block)
    {
        if (record is not VBUserDefinedTypeValue target)
        {
            return;
        }

        if (_frame is null && OpenBlockAt(opener) < 0)
        {
            MakeRoomForBlock();
            _blockRecords[_blocksOpen] = (target, block);
            _blockOpeners[_blocksOpen++] = opener;
            return;
        }

        ProcedureExecutor.OpenBlock(_session, Frame, opener, target, block);
    }

    /// <summary>
    /// The <c>With</c> statement of the block opened at <paramref name="opener"/> of an element of an array of records an array variable holds
    /// (MS-VBAL §5.4.2.21), as the interpreter runs it (<c>ProcedureExecutor.ExecuteWith</c>): the block's state is the element itself, in the block of the
    /// array, whose fields a statement of the block the interpreter runs writes in place; and the block locks the array until its <c>End With</c>, or until
    /// the activation returns (<c>CallStackFrame.LocksArray</c>), which only a frame does: an activation without one is given it now.
    /// </summary>
    /// <param name="opener">The offset of the <c>With</c> statement.</param>
    /// <param name="record">The element, found at the subscripts the statement evaluated (<see cref="ElementRecord"/>).</param>
    /// <param name="array">The array the element is in.</param>
    /// <returns>
    /// <see langword="false"/> when the interpreter runs the statement: under a debugger or an analysis, or when the element holds no record.
    /// </returns>
    public bool TryWithElement(int opener, object? record, object array)
    {
        if (!DefersRecordBlock(record))
        {
            return false;
        }

        OpenElementBlock(opener, record, array);
        return true;
    }

    /// <summary>
    /// The record of an element of an array of records, which a <c>With</c> block of it holds: the element itself, whose fields are written in place.
    /// </summary>
    /// <param name="array">The array <see cref="ArrayOperations.HeldElement"/> found.</param>
    /// <param name="index">The flat index it found.</param>
    /// <returns><see langword="null"/> when the element holds no record.</returns>
    public static VBUserDefinedTypeValue? ElementRecord(object array, int index)
        => RecordOperations.RecordIn(((VBArrayValue)array).CellAt(index)) as VBUserDefinedTypeValue;

    /// <summary>
    /// Whether the <c>With</c> statement of a block of an element of an array of records leaves the block unopened, as <see cref="DefersRecordBlock"/>
    /// says of a variable's. The array is then locked by nothing, so the block is opened (<see cref="OpenElementBlock"/>) before anything that can run the
    /// program's code, and not only before the interpreter is given the activation. One the frame holds already, left by a jump with no
    /// <c>End With</c>, is opened again now: it holds the element it was left on, and its lock.
    /// </summary>
    /// <param name="opener">The offset of the <c>With</c> statement.</param>
    /// <param name="record">The element's record.</param>
    /// <returns><see langword="false"/> when <see cref="TryWithElement"/> opens it now.</returns>
    public bool DefersElementBlock(int opener, object? record)
        => DefersRecordBlock(record) && (_frame is not { } frame || !frame.TryGetBlockState(opener, out _));

    /// <summary>
    /// Opens the block of <paramref name="record"/>, an element of <paramref name="array"/>, at <paramref name="opener"/>, as the interpreter opens it: the
    /// frame, which the activation is given now if it has none, holds the record and locks the array (MS-VBAL §5.4.2.21).
    /// </summary>
    /// <param name="opener">The offset of the <c>With</c> statement.</param>
    /// <param name="record">The record the block is of; nothing is opened when it is none.</param>
    /// <param name="array">The array the record is an element of, as the <c>With</c> found it.</param>
    public void OpenElementBlock(int opener, object? record, object array)
    {
        if (record is VBUserDefinedTypeValue target)
        {
            var locked = (VBArrayValue)array;
            ProcedureExecutor.OpenBlock(_session, Frame, opener, target, locked, [locked]);
        }
    }

    /// <summary>
    /// The record of a record block opened in the frame (MS-VBAL §5.4.2.21; an element of an array of records, or a field path through one), by the
    /// interpreter's <c>With</c> or by <see cref="OpenElementBlock"/>: the block's state, which is the element itself, whose fields compiled code reads and
    /// writes in the block.
    /// </summary>
    /// <param name="holder">The block's holder, numbered <c>~opener</c> from the offset of its <c>With</c> statement.</param>
    /// <returns>
    /// <see langword="null"/> when the block is not open: compiled code reads nothing of it, and the interpreter runs each statement that does.
    /// </returns>
    public object? RecordOfBlock(int holder)
        => _frame is { } frame && frame.TryGetBlockState(~holder, out var target) ? target as VBUserDefinedTypeValue : null;

    /// <summary>
    /// The <c>End With</c> of the block opened at <paramref name="opener"/> (MS-VBAL §5.4.2.21), as the interpreter runs it: the block has no object from
    /// here on, which a jump back into it finds, and what it held is let go of.
    /// </summary>
    /// <param name="opener">The offset of the <c>With</c> statement of the block.</param>
    /// <returns>
    /// <see langword="false"/> when the interpreter runs the statement: under a debugger, or when letting go of what the block held would destroy an object,
    /// whose <c>Terminate</c> is the interpreter's to run (MS-VBAL §5.3.1.10).
    /// </returns>
    public bool TryEndWith(int opener)
    {
        if (FailsAccessAtRandom() || _executor.Observation is not null)
        {
            return false;
        }

        // without a frame, a block the activation did not open holds nothing, as the frame's would hold nothing; the block opened last is ended in its cell.
        if (_frame is null && OpenBlockAt(opener) is var at && (at < 0 || at == _blocksOpen - 1))
        {
            if (at < 0)
            {
                return true;
            }

            // a record block holds nothing to let go of.
            if (_blockRecords[at] is not null)
            {
                _blockRecords[at] = null;
                _blocksOpen--;
                return true;
            }

            var cell = _blockCells[at]!;
            if (Destroys(ObjectReferences.HeldIn(_session, cell)))
            {
                return false;
            }

            _blocksOpen--;
            LetGoOf(cell);
            return true;
        }

        var frame = Frame;
        if (frame.BlockHolderOf(opener) is { } holder && Destroys(ObjectReferences.HeldIn(_session, holder)))
        {
            return false;
        }

        ProcedureExecutor.EndBlock(_session, frame, opener);

        return true;
    }

    // the With blocks an activation without a frame opened, in the order it opened them: the offset of each block's With statement, and the cell that holds
    // its object, as a frame's block holder does (CallStackFrame.BlockHolder). The frame is given them when it is made (GiveBlocks), in that order, which is
    // the order it lets go of them in; a block ended before one opened after it, or opened again while it is open, is the frame's. A cell is the next
    // block's once it holds Nothing again, and the activation's next call's.
    // A record block (TryWithRecord) keeps its record and the block it is in instead, and holds nothing in its cell.
    private int[] _blockOpeners = [];
    private ValueBindingHandle?[] _blockCells = [];
    private (VBUserDefinedTypeValue Record, object? Block)?[] _blockRecords = [];
    private int _blocksOpen;

    // where the block opened at opener is among the open blocks of an activation without a frame; -1 when it is not open.
    private int OpenBlockAt(int opener)
    {
        for (var at = _blocksOpen - 1; at >= 0; at--)
        {
            if (_blockOpeners[at] == opener)
            {
                return at;
            }
        }

        return -1;
    }

    // the block opened at opener, of the object reference refers to (or Nothing), held in a cell of the activation, as a frame's holder holds it.
    private void OpenBlock(int opener, IRuntimeValue reference)
    {
        MakeRoomForBlock();
        var cell = _blockCells[_blocksOpen] ??= new ValueBindingHandle(VBObjectValue.Nothing.RuntimeValue);
        var before = ObjectReferences.HeldIn(_session, cell);
        cell.Store(reference, isKnown: true);
        ObjectReferences.Rebind(_session, cell, before);
        _blockRecords[_blocksOpen] = null;
        _blockOpeners[_blocksOpen++] = opener;
    }

    private void MakeRoomForBlock()
    {
        if (_blocksOpen == _blockOpeners.Length)
        {
            Array.Resize(ref _blockOpeners, _blocksOpen + 2);
            Array.Resize(ref _blockCells, _blocksOpen + 2);
            Array.Resize(ref _blockRecords, _blocksOpen + 2);
        }
    }

    // the reference the block opened at opener holds, as compiled code reads it: in its cell without a frame, in the frame with one; none when the block
    // holds no object, which a block jumped into, or one whose object was in error and resumed past, holds, and a record block.
    private IRuntimeValue? ReferenceOfBlock(int opener)
    {
        if (_frame is null)
        {
            return OpenBlockAt(opener) is var at and >= 0 && _blockRecords[at] is null ? _blockCells[at]!.Value : null;
        }

        return _frame.TryGetBlockState(opener, out var held) && (held is VBVariantValue { TypedValue: var inner } ? inner : held) is VBObjectValue target
            ? target.RuntimeValue
            : null;
    }

    // the frame given the blocks the activation opened without one, as it holds them: their objects, and the cells that hold them; and each record block's
    // record, in its block.
    private void GiveBlocks(CallStackFrame frame)
    {
        for (var at = 0; at < _blocksOpen; at++)
        {
            if (_blockRecords[at] is var (record, block))
            {
                ProcedureExecutor.OpenBlock(_session, frame, _blockOpeners[at], record, block);
                _blockRecords[at] = null;
                continue;
            }

            var cell = _blockCells[at]!;
            ProcedureExecutor.OpenBlock(_session, frame, _blockOpeners[at], ObjectOperations.ValueOf(cell.Value), given: cell);
            _blockCells[at] = null;
        }

        _blocksOpen = 0;
    }

    // what the blocks the activation still has open hold, let go of as it returns without a frame, as a frame lets go of them
    // (RuntimeProcedureInvoker.ReleaseLocals), the block opened first before the others. The blocks are closed before what they hold is let go of: a
    // Terminate that runs then may give the activation its frame, and the frame is given none of them.
    private void LetGoOfBlocks()
    {
        var open = _blocksOpen;
        _blocksOpen = 0;
        for (var at = 0; at < open; at++)
        {
            if (_blockRecords[at] is not null)
            {
                _blockRecords[at] = null;
                continue;
            }

            LetGoOf(_blockCells[at]!);
        }
    }
}
