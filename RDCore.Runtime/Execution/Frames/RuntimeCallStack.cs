using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution.Frames;

/// <summary>
/// The runtime <see cref="ICallStack"/>: a <see cref="StackManager{TFrame}"/> of
/// <see cref="CallStackFrame"/> activation records. Popping a frame frees every locally-scoped symbol
/// it allocated (<see cref="CallStackFrame.ReleaseAll"/>) — a frame's storage never outlives the call
/// that owns it.
/// </summary>
public sealed class RuntimeCallStack : StackManager<CallStackFrame>, ICallStack
{
    // Real VBA's own stack limit is implementation-defined; this is a conservative bound, generous
    // enough for any legitimate call depth but low enough to fail fast (MS-VBAL error 28, "Out of stack
    // space") on runaway recursion well before the host process's own real stack would be at risk.
    private const int MaxDepth = 5000;

    /// <summary>
    /// The size of the stack of a thread a program runs on: room for <see cref="MaxDepth"/> activations, each of which is CLR calls of its own - about 13 KB of
    /// them for an interpreted activation of a Debug build, where a thread's default 1 MB holds fewer than 100. It is reserved, and committed only as it is used.
    /// </summary>
    public const int ProgramThreadStackSize = SDK.Platform.LargeStackThread.StackSize;

    private CallStackFrame? _selected;
    private int _selectedDepth;

    // the activations compiled code made of the calls it made directly that have no frame yet, bottom first: all of them above every
    // frame, since a frame pushed above one makes the frames of them all first.
    private Light[] _lights = [];
    private int _lightCount;
    private bool _materializing;

    // how many constant folds under this stack's program are under way, on any thread: what ICallStack.Directives tests before it looks for one of its own.
    private int _folds;

    // the innermost fold under way on this thread. Per thread: a module's constants can be folded on another thread while a program runs, and that fold
    // must not change the program's comparisons.
    [ThreadStatic]
    private static Fold? t_fold;

    // the activations that last left each place of the stack an activation without a frame can be put in, a few a place (SparesAPlace), each of which the
    // next one put there that runs the same code may be made of again (TakeSpare): procedures called in turn at one place, the members a factory calls, are
    // each made again in their own. As many places as the stack was ever deep in them, whatever many calls were made, not one for each call of a recursion.
    // Let go of when the program ends (LetGoOfSparesAtTheEnd).
    private SpareActivation[] _spares = [];

    // where among _spares the activation TakeSpare took last was, for the one pushed next, which goes back there when it returns: nothing else uses a place
    // while an activation is in it. -1 when the next one pushed is not a spare.
    private int _taken = -1;

    // how many activations were made spares so far: each is numbered by it, so the one of a place with the lowest number is the one that left it longest ago.
    private long _left;

    // an activation on the stack without a frame, and where among _spares it goes when it returns; -1 for one that was not a spare. A struct, as the next one
    // is: an array of references checks the type of each reference stored in it.
    private struct Light
    {
        public ILightActivation Activation;
        public int Spare;
    }

    // a spare of a place (none while it is taken, when Activation is null), the code it runs, and the number it left the place at.
    private struct SpareActivation
    {
        public ILightActivation? Activation;
        public object? Code;
        public long Left;
    }

    /// <summary>
    /// How many spare activations each place of the stack keeps (<see cref="TakeSpare"/>): the activations of as many procedures called in turn at one place
    /// are each begun again for the next call of their own.
    /// </summary>
    internal const int SparesAPlace = 4;

    /// <summary>How many activations are on the stack, with those compiled code made without a frame.</summary>
    public new int Depth => base.Depth + _lightCount;

    // how deep the stack was when each thing that is in progress and that an error does not leave as it leaves a call began, outermost first: the activation at
    // that depth is the first of it. Locked: a debugger reads it on a thread of its own.
    private readonly List<(int Depth, StackFloorKind Kind)> _floors = [];

