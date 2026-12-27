using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;

namespace RDCore.Runtime.Execution;

/// <summary>
/// An object variable given to a <c>ByRef</c> parameter declared as another class or as <c>Object</c> (<strong>MS-VBAL §5.3.1.11</strong>): the parameter
/// is bound to a variable of its own, Set-assigned from the caller's, which is Set-assigned what the parameter holds when the call returns.
/// </summary>
/// <remarks>
/// The parameter is not a second name for the variable while the call runs, and a call that raises an error leaves the variable as it was (MS-VBA, observed
/// in Excel). An element of an array or a field of a record is found again when the call returned: the variable Set is the one the argument selects then, which
/// is not the one the object was read from when the call changed a subscript or the array (observed in Excel).
/// The cell holds the object as a variable does: whoever makes it counts the reference, and lets go of it when the call is over
/// (<see cref="ObjectReferences"/>).
/// </remarks>
internal sealed record class ObjectArgument : ValueBindingHandle, IWrittenBackArgument
{
    /// <summary>
    /// The parameter's variable, holding <paramref name="given"/>.
    /// </summary>
    /// <param name="given">The object the caller's variable holds, Set-coerced to the parameter's type.</param>
    /// <param name="argument">The argument, as written: where the assignment back is raised as an error when the variable cannot hold the object.</param>
    /// <param name="declaredType">The declared type of the caller's variable.</param>
    /// <param name="variable">Where the caller's variable is; <see langword="null"/> for the result variable of the function whose code makes the call.</param>
    /// <param name="foundThrough">
    /// The parameter an element or a field is found again through when the call returned; <see langword="null"/> for a variable the argument names, which is
    /// <paramref name="variable"/> whatever the call did.
    /// </param>
    public ObjectArgument(VBObjectValue given, ExpressionNode argument, VBType declaredType, VBRuntimeReference? variable,
        VBParameterSymbol? foundThrough)
        : base(given.RuntimeValue)
    {
        Argument = argument;
        DeclaredType = declaredType;
        Variable = variable;
        FoundThrough = foundThrough;
    }

    public ExpressionNode Argument { get; }

    public VBType DeclaredType { get; }

    public VBRuntimeReference? Variable { get; }

    public VBParameterSymbol? FoundThrough { get; }

    /// <summary>
    /// The object the parameter holds as of now, and not a view of the cell.
    /// </summary>
    public VBObjectValue Held => new(new VBObjectValue(this).Value);
}
