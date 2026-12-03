using RDCore.SDK.Runtime.Abstract.Execution;
using System.Diagnostics.CodeAnalysis;

namespace RDCore.Runtime.Execution.Frames;

// a stack of frames, top-most first; a derived class can refuse a push or a pop (OnBeforeTryPush, OnBeforeTryPop) and act on each (OnPushed,
// OnFramePopped, OnStackCleared).
public abstract class StackManager<TFrame>
    where TFrame : IStackFrame, IEquatable<TFrame>
{
    private readonly Stack<TFrame> _frameStack = [];

    public int Depth => _frameStack.Count;

    public IReadOnlyCollection<TFrame> Frames => _frameStack;

    // the top-most frame, without enumerating Frames: what the stack is asked for most often, once for every name an activation resolves.
    protected bool TryPeek([MaybeNullWhen(false)] out TFrame frame) => _frameStack.TryPeek(out frame);

    protected bool Contains(TFrame frame) => _frameStack.Contains(frame);

    public void Clear()
    {
        _frameStack.Clear();
        OnStackCleared();
    }

    protected virtual void OnStackCleared() { }

    public bool TryPush(TFrame frame)
    {
        if (OnBeforeTryPush(frame))
        {
            _frameStack.Push(frame);
            OnPushed(frame);

            return true;
        }

        return false;
    }

    protected virtual bool OnBeforeTryPush(TFrame frame) => true;

    protected virtual void OnPushed(TFrame frame) { }

    public bool TryPop([NotNullWhen(true)]out TFrame? frame)
    {
        if (OnBeforeTryPop())
        {
            var result = _frameStack.TryPop(out frame);
            OnFramePopped(frame);

            return result;
        }

        frame = default;
        return false;
    }

    protected virtual bool OnBeforeTryPop() => true;

    protected virtual void OnFramePopped(TFrame? frame) { }
}
