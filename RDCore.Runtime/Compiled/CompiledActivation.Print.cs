using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Compiled;

// what compiled code writes of a Debug.Print, and the calls of the standard library that give it a String.
public sealed partial class CompiledActivation
{
    /// <summary>
    /// Writes <paramref name="text"/> to the session's output as it is, where <c>Debug.Print</c> writes an item that is a <c>String</c> (MS-VBAL §5.4.5.8).
    /// </summary>
    /// <param name="text">The text of the item; a <see langword="null"/> String writes nothing.</param>
    public void Print(string? text) => _session.Output.Write(text ?? string.Empty);

    /// <summary>
    /// Ends the line of the session's output, as <c>Debug.Print</c> does after its last item when no separator follows it (MS-VBAL §5.4.5.8).
    /// </summary>
    public void PrintLine() => _session.Output.WriteLine();

    /// <summary>
    /// <c>TypeName</c> of the object held in <paramref name="cell"/>, or of <c>Nothing</c> (MS-VBAL §6.1.2.7.1.12): the library's function numbered
    /// <paramref name="library"/> of the body, called as <see cref="CallLibrary"/> calls one, given the object in a <c>Variant</c>.
    /// </summary>
    /// <param name="pc">The offset of the instruction that makes the call.</param>
    /// <param name="library">The number of the call among the body's libraries.</param>
    /// <param name="cell">The object slot's cell, when the argument is not <c>Nothing</c>.</param>
    /// <param name="nothing">Whether the argument is <c>Nothing</c>.</param>
    /// <param name="text">The name the function gave.</param>
    /// <returns>
    /// Whether the function named the object. When not, the interpreter is given the call (<see cref="AfterFailedCall"/>), with the error the function
    /// raised, or to make it as it always does: the cell holds no object compiled code reads.
    /// </returns>
    public bool TryTypeNameOf(int pc, int library, object? cell, bool nothing, out string? text)
    {
        text = null;
        StartLibraryCall(pc, library);
        VBObjectValue value;
        if (nothing)
        {
            value = VBObjectValue.Nothing;
        }
        else if (ObjectOperations.TryRead(cell, out var instance))
        {
            value = new VBObjectValue(instance);
        }
        else
        {
            return false;
        }

        return TryCallLibraryVariantText(pc, library, count: 1, default, default, default,
            VariantCell.Holding(VBObjectType.TypeInfo, value.RuntimeValue), null, null, out text);
    }

    // the call located at, and nothing failed of it yet, before anything can fail: what AfterFailedCall reads of it is this call's.
    private void StartLibraryCall(int pc, int library)
    {
        SetLibraryCall(pc, library);
        (_failed, _suspensionsBeforeCall) = (null, Suspensions);
    }
}
