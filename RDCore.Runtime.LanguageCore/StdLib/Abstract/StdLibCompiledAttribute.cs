namespace RDCore.Runtime.LanguageCore.StdLib.Abstract;

/// <summary>
/// States that compiled code calls a standard-library function itself, and what the function returns. On a module, it says so of each of its functions; on a
/// function, of that one, whatever its module says.
/// </summary>
/// <remarks>
/// A function without it, nor its module, is called by the interpreter only. Any result but <see cref="StdLibResult.DrawnOnce"/> states that the function keeps
/// nothing and changes nothing: the interpreter calls it again when compiled code hands it the instruction. The symbol of the function carries it as
/// <see cref="StdLibSymbolProperties.Result"/>.
/// </remarks>
/// <param name="result">What the function returns.</param>
[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Method)]
public sealed class StdLibCompiledAttribute(StdLibResult result = StdLibResult.Declared) : Attribute
{
    /// <summary>
    /// What the function returns.
    /// </summary>
    public StdLibResult Result { get; } = result;
}

/// <summary>
/// What a function of the standard library returns, for compiled code to call it (<see cref="StdLibCompiledAttribute"/>).
/// </summary>
public enum StdLibResult
{
    /// <summary>
    /// Compiled code doesn't call the function: it changes something, reaches outside the program, returns an object, or takes any number of arguments.
    /// </summary>
    Interpreted,

    /// <summary>
    /// A value of the type the function declares. A <c>Variant</c> holds a <c>String</c> when the function has a <c>$</c> form
    /// (<see cref="SDK.Model.Symbols.Abstract.SymbolProperties.StringForm"/>), and a value of a scalar type otherwise, or <c>Null</c>.
    /// </summary>
    Declared,

    /// <summary>
    /// A <c>Variant</c> that holds a <c>String</c>, or <c>Null</c>, of a function with no <c>$</c> form.
    /// </summary>
    Text,

    /// <summary>
    /// A <c>Variant</c> that holds one of the arguments, whatever it is.
    /// </summary>
    Argument,

    /// <summary>
    /// A <c>Variant</c> that holds neither a scalar nor a <c>String</c>: an array, a <c>Decimal</c> or an error value.
    /// </summary>
    Other,

    /// <summary>
    /// A value of the type the function declares, which another call would not return again (<c>Rnd</c>): the function is called once.
    /// </summary>
    DrawnOnce,
}
