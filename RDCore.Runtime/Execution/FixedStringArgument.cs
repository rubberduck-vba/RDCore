using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Execution;

/// <summary>
/// A fixed-length <c>String</c> variable given to a <c>String</c> parameter (<strong>MS-VBAL §5.3.1.11</strong>): a <c>ByRef</c> parameter, or a
/// <c>Declare</c>'s <c>String</c> parameter, is bound to a <c>String</c> of its own, made of the variable's characters, which the variable is let to when the
/// call returns, padded with spaces or cut to its length. For a procedure's <c>ByVal</c> parameter it keeps the text the argument was given as, and
/// nothing is bound to it.
/// </summary>
/// <remarks>
/// The parameter is not a second name for the variable while the call runs: what the callee assigns it is as long as it is, and the variable keeps what it
/// held until the call returns. A call that raises an error leaves the variable as it was (MS-VBA, observed in Excel for a variable, a field of a record
/// and an element of an array alike).
/// An element of an array, or a field, is found again when the call returned: the variable let to is the one <paramref name="argument"/> selects then, which
/// is not the one the text was read from when a subscript changed. MS-VBA evaluates the target twice, the second time after the call (observed in Excel).
/// </remarks>
internal sealed record class FixedStringArgument : ValueBindingHandle, IWrittenBackArgument
{
    private readonly IBindingHandle? _variable;
    private readonly int _length;

    /// <summary>
    /// A <c>String</c> of its own, holding <paramref name="text"/>.
    /// </summary>
    /// <param name="variable">The cell of the fixed-length <c>String</c> variable; <see langword="null"/> when <paramref name="argument"/> is
    /// evaluated again to find it.</param>
    /// <param name="length">The length of <paramref name="variable"/>.</param>
    /// <param name="argument">The argument, without the parentheses around it.</param>
    /// <param name="text">What the variable holds when the call is made.</param>
    public FixedStringArgument(IBindingHandle? variable, int length, ExpressionNode argument, string text)
        : base(new VBStringValue(text).RuntimeValue)
    {
        _variable = variable;
        _length = length;
        Argument = argument;
    }

    public ExpressionNode Argument { get; }

    /// <summary>
    /// Lets the variable the text was read from to the <c>String</c> the parameter holds, fitted to its length.
    /// </summary>
    /// <returns><see langword="false"/> when the variable is to be found again, by evaluating <see cref="Argument"/>: nothing was written.</returns>
    public bool TryWriteBack(IRuntimeSymbolResolver resolver)
    {
        if (_variable is null)
        {
            return false;
        }

        WriteTo(resolver, _variable, _length);
        return true;
    }

    /// <summary>
    /// Lets the variable <see cref="Argument"/> selects to the <c>String</c> the parameter holds, fitted to its length.
    /// </summary>
    /// <param name="resolver">The session's resolver.</param>
    /// <param name="found">The variable's cell.</param>
    /// <param name="foundLength">The variable's length.</param>
    public void WriteTo(IRuntimeSymbolResolver resolver, IBindingHandle found, int foundLength) => WriteTo(resolver, found, foundLength, Value);

    /// <summary>
    /// Lets a fixed-length <c>String</c> variable to what a <c>String</c> given in its place holds, fitted to its length.
    /// </summary>
    /// <param name="resolver">The session's resolver.</param>
    /// <param name="variable">The variable's cell.</param>
    /// <param name="length">The variable's length.</param>
    /// <param name="text">What the <c>String</c> holds.</param>
    internal static void WriteTo(IRuntimeSymbolResolver resolver, IBindingHandle variable, int length, IRuntimeValue text)
        => variable.SetValue(resolver,
            new VBStringValue(VBFixedStringLetCoercionRuntimeSemantics.Fit(text.BoxedValue as string ?? string.Empty, length)).RuntimeValue);
}
