using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;

namespace RDCore.External.Native;

/// <summary>
/// Calls a native function by its address, with a signature that is known only when the program runs.
/// </summary>
/// <remarks>
/// A <c>Declare</c> says what a function takes and returns, and nothing compiled ahead of time can: the call is a small method emitted once per signature,
/// which loads the arguments and makes an unmanaged <c>calli</c> in the platform's calling convention (<c>stdcall</c> on 32-bit Windows, the one
/// convention there is everywhere else). Every argument has already been made one of the blittable types a native function takes - an integer, a float,
/// a pointer, or a <c>VARIANT</c> by value - so nothing is marshalled here.
/// <para>
/// The system error code the function leaves is read inside the emitted method, right after the call, before anything else on the thread can change it:
/// that is <c>Err.LastDllError</c>.
/// </para>
/// <para>
/// ⚠️ A native function is native code. One that is called with arguments it does not expect can take the whole process down, and nothing here can stop it:
/// that is what the policy over library imports is for.
/// </para>
/// </remarks>
internal static class NativeCalls
{
    private static readonly ConcurrentDictionary<Signature, Thunk> Thunks = new(new SignatureComparer());

    // a call finds its thunk by its signature as it has it, and only a signature seen for the first time is copied into a key.
    private static readonly ConcurrentDictionary<Signature, Thunk>.AlternateLookup<SignatureOf> ThunksOf = Thunks.GetAlternateLookup<SignatureOf>();

    private static readonly MethodInfo ClearLastError = typeof(Marshal).GetMethod(nameof(Marshal.SetLastSystemError))!;
    private static readonly MethodInfo ReadLastError = typeof(Marshal).GetMethod(nameof(Marshal.GetLastSystemError))!;

    /// <summary>
    /// Calls the function at <paramref name="function"/>.
    /// </summary>
    /// <param name="function">The address of the function.</param>
    /// <param name="returns">What it returns, as a blittable type, or <see cref="void"/>.</param>
    /// <param name="takes">What each argument is passed as, as a blittable type.</param>
    /// <param name="arguments">The arguments, each a value of the type <paramref name="takes"/> says, from the first; what follows them is not read.</param>
    /// <param name="lastError">The system error code the function left.</param>
    /// <returns>What it returned, boxed; <see langword="null"/> for a function that returns nothing.</returns>
    public static object? Invoke(IntPtr function, Type returns, ReadOnlySpan<Type> takes, object?[] arguments, out int lastError)
    {
        if (!ThunksOf.TryGetValue(new SignatureOf(returns, takes), out var thunk))
        {
            thunk = Thunks.GetOrAdd(new Signature(returns, takes.ToArray()), static signature => Emit(signature.Returns, signature.Takes));
        }

        return thunk(function, arguments, out lastError);
    }

    // one emitted method per signature, called through a delegate: a reflection call would copy the arguments into an array of its own and check each one.
    private delegate object? Thunk(IntPtr function, object?[] arguments, out int lastError);

    private static readonly ConcurrentDictionary<Signature, WordThunk> WordThunks = new(new SignatureComparer());

    private static readonly MethodInfo BitsOfDouble = typeof(BitConverter).GetMethod(nameof(BitConverter.DoubleToInt64Bits))!;

    /// <summary>
    /// The method that calls a function of the signature with its arguments as words (<see cref="NativeFunction"/>): made once per signature, as
    /// <see cref="Invoke"/>'s is.
    /// </summary>
    /// <param name="returns">What it returns, as a blittable type, or <see cref="void"/>.</param>
    /// <param name="takes">What each argument is passed as, as a blittable type.</param>
    public static WordThunk WordThunkOf(Type returns, Type[] takes)
        => WordThunks.GetOrAdd(new Signature(returns, takes), static signature => EmitWords(signature.Returns, signature.Takes));

    /// <summary>
    /// Calls the function at <paramref name="function"/> with its arguments read from <paramref name="words"/>, one 8-byte word each from the first: the
    /// low bytes of a word are the argument, as wide as the type it is passed as.
    /// </summary>
    /// <param name="function">The address of the function.</param>
    /// <param name="words">The first word.</param>
    /// <param name="lastError">The system error code the function left.</param>
    /// <returns>What it returned: an integer or a pointer widened to 64 bits, a <c>float</c> or a <c>double</c> as the bits of the <c>double</c> it is; 0 for
    /// a function that returns nothing.</returns>
    public delegate long WordThunk(IntPtr function, ref long words, out int lastError);

