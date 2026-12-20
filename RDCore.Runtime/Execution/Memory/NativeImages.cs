using RDCore.SDK.Model.Values.Bindings;
using System.Runtime.InteropServices;

namespace RDCore.Runtime.Execution.Memory;

/// <summary>
/// The native memory of a session in address mode (<see cref="SessionStorage.GivesProcessAddresses"/>): the segments its blocks are carved from, whose
/// addresses are the process's (<see cref="SessionMemory"/>), and the <c>BSTR</c>s its <c>String</c>s are in, from the OLE allocator, so that native code
/// may free or reallocate one (<c>SysFreeString</c>, <c>SysReAllocString</c>).
/// </summary>
/// <remarks>
/// Freed when the session is let go of (the finalizer), or by <see cref="Dispose"/>: every segment, and each <c>BSTR</c> still owned. A <c>BSTR</c> whose
/// pointer native code moved out of its slot is not owned (<see cref="Forget"/>): native code may have freed it, so it is leaked, never freed twice.
/// </remarks>
internal sealed class NativeImages : IDisposable
{
    private readonly List<NativeSlab> _segments = [];
    private readonly HashSet<nint> _strings = [];

    /// <summary>
    /// A zeroed segment of <paramref name="size"/> bytes: its address.
    /// </summary>
    public long AllocateSegment(int size)
    {
        var segment = new NativeSlab(size);
        lock (_segments)
        {
            _segments.Add(segment);
        }

        return segment.Start.Value;
    }

    /// <summary>
    /// A <c>BSTR</c> with room for <paramref name="length"/> bytes of data, as <c>SysAllocStringByteLen</c> makes one: the address of its length prefix.
    /// </summary>
    public long AllocateString(int length)
    {
        var characters = Marshal.StringToBSTR(new string('\0', (length + 1) / 2));
        lock (_segments)
        {
            _strings.Add(characters);
        }

        return characters - StringBlock.PrefixSize;
    }

    /// <summary>
    /// Frees the owned <c>BSTR</c> whose length prefix is at <paramref name="start"/>; nothing for one that is not owned.
    /// </summary>
    public void FreeString(long start)
    {
        if (Forget(start))
        {
            Marshal.FreeBSTR((nint)(start + StringBlock.PrefixSize));
            FreedStrings++;
        }
    }

    /// <summary>
    /// How many <c>BSTR</c>s <see cref="FreeString"/> freed.
    /// </summary>
    internal int FreedStrings { get; private set; }

    /// <summary>
    /// Lets go of the <c>BSTR</c> whose length prefix is at <paramref name="start"/> without freeing it.
    /// </summary>
    /// <returns>Whether it was owned.</returns>
    public bool Forget(long start)
    {
        lock (_segments)
        {
            return _strings.Remove((nint)(start + StringBlock.PrefixSize));
        }
    }

    /// <summary>
    /// How many <c>BSTR</c>s are owned: those not freed and not let go of.
    /// </summary>
    internal int OwnedStrings
    {
        get
        {
            lock (_segments)
            {
                return _strings.Count;
            }
        }
    }

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    ~NativeImages() => Free();

    private void Free()
    {
        lock (_segments)
        {
            foreach (var segment in _segments)
            {
                segment.Dispose();
            }

            foreach (var characters in _strings)
            {
                Marshal.FreeBSTR(characters);
            }

            _segments.Clear();
            _strings.Clear();
        }
    }
}
