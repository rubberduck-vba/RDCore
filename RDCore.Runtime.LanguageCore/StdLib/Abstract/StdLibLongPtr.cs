namespace RDCore.Runtime.LanguageCore.StdLib.Abstract;

/// <summary>
/// Names <c>LongPtr</c> as the declared type of a standard-library member (<see cref="StdLibMemberAttribute.ReturnType"/>).
/// </summary>
/// <remarks>
/// <strong>MS-VBAL §2.2</strong>: <c>LongPtr</c> is an alias of <c>LongLong</c> in a 64-bit environment and of <c>Long</c> in a 32-bit one. No value is of
/// a type of that name, so a signature states a number, and the declaration states this. The type of the symbol is the one
/// <see cref="SDK.Model.Types.IntrinsicVBTypes.LongPtrOf"/> gives for the environment.
/// </remarks>
public static class StdLibLongPtr;
