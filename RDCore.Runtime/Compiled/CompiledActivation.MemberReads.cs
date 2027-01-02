using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a public variable of an object it reads, and of Err.Number, Err.Description and Err.Source.
public sealed partial class CompiledActivation
{
    /// <summary>
    /// Reads <c>Err.Number</c> (MS-VBAL §6.1.3.2.2.5): the number of the session's error, as the error object reads it. Not under a debugger that observes
    /// member accesses: the interpreter reads it then, and reports the access.
    /// </summary>
    /// <param name="number">The number.</param>
    public bool TryReadErrNumber(out long number)
    {
        number = _session.Errors.Number;
        return _executor.Observation is null;
    }

    /// <summary>
    /// Reads <c>Err.Description</c> (MS-VBAL §6.1.3.2.2.1), or <c>Err.Source</c> (MS-VBAL §6.1.3.2.2.6): the text of the session's error, as the error object
    /// reads it. Not under a debugger that observes member accesses: the interpreter reads it then, and reports the access.
    /// </summary>
    /// <param name="source">Whether <c>Err.Source</c> is read; otherwise, <c>Err.Description</c>.</param>
    /// <param name="text">The text.</param>
    public bool TryReadErrText(bool source, out string text)
    {
        text = source ? _session.Errors.Source : _session.Errors.Description;
        return _executor.Observation is null;
    }

    /// <summary>
    /// <c>Err.Clear</c> (MS-VBAL §6.1.3.2.1.1): the session's error object cleared, as its own member clears it. Not under a debugger that observes member
    /// accesses: the interpreter calls it then, and reports the access.
    /// </summary>
    public bool TryClearErr()
    {
        if (_executor.Observation is not null)
        {
            return false;
        }

        StdLib.ErrObject.Clear(_session);
        return true;
    }

    /// <summary>
    /// Reads the public variable numbered <paramref name="number"/> of the body (MS-VBAL §5.6.12), of the object the variable whose cell is
    /// <paramref name="cell"/> refers to: the variable the object's class has for it is found as the interpreter finds it (<c>EvaluateBoundMember</c>), and
    /// read in its cell. Not under a debugger that observes member accesses, not when the variable holds <c>Nothing</c> (error 91, which the interpreter
    /// raises) or an object the session has no instance of, and not when the object's class has a procedure for the member, or a variable of a kind other
    /// than the one compiled code reads: the interpreter reads it then.
    /// </summary>
    /// <param name="number">The number of the variable among the body's.</param>
    /// <param name="cell">The cell of the object variable the variable is read of.</param>
    /// <param name="integral">What it holds, of an integral kind.</param>
    /// <param name="floating">What it holds, of a floating-point kind.</param>
    public bool TryReadMemberField(int number, object? cell, out long integral, out double floating)
        => TryReadFieldOf(number, in MemberFieldIn(number, cell), out integral, out floating);

    /// <summary>
    /// Reads the <c>String</c> public variable numbered <paramref name="number"/> of the body, of variable length, of the object the variable whose cell is
    /// <paramref name="cell"/> refers to, as <see cref="TryReadMemberField"/> reads a scalar one: the text its cell holds. Not when the cell holds no text
    /// compiled code reads (<see cref="StringOperations.TryRead"/>): the interpreter reads it then.
    /// </summary>
    /// <param name="number">The number of the variable among the body's.</param>
    /// <param name="cell">The cell of the object variable the variable is read of.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    public bool TryReadMemberText(int number, object? cell, out string? text) => TryReadTextOf(in MemberFieldIn(number, cell), out text);

    // the object the object variable whose cell is cell refers to, when compiled code reads a variable of it: none under a debugger that observes member
    // accesses, nor of Nothing, nor of an object the session has no instance of.
    private IObjectInstance? InstanceIn(object? cell)
        => _executor.Observation is null && ObjectOperations.TryRead(cell, out var id) && !id.Equals(default(VBRuntimeObjectId))
            && _session.Symbols.TryGetInstance(id, out var instance) ? instance : null;

    // what an access that finds no public variable finds: no variable, and no cell.
    private static readonly MemberFieldCell _noMemberField = default;