    /// <summary>
    /// Says that the activations pushed on <paramref name="stack"/> from now on are of <paramref name="kind"/>, until the returned scope is disposed.
    /// </summary>
    /// <param name="stack">The call stack of the session. Nothing is said of one that is not a <see cref="RuntimeCallStack"/>.</param>
    /// <param name="kind">What begins.</param>
    /// <returns>The scope, to dispose of once.</returns>
    internal static FloorScope Begins(ICallStack stack, StackFloorKind kind)
    {
        if (stack is not RuntimeCallStack runtime)
        {
            return default;
        }

        var floor = runtime.Depth;
        lock (runtime._floors)
        {
            runtime._floors.Add((floor, kind));
        }

        return new FloorScope(runtime, floor);
    }

    /// <summary>
    /// How deep the stack was when the innermost event being handled began: only the activations above it handle an error of the event's handlers.
    /// <see langword="null"/> when no event is being handled, or when a server called a member of an object since, whose error is the server's.
    /// </summary>
    internal int? EventFloor
    {
        get
        {
            lock (_floors)
            {
                return _floors is [.., (var depth, not StackFloorKind.ServerCall)] ? depth : null;
            }
        }
    }

    /// <summary>
    /// Whether the activation at <paramref name="depth"/>, counted from the bottom of the stack from <c>0</c>, is the first of the handlers of an event a server's object
    /// raised: the activations above it are the event's, and the one below it is in the call the event was raised by.
    /// </summary>
    /// <param name="depth">The activation's place, from the bottom.</param>
    public bool BeginsAnEvent(int depth)
    {
        lock (_floors)
        {
            return _floors.Contains((depth, StackFloorKind.ServerEvent));
        }
    }

    // the last one that began at the depth: the events of two threads can be over in another order than they began in. None is left of what the stack was
    // unwound under (AbandonTo), or cleared of. A loop, since a lambda that is given the floor is an object made at each raise.
    private void Ends(int floor)
    {
        lock (_floors)
        {
            var at = _floors.Count - 1;
            while (at >= 0 && _floors[at].Depth != floor)
            {
                at--;
            }

            if (at >= 0)
            {
                _floors.RemoveAt(at);
            }
        }
    }

    /// <summary>
    /// What <see cref="Begins"/> began, until it is disposed. A struct, so that raising an event allocates nothing for it.
    /// </summary>
    /// <param name="stack">The stack; <see langword="null"/> for the scope of nothing.</param>
    /// <param name="floor">How deep it was.</param>
    internal readonly struct FloorScope(RuntimeCallStack? stack, int floor) : IDisposable
    {
        /// <inheritdoc/>
        public void Dispose() => stack?.Ends(floor);
    }

    // the arrays compiled code gave an element of by reference to a call it made, each locked until the callee is off the stack (UnlockAbove, Unlock), with
    // the depth of the stack it was locked at: a callee without a frame, or one the invoker gave the element's cell to, holds no address of it that
    // its frame would lock the array by (CallStackFrame.LocksArray).
    private (VBArrayValue Array, int Depth)[] _locks = [];
    private int _lockCount;

    /// <summary>
    /// Locks <paramref name="array"/> for the call compiled code is making, which is given an element of it by reference (MS-VBAL §5.4.3.3): a <c>ReDim</c> or
    /// an <c>Erase</c> of it, or an array assigned to it, raises error 10 (<see cref="IsLocked"/>) until the callee has let go of what its variables hold, whose
    /// <c>Class_Terminate</c> finds the array locked (MS-VBA, observed in Excel). Taken with the callee on the stack, the lock ends as the callee is taken off
    /// it; taken before the invoker puts the callee there, it ends with <see cref="Unlock"/>.
    /// </summary>
    /// <param name="array">The array the element is in.</param>
    internal void Lock(VBArrayValue array)
    {
        if (_lockCount == _locks.Length)
        {
            Array.Resize(ref _locks, Math.Max(4, _locks.Length * 2));
        }

        _locks[_lockCount++] = (array, Depth);
    }