    // (IntPtr function, ref long words, out int lastError): each argument read from its word as the type it is passed as, the error cleared right before the
    // call and read right after it, the result kept meanwhile and widened to a word.
    private static WordThunk EmitWords(Type returns, Type[] takes)
    {
        Type[] parameters = [typeof(IntPtr), typeof(long).MakeByRefType(), typeof(int).MakeByRefType()];
        var method = new DynamicMethod("RDCore.DeclareWords", typeof(long), parameters, typeof(NativeCalls).Module, skipVisibility: true);
        var il = method.GetILGenerator();

        for (var index = 0; index < takes.Length; index++)
        {
            il.Emit(OpCodes.Ldarg_1);
            if (index > 0)
            {
                il.Emit(OpCodes.Ldc_I4, index * sizeof(long));
                il.Emit(OpCodes.Add);
            }

            il.Emit(LoadOf(takes[index]));
        }

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, ClearLastError);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitCalli(OpCodes.Calli, CallingConvention.Winapi, returns, takes);

        var result = returns == typeof(void) ? null : il.DeclareLocal(returns);
        if (result is not null)
        {
            il.Emit(OpCodes.Stloc, result);
        }

        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, ReadLastError);
        il.Emit(OpCodes.Stind_I4);

        if (result is null)
        {
            il.Emit(OpCodes.Ldc_I8, 0L);
        }
        else if (returns == typeof(float) || returns == typeof(double))
        {
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Call, BitsOfDouble);
        }
        else
        {
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(returns == typeof(byte) ? OpCodes.Conv_U8 : OpCodes.Conv_I8);
        }

        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<WordThunk>();
    }

    // the load of an argument of the type from its word: its low bytes, little-endian.
    private static OpCode LoadOf(Type type)
        => type == typeof(byte) ? OpCodes.Ldind_U1
            : type == typeof(short) ? OpCodes.Ldind_I2
            : type == typeof(int) ? OpCodes.Ldind_I4
            : type == typeof(long) ? OpCodes.Ldind_I8
            : type == typeof(IntPtr) ? OpCodes.Ldind_I
            : type == typeof(float) ? OpCodes.Ldind_R4
            : type == typeof(double) ? OpCodes.Ldind_R8
            : throw new ArgumentException($"no word holds a {type}", nameof(type));

    // what a function returns, and what it takes, in order.
    private sealed class Signature(Type returns, Type[] takes)
    {
        public Type Returns { get; } = returns;

        public Type[] Takes { get; } = takes;
    }

    private readonly ref struct SignatureOf(Type returns, ReadOnlySpan<Type> takes)
    {
        public Type Returns { get; } = returns;

        public ReadOnlySpan<Type> Takes { get; } = takes;
    }

    private sealed class SignatureComparer : IEqualityComparer<Signature>, IAlternateEqualityComparer<SignatureOf, Signature>
    {
        public bool Equals(Signature? x, Signature? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && Equals(new SignatureOf(x.Returns, x.Takes), y));

        public int GetHashCode(Signature signature) => GetHashCode(new SignatureOf(signature.Returns, signature.Takes));

        public bool Equals(SignatureOf alternate, Signature other) => alternate.Returns == other.Returns && alternate.Takes.SequenceEqual(other.Takes);

        public int GetHashCode(SignatureOf alternate)
        {
            var hash = new HashCode();
            hash.Add(alternate.Returns);
            foreach (var type in alternate.Takes)
            {
                hash.Add(type);
            }

            return hash.ToHashCode();
        }

        public Signature Create(SignatureOf alternate) => new(alternate.Returns, alternate.Takes.ToArray());
    }

    // (IntPtr function, object?[] arguments, out int lastError): each argument unboxed from the array, the error cleared right before the call and read
    // right after it, the result kept meanwhile and boxed.
    private static Thunk Emit(Type returns, Type[] takes)
    {
        Type[] parameters = [typeof(IntPtr), typeof(object[]), typeof(int).MakeByRefType()];
        var method = new DynamicMethod("RDCore.Declare", typeof(object), parameters, typeof(NativeCalls).Module, skipVisibility: true);
        var il = method.GetILGenerator();

        for (var index = 0; index < takes.Length; index++)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Unbox_Any, takes[index]);
        }

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, ClearLastError);
        il.Emit(OpCodes.Ldarg_0);
        il.EmitCalli(OpCodes.Calli, CallingConvention.Winapi, returns, takes);

        var result = returns == typeof(void) ? null : il.DeclareLocal(returns);
        if (result is not null)
        {
            il.Emit(OpCodes.Stloc, result);
        }

        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, ReadLastError);
        il.Emit(OpCodes.Stind_I4);

        if (result is not null)
        {
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Box, returns);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<Thunk>();
    }
}

/// <summary>
/// A <c>VARIANT</c> passed by value on a 64-bit platform: 24 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 24)]
internal struct NativeVariant64
{
    public long Word0;
    public long Word1;
    public long Word2;
}

/// <summary>
/// A <c>VARIANT</c> passed by value on a 32-bit platform: 16 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct NativeVariant32
{
    public long Word0;
    public long Word1;
}
