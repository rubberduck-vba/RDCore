using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;

namespace RDCore.Runtime.Compiled;

/// <summary>
/// What compiled code does of an object parameter or variable: it reads the reference held in the cell its frame holds it in
/// (<see cref="CompiledActivation.ObjectCellOf"/>), and compares two references, as the interpreter compares them. The interpreter reads the cells compiled
/// code cannot read (a cell of no object reference, or one whose value the analysis does not know): each operation returns <see langword="false"/>, and the
/// interpreter runs the statement.
/// </summary>
public static class ObjectOperations
{
    /// <summary>
    /// The reference the object held in <paramref name="cell"/> is: <c>Nothing</c> is the default one.
    /// </summary>
    /// <param name="cell">The cell of the object variable, or of a <c>Variant</c> that holds an object.</param>
    /// <param name="instance">The reference read.</param>
    /// <returns>Whether the cell holds a reference compiled code reads.</returns>
    internal static bool TryRead(object? cell, out VBRuntimeObjectId instance)
    {
        if (ReferenceIn(cell) is VBRuntimeValue<VBRuntimeObjectId> held)
        {
            instance = held.StoredValue;
            return true;
        }

        instance = default;
        return false;
    }

    /// <summary>
    /// The reference held in <paramref name="cell"/> (<see cref="TryRead"/>), as the cell holds it: what it refers to never changes, so another cell given
    /// the object holds it as it is, and no copy of it is made.
    /// </summary>
    /// <param name="cell">The cell of the object variable, or of a <c>Variant</c> that holds an object.</param>
    /// <returns>The reference; <see langword="null"/> when the cell holds none compiled code reads.</returns>
    internal static IRuntimeValue? ReferenceIn(object? cell) => cell switch
    {
        ValueBindingHandle { IsKnown: true, Value: IRuntimeValue held and VBRuntimeValue<VBRuntimeObjectId> } => held,
        VariantCell { IsKnown: true, Value: VBRuntimeVariantValue { WrappedValue: VBObjectValue held } } => held.RuntimeValue,
        _ => null,
    };

    /// <summary>
    /// The value of <paramref name="reference"/> (<see cref="ReferenceIn"/>), for the interpreter, which evaluates values: bound to a cell of its own, and not
    /// a view of one that may be given another object.
    /// </summary>
    /// <param name="reference">The reference.</param>
    /// <returns>The value, which is <see cref="VBObjectValue.Nothing"/> for the reference that is <c>Nothing</c>.</returns>
    internal static VBObjectValue ValueOf(IRuntimeValue reference)
        => ((VBRuntimeValue<VBRuntimeObjectId>)reference).StoredValue.Equals(default) ? VBObjectValue.Nothing : new(new ValueBindingHandle(reference));

    /// <summary>
    /// Whether <paramref name="cell"/> holds an object, and not <c>Nothing</c>: the default instance of a class (MS-VBAL §5.2.4.1.2) that holds none yet is made
    /// when it is read (MS-VBAL §5.2.3.1.4), which the interpreter does, running the class's <c>Initialize</c>.
    /// </summary>
    /// <param name="cell">The cell of the object variable.</param>
    /// <returns>Whether compiled code reads an object from the cell: when not, the interpreter evaluates the expression.</returns>
    public static bool HoldsAnObject(object? cell) => TryRead(cell, out var instance) && !instance.Equals(default(VBRuntimeObjectId));

    /// <summary>
    /// <c>left Is right</c> of the objects held in two cells (MS-VBAL §5.6.9.7): whether both are the same object, or both <c>Nothing</c>, as
    /// <c>BinaryIsRelationalOperatorRuntimeSemantics</c> compares them.
    /// </summary>
    /// <param name="left">The cell of the left object variable.</param>
    /// <param name="right">The cell of the right object variable.</param>
    /// <param name="same">Whether both are the same object, or both <c>Nothing</c>.</param>
    /// <returns>Whether compiled code read both references: when not, the interpreter compares them.</returns>
    public static bool Is(object? left, object? right, out bool same)
    {
        same = false;
        if (!TryRead(left, out var l) || !TryRead(right, out var r))
        {
            return false;
        }

        same = l.Equals(r);
        return true;
    }

    /// <summary>
    /// <c>cell Is Nothing</c> (MS-VBAL §5.6.9.7): whether the object held in <paramref name="cell"/> is <c>Nothing</c>.
    /// </summary>
    /// <param name="cell">The cell of the object variable.</param>
    /// <param name="nothing">Whether the object is <c>Nothing</c>.</param>
    /// <returns>Whether compiled code read the reference: when not, the interpreter compares it.</returns>
    public static bool IsNothing(object? cell, out bool nothing)
    {
        nothing = false;
        if (!TryRead(cell, out var instance))
        {
            return false;
        }

        nothing = instance.Equals(default(VBRuntimeObjectId));
        return true;
    }
}