    /// <summary>
    /// Lets go of the last <paramref name="count"/> locks <see cref="Lock"/> took, which are those of the call the invoker just returned from, whether the
    /// callee raised an error or not: those taken while it ran ended with its activations.
    /// </summary>
    /// <param name="count">How many arrays were locked for the call.</param>
    internal void Unlock(int count)
    {
        while (count-- > 0)
        {
            _locks[--_lockCount] = default;
        }
    }

    /// <summary>
    /// How many times <paramref name="array"/> is locked: by each activation on the stack that locks it (<see cref="CallStackFrame.LocksArray"/>), and by each
    /// call compiled code is making that it gave an element of it to (<see cref="Lock"/>). What a SAFEARRAY of it counts as its locks.
    /// </summary>
    /// <param name="array">The array asked about.</param>
    internal int LocksOf(VBArrayValue array) => CompiledLocksOf(array) + Frames.Count(frame => frame.LocksArray(array));

    /// <summary>
    /// Whether <paramref name="array"/> is locked (<see cref="LocksOf"/>): a <c>ReDim</c> or an <c>Erase</c> of it, or an array assigned to it, raises error 10
    /// (MS-VBAL §5.4.3.3, §5.4.3.4).
    /// </summary>
    /// <param name="stack">The call stack of the session, which is a <see cref="RuntimeCallStack"/> when compiled code can lock an array.</param>
    /// <param name="array">The array asked about.</param>
    internal static bool IsLocked(ICallStack stack, VBArrayValue array)
        => stack is RuntimeCallStack runtime && runtime.CompiledLocksOf(array) > 0 || stack.Frames.Any(frame => frame.LocksArray(array));

    private int CompiledLocksOf(VBArrayValue array)
    {
        var count = 0;
        for (var at = 0; at < _lockCount; at++)
        {
            if (_locks[at].Array.SharesElementsWith(array))
            {
                count++;
            }
        }

        return count;
    }

    // the locks taken above depth: for the calls whose activations are off the stack since (PopLight, OnFramePopped, AbandonTo), or all of them
    // (OnStackCleared).
    private void UnlockAbove(int depth)
    {
        while (_lockCount > 0 && _locks[_lockCount - 1].Depth > depth)
        {
            _locks[--_lockCount] = default;
        }
    }

    /// <summary>
    /// How many more activations the stack has room for (<see cref="MaxDepth"/>).
    /// </summary>
    internal int PlacesLeft => Math.Max(0, MaxDepth - Depth);

    /// <summary>The activations on the stack, innermost first: those compiled code made without a frame are given theirs first.</summary>
    public new IReadOnlyCollection<CallStackFrame> Frames
    {
        get
        {
            MaterializeLights();
            return base.Frames;
        }
    }

    /// <summary>
    /// Puts an activation compiled code made of a call it made directly on the stack, without a frame: it is counted, and given its frame only when something
    /// is to see it (<see cref="MaterializeLights"/>).
    /// </summary>
    /// <returns>Whether there was room for it, as for a frame (<see cref="OnBeforeTryPush"/>).</returns>
    internal bool TryPushLight(ILightActivation activation)
    {
        var spare = _taken;
        _taken = -1;
        var depth = Depth;
        if (depth >= MaxDepth || !System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return false;
        }

        Debug.Assert(spare < 0 || spare / SparesAPlace == depth, "the spare taken was one of the place the activation goes in");
        if (_lightCount == _lights.Length)
        {
            Array.Resize(ref _lights, Math.Max(16, _lights.Length * 2));
        }

        // the activation's place is the depth it is pushed at, frames under it counted (TakeSpare, Spare): an activation given its frame is at that depth when
        // it returns.
        if ((depth + 1) * SparesAPlace > _spares.Length)
        {
            Array.Resize(ref _spares, Math.Max((depth + 1) * SparesAPlace, _spares.Length * 2));
        }

        ref var light = ref _lights[_lightCount++];
        (light.Activation, light.Spare) = (activation, spare);
        return true;
    }

