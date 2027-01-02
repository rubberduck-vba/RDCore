using RDCore.SDK.Model.Symbols.Abstract;

namespace RDCore.Runtime.LanguageCore.StdLib;

/// <summary>
/// The properties the standard library's reader sets on the symbols it reads, which only the platform's own code asks for.
/// </summary>
public static class StdLibSymbolProperties
{
    /// <summary>
    /// Whether a library parameter is given the variable its argument names, to be told what it is declared as (<see cref="Abstract.StdLibByRefAttribute"/>),
    /// while it is declared <c>ByVal</c>: the member only reads it, so the call assigns nothing through it, and what the variable holds is an argument as a
    /// value is.
    /// </summary>
    public static readonly SymbolProperty<bool> ReadsByReference = new($"RDCore.{nameof(ReadsByReference)}");

    /// <summary>
    /// What a library member reaches outside the program, as its declaration states it (<see cref="Abstract.StdLibCategoryAttribute"/>): not set on a
    /// member that reaches nothing outside the session, which is <see cref="SDK.Runtime.ExecutionCategory.Workspace"/>.
    /// </summary>
    public static readonly SymbolProperty<SDK.Runtime.ExecutionCategory> Category = new($"RDCore.{nameof(Category)}");

    /// <summary>
    /// What a library function returns when compiled code calls it itself, as its declaration or its module's states it
    /// (<see cref="Abstract.StdLibCompiledAttribute"/>): not set on a member only the interpreter calls, which is
    /// <see cref="Abstract.StdLibResult.Interpreted"/>.
    /// </summary>
    public static readonly SymbolProperty<Abstract.StdLibResult> Result = new($"RDCore.{nameof(Result)}");
}
