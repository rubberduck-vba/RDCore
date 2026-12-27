#if DEBUG
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Execution.Memory;

// the debug check of the images: not in a Release build, where the calls to it are not made.
internal sealed partial class SessionStorage
{
    // the images and BSTRs that native code wrote something into that the session refused (a header, a vtable, a length that goes past its block, a
    // prefix that is not a String's length): they differ from native memory by design, and are not a missed sync.
    private readonly HashSet<MemoryAddress> _refusedByNative = [];

    partial void Refused(MemoryAddress start) => _refusedByNative.Add(start);

    partial void ForgetRefusals() => _refusedByNative.Clear();

    partial void CheckCoherence() => AssertCoherent();

    /// <summary>
    /// Renders every live image and held <c>BSTR</c> from the session's own state, as <see cref="SyncBeforeNative"/> would write it, and compares it with
    /// what is in native memory. After <see cref="SyncAfterNative"/> they are the same, but for what native code wrote that the session refused: a
    /// difference is native code's change the read-back missed, or a change of the session's that was not written.
    /// </summary>
    /// <exception cref="InvalidOperationException">An image or a <c>BSTR</c> is not what native memory holds.</exception>
    internal void AssertCoherent()
    {
        if (_native is null)
        {
            return;
        }

        // rendering a block may add another (KeepImageOf).
        foreach (var start in _images.Keys.ToList())
        {
            if (_refusedByNative.Contains(start) || !allocator.TryFindBlock(start, out var found) || found.Address != start
                || !TryFindImage(start, out var image, out _, out _))
            {
                continue;
            }

            var rendered = new byte[found.Size];
            image.AsSpan(0, Math.Min(image.Length, rendered.Length)).CopyTo(rendered);
            Compare(start, rendered, "an image");
        }

        foreach (var block in _stringBlocks.Values)
        {
            if (block.Written is not null && block.Holders.Count > 0 && !_refusedByNative.Contains(block.Start))
            {
                Compare(block.Start, block.Bytes, "a BSTR");
            }
        }
    }

    private static void Compare(MemoryAddress start, byte[] rendered, string what)
    {
        var native = new byte[rendered.Length];
        if (ProcessAddressSpace.Instance.TryReadRange(start, native) && !native.AsSpan().SequenceEqual(rendered))
        {
            var shown = Math.Min(native.Length, 64);
            throw new InvalidOperationException(
                $"Coherence bug: {what} at {start} is not what the session renders after a native call (native: {Convert.ToHexString(native.AsSpan(0, shown))}, "
                + $"session: {Convert.ToHexString(rendered.AsSpan(0, shown))}; the first {shown} bytes).");
        }
    }
}
#endif
