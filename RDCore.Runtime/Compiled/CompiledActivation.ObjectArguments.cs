namespace RDCore.Runtime.Compiled;

// what compiled code gives an object parameter of a procedure it calls.
public sealed partial class CompiledActivation
{
    /// <summary>
    /// Gives the argument at <paramref name="index"/> of the call numbered <paramref name="callee"/> compiled code is about to make, of an object parameter
    /// passed by value, or passed by reference and given no variable: the object held in <paramref name="cell"/>, or <c>Nothing</c>, Set-coerced to the
    /// parameter's declared type as the interpreter coerces it (MS-VBAL §5.3.1.11, §5.5.2.2). The callee's parameter holds it, and counts it, for as long
    /// as the callee runs. An optional parameter the call leaves out is given <c>Nothing</c>, the default value of its type, as the interpreter gives it
    /// (<c>RuntimeExpressionEvaluator.OmittedArgument</c>).
    /// </summary>
    /// <param name="index">The argument's position in the callee's parameter list.</param>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="cell">The cell of the object variable, field or <c>Me</c> given.</param>
    /// <param name="nothing">Whether <c>Nothing</c> is given, and no cell.</param>
    /// <returns>
    /// <see langword="false"/> when the interpreter makes the call: a cell compiled code does not read, or an object that does not Set-coerce to the
    /// parameter's type, whose error the interpreter raises at the call, before anything is called.
    /// </returns>
    public bool SetObject(int index, int callee, object? cell, bool nothing)
    {
        if (FailsAccessAtRandom() || Coerced(cell, nothing, _body.Callees[callee].ObjectParameters[index]!) is not { } reference)
        {
            Array.Clear(_references);
            return false;
        }

        SetReference(index, reference);
        return true;
    }
}
