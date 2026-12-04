using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Runtime.Semantics.LetCoercion;

// the let-coercions being evaluated, innermost first: a coercion that would push a frame on the stack is recursive. The stack is seldom more than a
// frame or two deep, so it is searched: hashing a frame hashes (and boxes) the value it coerces, three times for every coercion. A frame is pushed only
// when it is not on the stack, so no two frames on it are equal.
public sealed class LetCoercionStackManager : StackManager<LetCoercionStackFrame>
{
    protected sealed override bool OnBeforeTryPush(LetCoercionStackFrame frame) => !Contains(frame);

    protected sealed override bool OnBeforeTryPop() => Depth > 0;
}
