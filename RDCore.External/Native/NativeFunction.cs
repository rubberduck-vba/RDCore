using RDCore.External.Protocol;

namespace RDCore.External.Native;

/// <summary>
/// A function of a native library, found and ready to be called in the process that runs the program, with its arguments as 8-byte words: what compiled
/// code calls a <c>Declare</c> of a library the execution policy trusts with (<see cref="INativeLibraryHost.TryBind"/>).
/// </summary>
/// <remarks>
/// Each argument is one word, in order: an integer or a pointer in its low bytes, little-endian, as wide as the type it is passed as; a <c>float</c> as its
/// bits in the low 4 bytes; a <c>double</c> as its bits. An argument passed by its address is the address, which the caller keeps valid and still for the
/// length of the call. What the function returns comes back as a word too: an integer or a pointer widened to 64 bits, a <c>float</c> or a <c>double</c> as
/// the bits of the <c>double</c> it is.
/// </remarks>
public sealed class NativeFunction
{
    private readonly IntPtr _address;
    private readonly NativeCalls.WordThunk _thunk;

    internal NativeFunction(IntPtr address, NativeSlot returns, NativeSlot[] takes, NativeCalls.WordThunk thunk)
        => (_address, Returns, _takes, _thunk) = (address, returns, takes, thunk);

    private readonly NativeSlot[] _takes;

    /// <summary>
    /// What the function returns.
    /// </summary>
    public NativeSlot Returns { get; }

    /// <summary>
    /// What each argument is passed as, from the first: a <see cref="NativeSlot.Pointer"/> for one passed by its address.
    /// </summary>
    public IReadOnlyList<NativeSlot> Takes => _takes;

    /// <summary>
    /// Calls the function.
    /// </summary>
    /// <param name="words">The first of its arguments' words, the others following it.</param>
    /// <param name="lastError">The system error code the function left: <c>Err.LastDllError</c>.</param>
    /// <returns>What it returned, as a word; 0 for a function that returns nothing.</returns>
    public long Call(ref long words, out int lastError) => _thunk(_address, ref words, out lastError);
}