    /// <summary>
    /// The activation running <paramref name="code"/> that last left the place of the stack the next activation without a frame goes in, when it left it
    /// returning in compiled code (<see cref="Spare"/>): the next one may be it, begun again. It is taken: an activation that is on the stack is the spare of
    /// no place, so none is made again while it runs.
    /// </summary>
    /// <param name="code">What the next activation runs (<see cref="ILightActivation.Code"/>).</param>
    /// <returns><see langword="null"/> when none is.</returns>
    internal ILightActivation? TakeSpare(object code)
    {
        var first = Depth * SparesAPlace;
        if (first >= _spares.Length)
        {
            return null;
        }

        for (var at = first; at < first + SparesAPlace; at++)
        {
            ref var spare = ref _spares[at];
            if (ReferenceEquals(spare.Code, code) && spare.Activation is { } activation)
            {
                spare.Activation = null;
                _taken = at;
                return activation;
            }
        }

        return null;
    }

    /// <summary>
    /// Takes off the stack the activation on top of it, which compiled code put there without a frame, which still has none, and which returned: it is the
    /// spare of its place (<see cref="TakeSpare"/>).
    /// </summary>
    internal void PopLight()
    {
        ref var light = ref _lights[--_lightCount];
        if (light.Spare >= 0)
        {
            ref var spare = ref _spares[light.Spare];
            (spare.Activation, spare.Left) = (light.Activation, ++_left);
        }
        else
        {
            Spare(light.Activation);
        }

        light.Activation = null!;
        UnlockAbove(Depth);
        LetGoOfSparesAtTheEnd();
    }

    /// <summary>
    /// Makes an activation compiled code put on the stack without a frame, which returned and is off the stack, the spare of the place it left
    /// (<see cref="TakeSpare"/>): one given its frame while it ran is, as one that has none (<see cref="PopLight"/>). It is kept as it is, its popped frame
    /// included: what its caller reads of its result, the caller reads after the pop, and the activation is begun again only once taken.
    /// </summary>
    /// <param name="activation">The activation.</param>
    internal void Spare(ILightActivation activation)
    {
        // where one was taken from, or where none ever was; else in place of the one that left longest ago.
        var first = Depth * SparesAPlace;
        var at = first;
        for (var other = first; other < first + SparesAPlace && _spares[at].Activation is not null; other++)
        {
            if (_spares[other].Activation is null || _spares[other].Left < _spares[at].Left)
            {
                at = other;
            }
        }

        _spares[at] = new SpareActivation { Activation = activation, Code = activation.Code, Left = ++_left };
    }

    /// <summary>
    /// Takes every activation above the first <paramref name="depth"/> off the stack, as a CLR exception goes by the call that put the first of them there
    /// (<see cref="RuntimeProcedureInvoker"/>). One without a frame is given none, and is the spare of no place, since what it holds is what the exception
    /// left; the storage of one that has a frame is freed, as when it returns.
    /// </summary>
    /// <param name="depth">How many activations the stack is left with (<see cref="Depth"/>).</param>
    /// <param name="leaving">
    /// Lets go of the object each activation that has a frame runs on, as one without does (<see cref="ILightActivation.LetGo"/>), before it is off the stack.
    /// </param>
    internal void AbandonTo(int depth, Action<CallStackFrame>? leaving = null)
    {
        while (_lightCount > 0 && Depth > depth)
        {
            _lights[--_lightCount].Activation.LetGo();
            _lights[_lightCount].Activation = null!;
        }

        while (Depth > depth && TryPeek(out var top))
        {
            leaving?.Invoke(top);
            if (!TryPop(out _))
            {
                break;
            }
        }

        UnlockAbove(depth);
        lock (_floors)
        {
            _ = _floors.RemoveAll(begun => begun.Depth > depth);
        }

        LetGoOfSparesAtTheEnd();
    }