    // the public variable the member access numbered number finds of the object the object variable whose cell is cell refers to (MemberFieldOf); none
    // where InstanceIn finds no object. While the cell refers to the object the access last found its variable of, and no module was defined again, that
    // variable is found again without looking up the object's instance: no two objects have the same identity, and an object is destroyed only once no
    // variable refers to it, so the object a cell refers to is one the session has.
    private ref readonly MemberFieldCell MemberFieldIn(int number, object? cell)
    {
        if (_executor.Observation is not null || !ObjectOperations.TryRead(cell, out var id) || id.Equals(default(VBRuntimeObjectId)))
        {
            return ref _noMemberField;
        }

        if (_memberFieldCells is { } known && known[number].Object.Equals(id) && ReferenceEquals(known[number].Scopes, _session.Symbols.Scopes))
        {
            return ref known[number];
        }

        if (_session.Symbols.TryGetInstance(id, out var instance))
        {
            return ref MemberFieldOf(number, instance);
        }

        return ref _noMemberField;
    }

    // the public variable the member access numbered number finds of the object of the With block opened at opener (InstanceOfBlock, MemberFieldOf).
    private ref readonly MemberFieldCell MemberFieldOfBlock(int number, int opener)
    {
        if (InstanceOfBlock(opener) is { } instance)
        {
            return ref MemberFieldOf(number, instance);
        }

        return ref _noMemberField;
    }

    /// <summary>
    /// Reads the public variable numbered <paramref name="number"/> of the body, of the object of the <c>With</c> block opened at
    /// <paramref name="opener"/> (MS-VBAL §5.4.2.21), as <see cref="TryReadMemberField"/> reads one of the object a variable refers to. The object is the
    /// one the interpreter holds for the block, where it holds it: a block that holds none, or <c>Nothing</c>, is the interpreter's, which raises error 91.
    /// </summary>
    /// <param name="number">The number of the variable among the body's.</param>
    /// <param name="opener">The offset of the <c>With</c> statement of the block.</param>
    /// <param name="integral">What it holds, of an integral kind.</param>
    /// <param name="floating">What it holds, of a floating-point kind.</param>
    public bool TryReadMemberFieldOfWith(int number, int opener, out long integral, out double floating)
        => TryReadFieldOf(number, in MemberFieldOfBlock(number, opener), out integral, out floating);

    /// <summary>
    /// Reads the <c>String</c> public variable numbered <paramref name="number"/> of the body, of the object of the <c>With</c> block opened at
    /// <paramref name="opener"/>, as <see cref="TryReadMemberText"/> reads one of the object a variable refers to.
    /// </summary>
    /// <param name="number">The number of the variable among the body's.</param>
    /// <param name="opener">The offset of the <c>With</c> statement of the block.</param>
    /// <param name="text">The text; <see langword="null"/> for <c>vbNullString</c>.</param>
    public bool TryReadMemberTextOfWith(int number, int opener, out string? text) => TryReadTextOf(in MemberFieldOfBlock(number, opener), out text);