    /// <summary>
    /// Gives each activation compiled code put on the stack without a frame its frame, bottom first, as a call through the invoker would have pushed it:
    /// whatever then looks at the stack - an error's trace, a debugger, the handler an error is looked for in, the directives of the current activation - sees
    /// every activation as the interpreter has it.
    /// </summary>
    /// <remarks>
    /// All of them or none: every frame is made before the stack changes, so one that can't be made leaves the stack as it was, every activation without a
    /// frame still on it, and counted once.
    /// </remarks>
    internal void MaterializeLights()
    {
        if (_lightCount == 0 || _materializing)
        {
            return;
        }

        var frames = new CallStackFrame[_lightCount];
        for (var i = 0; i < frames.Length; i++)
        {
            frames[i] = _lights[i].Activation.MakeFrame();
        }

        _materializing = true;
        try
        {
            _lightCount = 0;
            for (var i = 0; i < frames.Length; i++)
            {
                _ = base.TryPush(frames[i]);
                _lights[i].Activation.HeldIn(frames[i]);
                _lights[i].Activation = null!;
            }
        }
        finally
        {
            _materializing = false;
        }
    }

    /// <inheritdoc/>
    protected override void OnStackCleared()
    {
        Array.Clear(_lights, 0, _lightCount);
        _lightCount = 0;
        Array.Clear(_spares);
        UnlockAbove(-1);
        lock (_floors)
        {
            _floors.Clear();
        }
    }

    /// <inheritdoc cref="ICallStack.Current"/>
    /// <remarks>
    /// The activation on top of the stack - unless one was <see cref="Select"/>ed, and nothing has been pushed since: then the one that was.
    /// </remarks>
    public CallStackFrame? Current
    {
        get
        {
            MaterializeLights();
            return _selected is not null && Depth == _selectedDepth ? _selected : TryPeek(out var top) ? top : null;
        }
    }

    /// <summary>
    /// The procedure of the activation <see cref="Current"/> is, without making a frame of any activation that has none: the light on top, which is above
    /// every frame, or else the current frame's.
    /// </summary>
    internal SDK.Model.Symbols.Abstract.VBTypeMemberSymbol? CurrentProcedure => _lightCount > 0 ? _lights[_lightCount - 1].Activation.Procedure : Current?.Procedure;

    // the directives of the activation that runs, read as CurrentProcedure reads its procedure (the top light's, else the current frame's): what every
    // comparison made while compiled code runs reads (SDK RuntimeSessionExtensions.CurrentCompareMode), without making a frame.
    SDK.Model.Symbols.ModuleDirectives? ICallStack.Directives => _folds == 0 ? RunningDirectives : FoldingDirectives();

    private SDK.Model.Symbols.ModuleDirectives? RunningDirectives => _lightCount > 0 ? _lights[_lightCount - 1].Activation.Directives : Current?.Directives;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SDK.Model.Symbols.ModuleDirectives? FoldingDirectives()
        => t_fold is { } fold && ReferenceEquals(fold.Stack, this) ? fold.Directives : RunningDirectives;

    /// <summary>
    /// How many scopes <see cref="Under"/> opened are not disposed yet, on every thread.
    /// </summary>
    internal int FoldsUnderWay => _folds;

    /// <summary>
    /// Makes <paramref name="directives"/> what <see cref="ICallStack.Directives"/> of <paramref name="stack"/> answers on this thread, whatever is on the
    /// stack, for as long as the scope lives: a constant expression is evaluated under the <c>Option</c> directives of the module that declares it (MS-VBAL
    /// §5.2.1.1), whichever procedure runs.
    /// </summary>
    /// <remarks>
    /// Scopes nest, and each is disposed on the thread that opened it, the innermost first.
    /// </remarks>
    /// <param name="stack">The call stack of the session the expression is evaluated in.</param>
    /// <param name="directives">The directives of the declaring module.</param>
    /// <returns>The scope; disposing it puts back what was there. <see langword="null"/> for a stack that is not a <see cref="RuntimeCallStack"/>.</returns>
    internal static IDisposable? Under(ICallStack stack, SDK.Model.Symbols.ModuleDirectives directives)
        => stack is RuntimeCallStack running ? new Fold(running, directives) : null;

    private sealed class Fold : IDisposable
    {
        private readonly Fold? _outer;

        public Fold(RuntimeCallStack stack, SDK.Model.Symbols.ModuleDirectives directives)
        {
            (Stack, Directives, _outer) = (stack, directives, t_fold);
            t_fold = this;
            Interlocked.Increment(ref stack._folds);
        }

        public RuntimeCallStack Stack { get; }

        public SDK.Model.Symbols.ModuleDirectives Directives { get; }

        public void Dispose()
        {
            t_fold = _outer;
            Interlocked.Decrement(ref Stack._folds);
        }
    }

    /// <summary>
    /// Makes an activation the current one, for as long as the scope lives and until something is called: whatever runs meanwhile sees that activation's variables as if
    /// it were running in it. It is how an expression is evaluated in an activation that is not the innermost.
    /// </summary>
    /// <remarks>
    /// A call made meanwhile pushes its own activation, which is the current one while it runs; when it returns, the selected one is again. The program must be
    /// waiting - the stack is not otherwise something to look at from outside.
    /// </remarks>
    /// <param name="frame">An activation that is on the stack.</param>
    /// <returns>The scope; disposing it puts the top of the stack back.</returns>
    public IDisposable Select(CallStackFrame frame)
    {
        (_selected, _selectedDepth) = (frame, Frames.Count);
        return new Selection(this);
    }

    private sealed class Selection(RuntimeCallStack stack) : IDisposable
    {
        public void Dispose() => stack._selected = null;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// No activation is pushed past <see cref="MaxDepth"/>, nor when the thread the program runs on is near the end of its own stack: an activation is made by
    /// CLR calls, which a stack too small for the depth would overflow, ending the host without an error. Either is error 28, which the program can handle.
    /// </remarks>
    protected override bool OnBeforeTryPush(CallStackFrame frame)
    {
        // the frames of the activations below: theirs, as they are given them, are pushed where they are.
        if (_materializing)
        {
            return true;
        }

        MaterializeLights();
        return Depth < MaxDepth && System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack();
    }

    /// <inheritdoc/>
    protected override bool OnBeforeTryPop()
    {
        MaterializeLights();
        return true;
    }

    /// <inheritdoc/>
    protected override void OnFramePopped(CallStackFrame? frame)
    {
        frame?.ReleaseAll();
        UnlockAbove(Depth);
        LetGoOfSparesAtTheEnd();
    }

    // the program ended when its last activation left the stack, with a frame or without one: what it made of its compiled code is let go of with it, which a
    // session that runs other programs, or a body loaded again since, would otherwise keep, and all the run was composed of with it.
    private void LetGoOfSparesAtTheEnd()
    {
        if (base.Depth == 0 && _lightCount == 0)
        {
            Array.Clear(_spares);
        }
    }

    int ICallStack.Depth => Depth;

    ICallStackFrame? ICallStack.Current => Current;

    IEnumerable<ICallStackFrame> ICallStack.Frames => Frames;

    bool ICallStack.TryPush(ICallStackFrame frame)
        => frame is CallStackFrame concrete && TryPush(concrete);

    bool ICallStack.TryPop([NotNullWhen(true)] out ICallStackFrame? frame)
    {
        var result = TryPop(out var concrete);
        frame = concrete;
        return result;
    }
}

/// <summary>
/// What begins above the activations on a <see cref="RuntimeCallStack"/> that an error does not leave as it leaves a call.
/// </summary>
internal enum StackFloorKind
{
    /// <summary>
    /// The handlers of an event a server's object raised: a debugger shows the server's code beneath them.
    /// </summary>
    ServerEvent,

    /// <summary>
    /// The handlers of an event the session raises itself: a form's, a font's, or that of a <c>RaiseEvent</c>.
    /// </summary>
    Event,

    /// <summary>
    /// A member of an object of the session that a server calls: an error that leaves it is given to the server.
    /// </summary>
    ServerCall,
}