    // the object the With block opened at opener holds (ReferenceOfBlock): none for a block that holds none, or Nothing.
    private IObjectInstance? InstanceOfBlock(int opener)
        => _executor.Observation is null && ReferenceOfBlock(opener) is VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var target }
            && !target.Equals(VBObjectValue.Nothing.Value) && _session.Symbols.TryGetInstance(target, out var instance) ? instance : null;

    // the public variables of objects the body's member accesses found last, by the number compiled code knows each access by (CompiledBody.MemberFields):
    // each kept for the object it was found of, while no module is defined again (MemberFieldCell), and written over where it is kept when the access finds
    // another object's, which allocates nothing. The activation's own, kept with it while it is a spare of its place of the stack (RuntimeCallStack.TakeSpare),
    // and read by no other.
    private MemberFieldCell[]? _memberFieldCells;

    // the public variable the member access numbered number finds of instance, and its cell: found as the interpreter finds it (EvaluateBoundMember), and
    // kept for the access until it is of another object or a module is defined again (_memberFieldCells). Another object laid out as the last is of the same
    // class, and holds the variable in the same slot: only its cell is found. None when the class has a procedure for the member.
    private ref readonly MemberFieldCell MemberFieldOf(int number, IObjectInstance instance)
    {
        var scopes = _session.Symbols.Scopes;
        var cells = _memberFieldCells ??= new MemberFieldCell[_body.MemberFields.Count];
        ref var known = ref cells[number];
        var made = instance as ObjectInstance;
        if (ReferenceEquals(known.Scopes, scopes))
        {
            if (known.Object.Equals(instance.ObjectId))
            {
                return ref known;
            }

            if (made is not null && known.Layout is { } last && made.TryResolve(last, known.Slot, out var own))
            {
                known.Hold(instance.ObjectId, own);
                return ref known;
            }
        }

        _body.CountMemberLookedUp();
        if (_executor.Expressions.MemberOf(_body.MemberFields[number].Site, instance.ClassModule) is not VBModuleFieldVariableMemberSymbol field
            || !instance.TryResolve(field, out var held))
        {
            return ref _noMemberField;
        }

        var slot = 0;
        var layout = made?.LayoutHolding(field, out slot);
        known = new MemberFieldCell(scopes, field, layout, slot);
        known.Hold(instance.ObjectId, held);
        return ref known;
    }

    // the text of a String public variable of variable length, in its cell.
    private static bool TryReadTextOf(in MemberFieldCell found, out string? text)
    {
        text = null;
        return found is { Field.ResolvedType: VBStringType and not VBFixedStringType, Held: var held } && StringOperations.TryRead(held, out text);
    }

    private bool TryReadFieldOf(int number, in MemberFieldCell found, out long integral, out double floating)
    {
        (integral, floating) = (0, 0);
        if (found is not { Held: ScalarCell cell, Kind: var kind } || kind != _body.MemberFields[number].Kind || !cell.TryRead(out var payload))
        {
            return false;
        }

        (integral, floating) = (payload.Integral, payload.Floating);
        return true;
    }

    /// <summary>
    /// Writes the public variable numbered <paramref name="number"/> of the body (MS-VBAL §5.4.3.8), of the object the variable whose cell is
    /// <paramref name="cell"/> refers to, as the interpreter assigns it (<c>LetAssignmentEvaluator.AssignObjectMember</c>): the variable the object's class
    /// has for it is found as <see cref="TryReadMemberField"/> finds it, and given the value, already let-coerced to its kind, in its cell. Not when
    /// <see cref="TryReadMemberField"/> would not read it: the interpreter assigns it then, and makes the object of a variable declared <c>As New</c> that
    /// holds none, raises error 91 for <c>Nothing</c>, or calls the <c>Property Let</c> a class that implements the declared one has for it.
    /// </summary>
    /// <param name="number">The number of the variable among the body's.</param>
    /// <param name="cell">The cell of the object variable the variable is written of.</param>
    /// <param name="integral">The value, of an integral kind.</param>
    /// <param name="floating">The value, of a floating-point kind.</param>
    public bool TryLetMemberField(int number, object? cell, long integral, double floating)
        => TryLetFieldOf(number, in MemberFieldIn(number, cell), integral, floating);

    /// <summary>
    /// Writes the public variable numbered <paramref name="number"/> of the body, of the object of the <c>With</c> block opened at
    /// <paramref name="opener"/> (MS-VBAL §5.4.2.21), as <see cref="TryLetMemberField"/> writes one of the object a variable refers to.
    /// </summary>
    /// <param name="number">The number of the variable among the body's.</param>
    /// <param name="opener">The offset of the <c>With</c> statement of the block.</param>
    /// <param name="integral">The value, of an integral kind.</param>
    /// <param name="floating">The value, of a floating-point kind.</param>
    public bool TryLetMemberFieldOfWith(int number, int opener, long integral, double floating)
        => TryLetFieldOf(number, in MemberFieldOfBlock(number, opener), integral, floating);

    // the value written in the cell of a scalar public variable, of the kind it was let-coerced to; nothing written when the cell is of another kind.
    private bool TryLetFieldOf(int number, in MemberFieldCell found, long integral, double floating)
    {
        if (FailsAccessAtRandom() || found is not { Held: ScalarCell cell, Kind: var kind } || kind != _body.MemberFields[number].Kind)
        {
            return false;
        }

        cell.Write(new ScalarPayload(cell.Type, integral, floating));
        return true;
    }
}
