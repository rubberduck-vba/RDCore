using System.Runtime.InteropServices;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using RDCore.Runtime.LanguageCore.Services;
using RDCore.SDK.Runtime;
[assembly: InternalsVisibleTo("RDCore.Runtime.Support")]
[assembly: InternalsVisibleTo("RDCore.Tests")]
[assembly: InternalsVisibleTo("DynamicProxyGenAssembly2")]

namespace RDCore.Runtime.Execution;

internal sealed class RuntimeSession(
    RuntimeEnvironmentProfile environment,
    ISessionMemoryAllocator memory,
    ISessionStorage storage,
    ISessionSymbols symbols,
    ISessionObjects objects,
    ISessionErrorState errors,
    IFileChannels files,
    ICallStack callStack,
    ISessionHalt halt,
    IReadOnlyList<ReferencePriorityInfo> references,
    IRuntimeOutput output) : IRuntimeSession
{
    public RuntimeEnvironmentProfile Environment { get; init; } = environment;
    public ISessionMemoryAllocator Memory { get; init; } = memory;
    public ISessionStorage Storage { get; init; } = storage;
    public ISessionSymbols Symbols { get; init; } = symbols;
    public ISessionObjects Objects { get; init; } = objects;
    public ISessionErrorState Errors { get; init; } = errors;
    public IFileChannels Files { get; init; } = files;
    public ISessionClock Clock { get; init; } = new SessionClock(TimeProvider.System);
    public ISessionRandomNumberGenerator RandomNumbers { get; init; } = new SessionRandomNumberGenerator();
    public ICallStack CallStack { get; init; } = callStack;
    public ISessionHalt Halt { get; init; } = halt;

    // set by the run's start, on the request's thread, and read by the program's dialogs, on its own.
    private volatile bool _runsUnattended;

    public bool RunsUnattended
    {
        get => _runsUnattended;
        set => _runsUnattended = value;
    }

    // set by the run's start, and by code run beside a stop, and read by the program's waits on the person, on its own thread.
    private volatile RunningClock? _runningClock;

    public RunningClock? RunningClock
    {
        get => _runningClock;
        set => _runningClock = value;
    }
    public IReadOnlyList<ReferencePriorityInfo> References { get; init; } = references;
    public IRuntimeOutput Output { get; init; } = output;
    public RDCore.SDK.Runtime.Libraries.ILibrarySource? Libraries { get; init; }
    public RDCore.SDK.Workspace.ProjectBuild? Build { get; init; }

    public IObjectLifecycle? Lifecycle { get; set; }

    // read at every object release: the initializer's lambda, which captures the session, is made only until the first read.
    public ISessionExternalObjects ExternalObjects
        => _externalObjects ?? LazyInitializer.EnsureInitialized(ref _externalObjects, () => new SessionExternalObjects(Turn));

    private SessionExternalObjects? _externalObjects;

    public IExternalDispatcher? External { get; set; }

    public ISessionTurn Turn { get; } = new SessionTurn(halt);

    public ICallableBindingFactory? Callables { get; set; }

    // the objects whose Terminate is running.
    private readonly HashSet<VBRuntimeObjectId> _terminating = [];

    // while a variable a definition replaced lets go of what it held, on this thread: nothing that release destroys runs a Terminate. A release another thread
    // makes meanwhile is no part of it, and runs the Terminate of what it destroys.
    [ThreadStatic]
    private static bool _resetting;

    /// <summary>
    /// Lets go of the objects <paramref name="cell"/> holds, its storage freed by a definition that replaces its variable: each reference it was is dropped,
    /// as a reset drops it - an object it held the last reference to is destroyed, and runs no <c>Terminate</c>, as nothing of a project MS-VBA resets does.
    /// </summary>
    internal void LetGoOfReplaced(IBindingHandle cell)
    {
        var resetting = _resetting;
        _resetting = true;
        try
        {
            ObjectReferences.Release(this, cell);
        }
        finally
        {
            _resetting = resetting;
        }
    }

    public bool ReleaseReference(VBRuntimeObjectId instance, IBindingHandle handle)
    {
        if (Objects.RemoveRef(instance, handle) != 0)
        {
            return false;
        }

        // the handler of an object's own Terminate holds it through Me, and lets go of it when it returns: that is not the object losing its last
        // reference, which already happened - the release that ran the handler decides what becomes of the object once it returns.
        if (_terminating.Count > 0 && _terminating.Contains(instance))
        {
            return false;
        }

        // a program that ended or was stopped lets go of nothing: no other Terminate runs (RD-VBAL §5.4.2.22), and what is left is the wipe's to let go of.
        if (Halt.Pending is not null && !_resetting)
        {
            return false;
        }

        _ = Symbols.TryGetInstance(instance, out var live);

        // a member compiled code runs on the object holds it through Me, which is counted from here on: the member's end lets go of it.
        if (live is ObjectInstance { Lent: { } running })
        {
            running.HoldMe();
            return false;
        }

        // MS-VBAL §5.3.1.10: Terminate runs while the object is still whole, and may give it a reference again; an
        // object that has one is not destroyed, and is a candidate again when it next loses its last. An error the
        // handler leaves unhandled ends the program, whatever handler the code that let go of the object has (MS-VBA,
        // observed in Excel): a release has no result to carry it in, so it is recorded, and the executor stops with it.
        if (!_resetting && Lifecycle is { } lifecycle && !(lifecycle is ClassLifecycle && live is not null && !ClassLifecycle.HandlesTerminate(live))
            && Objects.TryBeginTerminate(instance))
        {
            _terminating.Add(instance);
            try
            {
                if (lifecycle.Terminate(instance) is { IsError: true, ErrorInfo: { } unhandled })
                {
                    Errors.RaiseUntrappable(unhandled);
                }
            }
            finally
            {
                _terminating.Remove(instance);
            }

            // the handler ended the program, or stopped it: what the object holds is not let go of either.
            if (Halt.Pending is not null)
            {
                return false;
            }
        }

        if (Objects.RefCount(instance) != 0)
        {
            return false;
        }

        // the object is going away: nothing of it handles an event any more, and then what it held is let go of, which can be what destroys that in turn - an
        // event the Class_Terminate of an object it held raises is not heard by it (MS-VBA, observed in Excel).
        Objects.DetachSubscriber(instance);
        ReleaseFieldsOf(instance, live);

        // an object that something outside the workspace holds is let go of by it when the program lets go: that is the Release of a COM object.
        ExternalObjects.Release(instance);

        return Objects.TryRemoveObject(instance) && Symbols.DestroyInstance(instance);
    }

    // an object's variables hold the objects they were set to, and cease to when it does (MS-VBAL §2.3: the variables
    // of an object have the extent of the object) - an object field, and the objects a Variant, an array or a record
    // field holds. A field that holds nothing it counted, or no object, releases nothing.
    private void ReleaseFieldsOf(VBRuntimeObjectId instance, IObjectInstance? live)
    {
        if (live is null)
        {
            return;
        }

        if (live is not ObjectInstance { HoldsNoObject: true })
        {
            ReleaseVariablesOf(live);
        }

        // what the object holds that is no variable of its class: the members of a collection, which is no object of VBA code.
        Objects.NotifyDestroying(instance);
        if (live is not ObjectInstance { Traits.IsVbaCode: true })
        {
            (Objects as SessionObjects)?.NotifyDestroyingLibraryObject(instance);
        }
    }

    private void ReleaseVariablesOf(IObjectInstance live)
    {
        // the fields the object holds (IObjectInstance.Fields): a field removed from its class still holds what it was set to. A field whose binding nothing
        // asked for holds its initial value, which holds no object.
        var fields = live.Fields;
        for (var i = 0; i < fields.Count; i++)
        {
            if (live.TryGetBinding(fields[i], out var value))
            {
                ObjectReferences.Release(this, value);
            }
        }

        // the Static locals of its members are the object's too (MS-VBA).
        foreach (var local in live.StaticLocals)
        {
            if (live.TryGetBinding(local, out var value))
            {
                ObjectReferences.Release(this, value);
            }
        }
    }
}

internal sealed class SessionHalt : ISessionHalt
{
    // what asks the program to stop: handlers of its events and what stops it from outside do, on threads of their own.
    private readonly Lock _asking = new();

    public RuntimeHaltKind? Pending { get; private set; }

    public SourceLocation? Location { get; private set; }

    public void Request(RuntimeHaltKind kind, SourceLocation? location = null)
    {
        // the first request stands: what unwinds a program that is stopping is not another reason to stop it.
        lock (_asking)
        {
            if (Pending is not null)
            {
                return;
            }

            Pending = kind;
            Location = location;
            Changed();
        }
    }

    /// <summary>
    /// The program ends as an <c>End</c> ends it, also when a break was asked for. An end that was asked for already stands, with its exit code.
    /// </summary>
    internal void EndTheProgram()
    {
        lock (_asking)
        {
            if (Pending is not RuntimeHaltKind.End)
            {
                (Pending, Location) = (RuntimeHaltKind.End, null);
                Changed();
            }
        }
    }

    public int ExitCode { get; private set; }

    public void RequestEnd(int exitCode, SourceLocation? location = null)
    {
        lock (_asking)
        {
            if (Pending is not null)
            {
                return;
            }

            Request(RuntimeHaltKind.End, location);
            ExitCode = exitCode;
        }
    }

    private StepKind? _step;
    private int _stepDepth;

    // whether a step is asked for, as compiled code running on the program's thread reads it, while the debugger's thread asks for one - a pause is one.
    private volatile bool _stepping;

    public void Clear()
    {
        lock (_asking)
        {
            Pending = null;
            Location = null;
            ExitCode = 0;
        }

        (_step, _stepping) = (null, false);
        _lastWaitedAt = null;
        Changed();
    }

    public IExecutionGate? Gate
    {
        get => _gate;
        set
        {
            _gate = value;
            Changed();
        }
    }

    private IExecutionGate? _gate;

    // how many times what the interpreter is wanted for changed: a gate given or taken, a step asked for or taken, the program asked to
    // stop. Read by the program's thread while the debugger's thread changes it.
    private int _changes;

    private void Changed() => Interlocked.Increment(ref _changes);

    /// <summary>
    /// A number that is the same for as long as the interpreter is wanted for the same things (<see cref="WantsInterpreter"/>): no gate given or taken, no
    /// step asked for or taken, no breakpoint set or cleared, and the program not asked to stop. Compiled code that found it need not hand a call to the
    /// interpreter compares this number at
    /// each call instead of asking again.
    /// </summary>
    internal int Epoch => Volatile.Read(ref _changes) + _breakpoints.Version;

    // under a debugger, compiled code runs on until something only the interpreter can do is asked for: a breakpoint, set anywhere, or a step - which a pause
    // is too, a step into whatever runs next.
    public bool WantsInterpreter => Gate is not null && (_stepping || Breakpoints.HasAny);

    public IBreakpointTable Breakpoints => _breakpoints;

    private readonly BreakpointTable _breakpoints = new();

    public void RequestStep(StepKind kind, int callDepth)
    {
        (_step, _stepDepth) = (kind, callDepth);
        _stepping = true;
        Changed();
    }

    public bool TakeStep(int callDepth)
    {
        if (_step is not { } step)
        {
            return false;
        }

        var due = step switch
        {
            StepKind.Into => true,
            StepKind.Over => callDepth <= _stepDepth,
            StepKind.Out => callDepth < _stepDepth,
            _ => false,
        };

        if (due)
        {
            (_step, _stepping) = (null, false);
            Changed();
        }

        return due;
    }

    // a program that is already being stopped does not wait again at whatever unwinds it.
    public bool TrySuspend(RuntimeHaltKind kind, SourceLocation? location)
    {
        if (Pending is not null || Gate is not { } gate)
        {
            return false;
        }

        _ = Interlocked.Increment(ref _suspensions);
        return gate.Suspend(kind, location) is SuspensionDecision.Resume;
    }

    private int _suspensions;

    /// <summary>
    /// How many times the program has waited: what compiled code that made a call compares, to know whether a debugger was given the program while the
    /// callee ran - and may have changed the caller's variables.
    /// </summary>
    internal int Suspensions => Volatile.Read(ref _suspensions);

    public ErrorBreakMode BreakOnErrors { get; set; }

    public IVBRaisableError? StoppedOnError { get; private set; }

    public BreakpointConditionFailure? StoppedOnCondition { get; private set; }

    // set before the program waits and left until it is resumed, as StoppedOnError is.
    public bool TrySuspendOnCondition(BreakpointConditionFailure failure, SourceLocation? location)
    {
        StoppedOnCondition = failure;
        try
        {
            return TrySuspend(RuntimeHaltKind.Break, location);
        }
        finally
        {
            StoppedOnCondition = null;
        }
    }

    private IVBRaisableError? _lastWaitedAt;

    public bool TrySuspendOnError(IVBRaisableError error, bool handled)
    {
        // the mode is said from another thread while the program runs: it is read once, so that the error is judged by one mode.
        var mode = BreakOnErrors;
        if (mode is ErrorBreakMode.None
            || (mode is ErrorBreakMode.Unhandled && handled)
            || ReferenceEquals(_lastWaitedAt, error))
        {
            return false;
        }

        _lastWaitedAt = error;

        // set before the program waits and left until it is resumed: whoever sees the program wait asks why.
        StoppedOnError = error;
        try
        {
            return TrySuspend(RuntimeHaltKind.Break, error.Location);
        }
        finally
        {
            StoppedOnError = null;
        }
    }
}

/// <summary>
/// Tracks each live object's roots: the <see cref="IBindingHandle"/>s currently holding a reference to it (<see cref="ObjectHolders"/>). The reference
/// count is how many times they hold it, read from the holders themselves: a counter kept beside them could drift from them.
/// </summary>
internal sealed class SessionObjects : ISessionObjects
{
    /// <summary>
    /// The table of the session's objects, which its symbols keep the instances of the objects in.
    /// </summary>
    internal LiveObjects Live { get; } = new();

    private readonly HashSet<VBRuntimeObjectId> _terminating = [];
    private readonly Dictionary<VBRuntimeObjectId, EventSubscription[]> _subscribers = [];
    private readonly List<Action<VBRuntimeObjectId>> _destroying = [];
    private readonly List<IBindingHandle> _temporaries = [];

    public int TemporaryCount => _temporaries.Count;

    public void PushTemporary(IBindingHandle cell) => _temporaries.Add(cell);

    public IBindingHandle? PopTemporary()
    {
        if (_temporaries.Count == 0)
        {
            return null;
        }

        var cell = _temporaries[^1];
        _temporaries.RemoveAt(_temporaries.Count - 1);
        return cell;
    }

    // the cell of a temporary let go of, which holds nothing: a loop of statements that each hold one object holds them all in the one cell.
    private ValueBindingHandle? _spareTemporary;

    /// <summary>
    /// Takes the cell of a temporary let go of (<see cref="KeepSpareTemporary"/>), to hold another in.
    /// </summary>
    /// <returns>The cell, which is the caller's; <see langword="null"/> when there is none.</returns>
    internal ValueBindingHandle? TakeSpareTemporary()
    {
        var spare = _spareTemporary;
        _spareTemporary = null;
        return spare;
    }

    /// <summary>
    /// Keeps the cell of a temporary let go of, for the next one (<see cref="TakeSpareTemporary"/>).
    /// </summary>
    /// <param name="cell">The cell, which is in no object's holders, nor in the temporaries. It is made to hold <c>Nothing</c>.</param>
    internal void KeepSpareTemporary(ValueBindingHandle cell)
    {
        cell.Store(VBObjectValue.Nothing.RuntimeValue, isKnown: true);
        _spareTemporary = cell;
    }

    public void OnDestroying(Action<VBRuntimeObjectId> release) => _destroying.Add(release);

    /// <summary>
    /// How many handlers let go of what a destroyed object holds (<see cref="OnDestroying"/>).
    /// </summary>
    internal int DestroyingHandlerCount => _destroying.Count + _destroyingLibraryObject.Count;

    /// <summary>
    /// How many objects the session has.
    /// </summary>
    internal int ObjectCount => Live.CountedObjects;

    private readonly List<Action<VBRuntimeObjectId>> _destroyingLibraryObject = [];

    /// <summary>
    /// Has <paramref name="release"/> called with each object of a library's class that is destroyed, as <see cref="OnDestroying"/> has one called with every
    /// object: what a library keeps of its own objects, which an object of a class of VBA code is none of.
    /// </summary>
    /// <param name="objects">The session's objects.</param>
    /// <param name="release">What lets go of what the library keeps of the object.</param>
    internal static void OnDestroyingLibraryObject(ISessionObjects objects, Action<VBRuntimeObjectId> release)
    {
        if (objects is SessionObjects known)
        {
            known._destroyingLibraryObject.Add(release);
        }
        else
        {
            objects.OnDestroying(release);
        }
    }

    public void NotifyDestroying(VBRuntimeObjectId instance) => Notify(_destroying, instance);

    internal void NotifyDestroyingLibraryObject(VBRuntimeObjectId instance) => Notify(_destroyingLibraryObject, instance);

    private static void Notify(List<Action<VBRuntimeObjectId>> handlers, VBRuntimeObjectId instance)
    {
        // by their place, as many as there are now: a handler that lets go of what the object holds can destroy another object, which notifies again, and a
        // handler is never taken off.
        for (int i = 0, count = handlers.Count; i < count; i++)
        {
            handlers[i](instance);
        }
    }

    public VBRuntimeObjectId CreateObject()
    {
        var id = new VBRuntimeObjectId();
        Live.Add(id).IsCounted = true;
        return id;
    }

    private bool TryGetRoots(VBRuntimeObjectId instance, [NotNullWhen(true)] out ObjectHolders? roots)
        => Live.TryGet(instance, out roots) && roots.IsCounted;

    public void AddRef(VBRuntimeObjectId instance, IBindingHandle handle)
    {
        if (TryGetRoots(instance, out var roots))
        {
            roots.Add(handle);
        }
    }

    public int RemoveRef(VBRuntimeObjectId instance, IBindingHandle handle)
    {
        if (!TryGetRoots(instance, out var roots))
        {
            return 0;
        }

        roots.Remove(handle);
        return roots.Count;
    }

    public bool IsHeldBy(VBRuntimeObjectId instance, IBindingHandle handle) => TryGetRoots(instance, out var roots) && roots.Contains(handle);

    public int RefCount(VBRuntimeObjectId instance) => TryGetRoots(instance, out var roots) ? roots.Count : 0;

    public bool TryBeginTerminate(VBRuntimeObjectId instance) => TryGetRoots(instance, out _) && _terminating.Add(instance);

    public void AttachEventHandlers(VBRuntimeObjectId source, VBRuntimeObjectId subscriber, Symbol variable)
    {
        // an assignment moves the variable to the end of the order, so it is detached before it is attached again.
        DetachEventHandlers(source, subscriber, variable);
        // copy on write: a raise holds the array it started with.
        var subscriptions = _subscribers.TryGetValue(source, out var held) ? held : [];
        _subscribers[source] = [.. subscriptions, new EventSubscription(subscriber, variable)];
        if (Live.TryGet(subscriber, out var entry))
        {
            entry.Subscribes = true;
        }
    }

    public void DetachEventHandlers(VBRuntimeObjectId source, VBRuntimeObjectId subscriber, Symbol variable)
    {
        if (_subscribers.TryGetValue(source, out var subscriptions))
        {
            _subscribers[source] = Without(subscriptions, subscription => IsSubscription(subscription, subscriber, variable));
        }
    }

    // an object that handles no event is most objects: the sources are searched only for one that was attached to any.
    public void DetachSubscriber(VBRuntimeObjectId subscriber)
    {
        if (_subscribers.Count > 0 && Live.TryGet(subscriber, out var entry) && entry.Subscribes)
        {
            DetachEverywhere(subscriber);
        }
    }

    private void DetachEverywhere(VBRuntimeObjectId subscriber)
    {
        // a slot is overwritten through its ref, which the enumeration does not notice, and an array is made only for a source the object subscribed to.
        foreach (var (source, subscriptions) in _subscribers)
        {
            if (IndexOf(subscriptions, subscriber) >= 0)
            {
                CollectionsMarshal.GetValueRefOrNullRef(_subscribers, source) = Without(subscriptions, subscription => subscription.Subscriber.Equals(subscriber));
            }
        }
    }

    private static int IndexOf(EventSubscription[] subscriptions, VBRuntimeObjectId subscriber)
    {
        for (var i = 0; i < subscriptions.Length; i++)
        {
            if (subscriptions[i].Subscriber.Equals(subscriber))
            {
                return i;
            }
        }

        return -1;
    }

    public IReadOnlyList<EventSubscription> EventSubscribers(VBRuntimeObjectId source)
        => _subscribers.TryGetValue(source, out var subscriptions) ? subscriptions : [];

    // the array itself when nothing is removed.
    private static EventSubscription[] Without(EventSubscription[] subscriptions, Func<EventSubscription, bool> remove)
        => subscriptions.Any(remove) ? [.. subscriptions.Where(subscription => !remove(subscription))] : subscriptions;

    // a Uri's fragment is where a symbol's identity lives, so the variable is compared by its SemanticId.
    private static bool IsSubscription(EventSubscription subscription, VBRuntimeObjectId subscriber, Symbol variable)
        => subscription.Subscriber.Equals(subscriber) && subscription.Variable.SemanticId.Equals(variable.SemanticId);

    public bool TryRemoveObject(VBRuntimeObjectId instance)
    {
        if (TryGetRoots(instance, out var roots) && roots.Count == 0)
        {
            _terminating.Remove(instance);
            _subscribers.Remove(instance);
            roots.IsCounted = false;
            Live.RemoveIfUnused(roots);
            return true;
        }
        return false;
    }

    public void Clear()
    {
        Live.StopCounting();
        _terminating.Clear();
        _subscribers.Clear();
        _temporaries.Clear();
    }
}

/// <param name="storage">
/// The session's value storage — a program-lifetime declaration (a standard module's or the global
/// scope's <see cref="SymbolKindExt.Field"/>/<see cref="SymbolKindExt.Variable"/>, and a <c>Static</c>
/// local — RD-VBAL's <em>static locals heap</em> lives at module level too) is allocated storage here
/// the moment it's <see cref="TryDefine"/>d, per <strong>RD-VBAL §2.3.1.2</strong>.
/// </param>
/// <param name="callStack">
/// The session's call stack — an ordinary (non-<c>Static</c>) local's storage is instead allocated per
/// activation, on the current <see cref="ICallStackFrame"/>, when a procedure call pushes one.
/// </param>
/// <param name="table">The declared symbols.</param>
/// <param name="objects">
/// The session's live objects, each with its own instance: apart from the symbols, of which there is one for each declared field, shared by every
/// instance of the class.
/// </param>
internal sealed class SessionSymbols(ISessionStorage storage, RuntimeCallStack callStack, SymbolTable table, LiveObjects objects) : ISessionSymbols
{
    /// <inheritdoc/>
    public IVariableDefaults? Defaults { get; set; }

    private VBTypedValue DefaultValueOf(Symbol variable)
        => Defaults?.DefaultValueOf(variable) ?? ((ITypedSymbol)variable).ResolvedType.DefaultValue;

    // a stable component for the session's lifetime — unlike the compile-time name lookup below, the
    // symbol->address map it owns must survive a scope-tree rebuild, not be discarded with it.
    private RuntimeSymbolResolver? _sessionBindingsField;
    private RuntimeSymbolResolver SessionBindings => _sessionBindingsField ??= new RuntimeSymbolResolver(table.Names, storage);

    private CallStackAwareSymbolResolver? _bindingsField;
    private CallStackAwareSymbolResolver Bindings => _bindingsField ??= new CallStackAwareSymbolResolver(callStack, SessionBindings, this);

    /// <summary>
    /// The cell the session holds a variable of a module, or a <c>Static</c> variable of a procedure of a standard module, in: where the resolver finds it
    /// for an activation that is a call on no object, whatever activation is current.
    /// </summary>
    /// <returns><see langword="false"/> when the session holds no storage for it.</returns>
    internal bool TryGetSessionCell(Symbol variable, [NotNullWhen(true)] out IBindingHandle? cell)
    {
        cell = null;
        return SessionBindings.TryGetAddress(variable, out var address) && SessionBindings.TryRead(address, out cell) && cell is not null;
    }

    /// <summary>
    /// Has the session give addresses of the process's own memory (address mode, <see cref="Memory.SessionStorage.GivesProcessAddresses"/>): the variables
    /// of its modules of a fixed-width intrinsic type, an <c>Enum</c>, a <c>String</c>, a record or an array type (not a <c>Variant</c> or an object reference)
    /// move to its native memory (<see cref="Memory.NativeImages"/>), whose addresses are the process's, holding what they hold; so do the <c>Static</c> locals
    /// of its standard modules' procedures, and the arrays of both. They were made when they were defined, or by a program the session ran before; what such a
    /// program was given an address of (an element of an array, a field of an object that lives on) is given another, in native memory, the next time one is
    /// asked for.
    /// </summary>
    internal void EnterAddressMode()
    {
        if (storage is not Memory.SessionStorage { GivesProcessAddresses: false } session)
        {
            return;
        }

        session.GivesProcessAddresses = true;

        // a Static local is no symbol of the table: it is found among the locals of each procedure, as ResetStorage finds it.
        foreach (var variable in table.ModuleLevelSymbols.Concat(table.All().OfType<VBTypeMemberSymbol>().SelectMany(StaticsOf))
            .Where(variable => variable is ITypedSymbol { ResolvedType: var type } && MovesToNativeMemory(type)).ToList())
        {
            if (TryGetSessionCell(variable, out var cell))
            {
                _ = SessionBindings.TryAllocate(variable, ((ITypedSymbol)variable).ResolvedType.CreateValue(new ValueBindingHandle(cell.Value)), out _);
            }
        }

        session.ForgetElementBlocks();
        foreach (var instance in objects.Instances)
        {
            instance.ForgetAddresses();
        }
    }

    // a fixed-width intrinsic, an enumeration (a Long, MS-VBAL §5.2.3.4), a String, a record, an array: a Variant or an object reference keeps its cell
    // (address mode keeps no image of either).
    private static bool MovesToNativeMemory(VBType type)
        => Frames.ScalarPayload.IsScalar(VBEnumType.AsDeclaredType(type)) || type is VBStringType or VBFixedStringType or VBUserDefinedType
            or VBFixedSizeArrayType or VBArrayType;

    // a module is defined again by one request while a program that waits is asked what was edited by another.
    private readonly Lock _resetLock = new();
    private ImmutableArray<Symbol> _valuesReset = [];

    /// <inheritdoc/>
    public IReadOnlyList<Symbol> ValuesReset
    {
        get
        {
            lock (_resetLock)
            {
                return _valuesReset;
            }
        }
    }

    // the definitions held while a program is in progress, by the identity of the variable they would replace, each with the scope it is defined in.
    private ImmutableDictionary<string, (Symbol Symbol, ScopeKind Scope)> _held = ImmutableDictionary<string, (Symbol, ScopeKind)>.Empty;

    // set by the program's start, cleared by the release at its end (ApplyHeldDefinitions), read by the definitions of the requests that edit it meanwhile:
    // read and written with _resetLock held, so that a definition is either held before the release takes what is held, or applied as it arrives.
    private bool _holdsStoredValues;

    /// <inheritdoc/>
    public bool HoldsStoredValues
    {
        get
        {
            lock (_resetLock)
            {
                return _holdsStoredValues;
            }
        }
        set
        {
            lock (_resetLock)
            {
                _holdsStoredValues = value;
            }
        }
    }

    /// <summary>
    /// What lets go of the objects a variable holds when its storage is freed by a definition that replaces it, as a reset lets go of them: set by the
    /// session, which counts their references.
    /// </summary>
    internal Action<IBindingHandle>? LettingGo { get; set; }

    /// <inheritdoc/>
    public IReadOnlyList<Symbol> HeldDefinitions
    {
        get
        {
            lock (_resetLock)
            {
                return [.. _held.Values.Select(held => held.Symbol)];
            }
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<Symbol> ApplyHeldDefinitions()
    {
        ImmutableDictionary<string, (Symbol Symbol, ScopeKind Scope)> held;
        ImmutableDictionary<SemanticId, VBLocalVariableSymbol> statics;
        lock (_resetLock)
        {
            (held, _held, statics, _heldStatics, _holdsStoredValues) = (_held, _held.Clear(), _heldStatics, _heldStatics.Clear(), false);
        }

        // a program that ran with no definition made meanwhile holds none, which is most runs: its end has nothing to apply.
        if (held.IsEmpty && statics.IsEmpty)
        {
            return [];
        }

        foreach (var original in statics.Values)
        {
            Retired(original);
        }

        var applied = new List<Symbol>();
        // a held Type before its fields, which a field held with it adds to or replaces.
        foreach (var (symbol, scope) in held.Values.OrderBy(held => held.Symbol is VBUserDefinedTypeFieldSymbol))
        {
            if (table.TryGet(symbol, scope, out var existing) ? Replaced(existing, symbol, scope) : TryDefine(symbol, scope))
            {
                applied.Add(symbol);
            }
        }

        return applied;
    }

    public bool TryDefine(Symbol symbol, ScopeKind scope)
    {
        if (HeldWithItsType(symbol, scope))
        {
            return true;
        }

        if (!TryDeclare(symbol, scope))
        {
            return false;
        }

        AllocateStorageOf(symbol, scope);
        return true;
    }

    private bool TryDeclare(Symbol symbol, ScopeKind scope)
    {
        if (!table.TryAdd(symbol, scope))
        {
            return false;
        }

        if (scope is ScopeKind.Instance)
        {
            _ = Interlocked.Increment(ref _instanceFieldsDefined);
        }

        return true;
    }

    /// <summary>
    /// Defines again symbols that were undefined, with nothing else changed since: all of them are declared, in the scopes they were in, before any is given its
    /// storage.
    /// </summary>
    /// <remarks>
    /// A variable's storage is laid out by what its declaration names, a <c>Type</c> or a constant: with every name there, and bound as it was, the order of the
    /// symbols doesn't matter.
    /// </remarks>
    /// <param name="symbols">The symbols, in any order.</param>
    /// <param name="scopes">The scopes of the session when it had them.</param>
    internal void DefineAgain(IReadOnlyList<Symbol> symbols, ScopeTree scopes)
    {
        foreach (var symbol in symbols)
        {
            _ = TryDeclare(symbol, symbol.ScopeKind);
        }

        table.Restore(scopes);
        foreach (var symbol in symbols)
        {
            AllocateStorageOf(symbol, symbol.ScopeKind);
        }
    }

    // instance fields need a live object to allocate into (a later, separate concern); an
    // ordinary local lives on the call stack frame, allocated per activation, not here. A Const
    // is a compile-time substitution, never a runtime address, regardless of scope. A Static
    // local is the one ScopeKind.Local exception: it's allocated here, same as a module field, so
    // it keeps its value between calls instead of being torn down when its frame pops.
    private void AllocateStorageOf(Symbol symbol, ScopeKind scope)
    {
        var isStaticLocal = scope is ScopeKind.Local && symbol is VBLocalVariableSymbol { IsStatic: true };
        if ((scope is ScopeKind.Module or ScopeKind.Global || isStaticLocal)
            && symbol is ITypedSymbol
            && symbol.Kind is SymbolKindExt.Field or SymbolKindExt.Variable)
        {
            AllocateInitial(symbol);
        }
    }

    // gives a variable the storage it starts with, as it was defined.
    private void AllocateInitial(Symbol variable)
    {
        var initial = DefaultValueOf(variable);
        _ = SessionBindings.TryAllocate(variable, initial, out _);
        StartsAs(variable, initial);
    }

    // the variables given a large array since a run last reserved the memory of them all, by their identity: nearly every program has none.
    private ImmutableDictionary<SemanticId, Symbol> _largeArrays = ImmutableDictionary<SemanticId, Symbol>.Empty;

    // remembers a variable of the session's storage that was given a large array to start as (VBArrayValue.IsLarge), whose memory the next run reserves
    // (TryReserveLargeArrays): so a run looks for none among the variables of the program.
    internal void StartsAs(Symbol variable, VBTypedValue initial)
    {
        if (initial is VBArrayValue { IsLarge: true })
        {
            lock (_resetLock)
            {
                _largeArrays = _largeArrays.SetItem(variable.SemanticId, variable);
            }
        }
    }

    // reserves the memory of the large arrays the variables of the modules were given since the last run that did (ArrayMemory). False when there is none
    // for one of them: the program does not start, and the next run tries again.
    internal bool TryReserveLargeArrays(IRuntimeSession session)
    {
        var arrays = _largeArrays;
        if (arrays.IsEmpty)
        {
            return true;
        }

        foreach (var variable in arrays.Values)
        {
            if (TryGetSessionCell(variable, out var cell) && cell.Value is VBRuntimeValue<VBRuntimeArrayValue> { StoredValue.Array: var array }
                && !ArrayMemory.TryReserve(session, array))
            {
                return false;
            }
        }

        lock (_resetLock)
        {
            // one that was given its array meanwhile is the next run's.
            if (ReferenceEquals(_largeArrays, arrays))
            {
                _largeArrays = _largeArrays.Clear();
            }
        }

        return true;
    }

    /// <summary>
    /// The declared symbols this session shares with the ones composed over the same table.
    /// </summary>
    internal SymbolTable Table => table;

    /// <summary>
    /// Allocates the storage of every declared symbol that lives as long as the program, which <see cref="TryDefine"/> does for the ones it is given:
    /// for a session composed over a table that is already declared.
    /// </summary>
    /// <remarks>
    /// Done once <see cref="Defaults"/> is in place, for it is what the storage starts as.
    /// </remarks>
    internal void AllocateDeclaredStorage()
    {
        foreach (var symbol in table.All())
        {
            AllocateStorageOf(symbol, symbol.ScopeKind);
        }
    }

    public bool TryUndefine(Symbol symbol, ScopeKind scope)
    {
        if (!table.Remove(symbol, scope))
        {
            return false;
        }

        // the storage the definition allocated (a module field, a Static local) is freed here,
        // since nothing can reach it by name any more. A declaration that is given none may have a namesake that is.
        if (symbol.Kind is SymbolKindExt.Field or SymbolKindExt.Variable)
        {
            SessionBindings.TryDeallocate(symbol);
        }

        return true;
    }

    public bool TryRedefine(Symbol symbol, ScopeKind scope)
    {
        if (!table.TryGet(symbol, scope, out var existing))
        {
            return false;
        }

        // a Type defined again while a program is in progress keeps the fields it has: the values of it the program holds are laid out by them. Its definition
        // is held, and is applied when the program is over; the Type declared as it was again takes the hold back.
        if (existing is VBUserDefinedTypeMemberSymbol type && symbol is VBUserDefinedTypeMemberSymbol edited)
        {
            var unchanged = HasTheFieldsOf(type, edited);
            var typeKey = existing.Uri.ToString();
            lock (_resetLock)
            {
                if (unchanged)
                {
                    // the Type as it was: its fields held with it go with the hold.
                    _held = _held.RemoveRange([typeKey, .. _held.Where(held => held.Value.Symbol is VBUserDefinedTypeFieldSymbol && held.Value.Symbol.ParentUri.ToString() == typeKey)
                        .Select(held => held.Key)]);
                }
                else if (_holdsStoredValues)
                {
                    _held = _held.SetItem(typeKey, (symbol, scope));
                    return true;
                }
            }
        }

        if (HeldWithItsType(symbol, scope))
        {
            return true;
        }

        // a procedure defined again: its Statics are storage kept by their identity, which a Static declared as another type, or removed, is no storage of.
        if (existing is VBTypeMemberSymbol procedure && symbol is VBTypeMemberSymbol editedProcedure)
        {
            RetireStatics(procedure, editedProcedure);
        }

        var key = existing.Uri.ToString();
        var sameType = existing is ITypedSymbol { ResolvedType: var before } && symbol is ITypedSymbol { ResolvedType: var after } && IsSameType(before, after);

        // while a program is in progress, what a variable holds is not let go of: a definition of another type is held, and the variable stays as it was. Held
        // is told first, with the lock held, as the release at the program's end tells it - and before the session's storage is read, which a running program
        // allocates its Statics in on its own thread. A variable of a module, or a global, was given its storage when it was defined; a field of a Type or of a
        // class holds none of the session's.
        if (existing is ITypedSymbol and not VBUserDefinedTypeFieldSymbol && existing.Kind is SymbolKindExt.Field or SymbolKindExt.Variable
            && scope is ScopeKind.Module or ScopeKind.Global)
        {
            lock (_resetLock)
            {
                if (_holdsStoredValues && !sameType)
                {
                    _held = _held.SetItem(key, (symbol, scope));
                    return true;
                }

                if (_holdsStoredValues)
                {
                    // the variable declared as it was: a definition held for it is taken back, and it keeps its storage.
                    _held = _held.Remove(key);
                    table.Replace(symbol, scope);
                    return true;
                }
            }
        }

        // the same declaration, written again: a variable that holds storage and is declared as the type it was.
        // Anything else is a different variable - or no variable - and is replaced the long way.
        var sameDeclaration = sameType && SessionBindings.TryGetAddress(existing, out _);
        if (!sameDeclaration)
        {
            return Replaced(existing, symbol, scope);
        }

        // the variable declared as it was: a definition held for it is taken back.
        lock (_resetLock)
        {
            _held = _held.Remove(key);
        }

        // storage is keyed by the symbol's semantic identity, which the newest definition shares, so replacing the
        // symbol itself leaves what it holds where it is.
        table.Replace(symbol, scope);
        return true;
    }

    // a field of a Type held as it was is held with it: the table has the Type's fields as the Type has them, which are what the program's values of it are
    // laid out by, and what the edits made while it waits are told by.
    private bool HeldWithItsType(Symbol symbol, ScopeKind scope)
    {
        if (symbol is not VBUserDefinedTypeFieldSymbol)
        {
            return false;
        }

        lock (_resetLock)
        {
            if (!_held.ContainsKey(symbol.ParentUri.ToString()))
            {
                return false;
            }

            _held = _held.SetItem(symbol.Uri.ToString(), (symbol, scope));
            return true;
        }
    }

    // whether a Type, defined again, has the fields it had, in the order it had them, each of the type it was.
    private static bool HasTheFieldsOf(VBUserDefinedTypeMemberSymbol type, VBUserDefinedTypeMemberSymbol edited)
        => type.Members.Length == edited.Members.Length
            && type.Members.Zip(edited.Members).All(pair => string.Equals(pair.First.Name, pair.Second.Name, StringComparison.OrdinalIgnoreCase)
                && IsSameType(pair.First.ResolvedType, pair.Second.ResolvedType));

    // the Static variables a procedure declares.
    private static IEnumerable<VBLocalVariableSymbol> StaticsOf(VBTypeMemberSymbol member)
        => MemberLocals.Of(member).OfType<VBLocalVariableSymbol>().Where(local => local.IsStatic);

    // the Statics held as they were while a program is in progress, by identity: each as it was declared when it was given its storage.
    private ImmutableDictionary<SemanticId, VBLocalVariableSymbol> _heldStatics = ImmutableDictionary<SemanticId, VBLocalVariableSymbol>.Empty;

    // the Statics of a procedure whose storage its edited definition no longer declares as it is - one given another type, or removed - let go of what they
    // hold, as a variable a definition replaces does, and the procedure's next call gives one it declares storage of the type it is declared as. While a
    // program is in progress, that is held until the program is over (ApplyHeldDefinitions), and the Static declared as it was again takes it back.
    // edited is null for a procedure that is removed.
    internal void RetireStatics(VBTypeMemberSymbol procedure, VBTypeMemberSymbol? edited)
    {
        var declared = (edited is null ? [] : StaticsOf(edited)).ToDictionary(local => local.SemanticId);
        foreach (var current in StaticsOf(procedure))
        {
            // a Static held as it was is what its storage was given as, whatever the procedure was defined as since.
            VBLocalVariableSymbol original;
            lock (_resetLock)
            {
                original = _heldStatics.GetValueOrDefault(current.SemanticId) ?? current;
            }

            if (declared.TryGetValue(original.SemanticId, out var now) && IsSameType(original.ResolvedType, now.ResolvedType))
            {
                lock (_resetLock)
                {
                    _heldStatics = _heldStatics.Remove(original.SemanticId);
                }

                continue;
            }

            // held or retired is told first, with the lock held, and before anything of the program's storage is read: a program in progress - running, on a
            // thread of its own - allocates Statics and makes and lets go of objects as it goes, so whether anything holds this one is left for the release,
            // which runs when the program is over (ApplyHeldDefinitions). A Static held that held nothing is retired as nothing.
            lock (_resetLock)
            {
                if (_holdsStoredValues)
                {
                    _heldStatics = _heldStatics.SetItem(original.SemanticId, original);
                    continue;
                }

                _heldStatics = _heldStatics.Remove(original.SemanticId);
            }

            // no program is in progress: a Static of a module's procedure has storage of the session's, and one of a class's member called on an object the
            // object's (MS-VBA: each object has its own).
            if (SessionBindings.TryGetAddress(original, out _) || objects.Instances.Any(instance => instance.HoldsStatic(original)))
            {
                Retired(original);
            }
        }
    }

    // a Static's storage freed, the session's and that of every object that holds one of its own: what it held is let go of, and the procedure's next call
    // gives it storage again.
    private void Retired(VBLocalVariableSymbol original)
    {
        if (LettingGo is { } letGo && SessionBindings.TryGetAddress(original, out var address) && SessionBindings.TryRead(address, out var cell) && cell is not null)
        {
            letGo(cell);
        }

        var freed = SessionBindings.TryDeallocate(original);
        foreach (var instance in objects.Instances)
        {
            freed |= instance.ForgetStatic(original, LettingGo);
        }

        if (freed)
        {
            lock (_resetLock)
            {
                _valuesReset = _valuesReset.Add(original);
            }
        }
    }

    // a symbol replaced the long way, its storage freed and allocated again: what a variable held is let go of with it, the objects it held among it - each
    // reference it was is dropped, once.
    private bool Replaced(Symbol existing, Symbol symbol, ScopeKind scope)
    {
        if (existing is VBClassModuleSymbol && symbol.GetType() == existing.GetType())
        {
            table.Replace(symbol, scope);
            return true;
        }

        MemoryAddress address = default;
        var held = existing is ITypedSymbol && SessionBindings.TryGetAddress(existing, out address);
        if (held && LettingGo is { } letGo && SessionBindings.TryRead(address, out var cell) && cell is not null)
        {
            letGo(cell);
        }

        lock (_resetLock)
        {
            _held = _held.Remove(existing.Uri.ToString());
        }

        if (!(TryUndefine(existing, scope) && TryDefine(symbol, scope)))
        {
            return false;
        }

        if (held)
        {
            lock (_resetLock)
            {
                _valuesReset = _valuesReset.Add(existing);
            }
        }

        return true;
    }

    // a record type is the type it was only if its fields are of the types they were: one with a field of another type than when the variable was defined, as
    // after an edit of a Type, is another, and the variable is given a record of it.
    // A pair of record types met again on the way down is taken as the same: a type that contains itself, which no compile check stops yet, ends there.
    internal static bool IsSameType(VBType? before, VBType? after, HashSet<(VBUserDefinedType, VBUserDefinedType)>? comparing = null)
    {
        // a class is the type it was if it is the same class: its symbol is defined again with its module, a new one with the same identity, and what a
        // variable of it holds - an object of that class, or Nothing - is what it held.
        if (before is VBClassType beforeClass && after is VBClassType afterClass)
        {
            return beforeClass.Symbol.SemanticId == afterClass.Symbol.SemanticId;
        }

        // an array is of the type it was if it is the same kind of array of the same type: an array of a class is, when the class is.
        if (before is VBArrayType beforeArray && after is VBArrayType afterArray)
        {
            return before.GetType() == after.GetType() && IsSameType(beforeArray.ItemType, afterArray.ItemType, comparing);
        }

        if (!Equals(before, after))
        {
            return false;
        }

        if (before is not VBUserDefinedType beforeRecord || after is not VBUserDefinedType afterRecord)
        {
            return true;
        }

        comparing ??= new(ReferenceTupleComparer.Instance);
        if (!comparing.Add((beforeRecord, afterRecord)))
        {
            return true;
        }

        var beforeFields = beforeRecord.Fields().ToList();
        var afterFields = afterRecord.Fields().ToList();
        return beforeFields.Count == afterFields.Count
            && beforeFields.Zip(afterFields).All(pair => IsSameType(pair.First.ResolvedType, pair.Second.ResolvedType, comparing));
    }

    // pairs of record types by identity: a record type's own equality is its name's, which is what the comparison looks past.
    private sealed class ReferenceTupleComparer : IEqualityComparer<(VBUserDefinedType, VBUserDefinedType)>
    {
        public static readonly ReferenceTupleComparer Instance = new();

        public bool Equals((VBUserDefinedType, VBUserDefinedType) x, (VBUserDefinedType, VBUserDefinedType) y)
            => ReferenceEquals(x.Item1, y.Item1) && ReferenceEquals(x.Item2, y.Item2);

        public int GetHashCode((VBUserDefinedType, VBUserDefinedType) pair)
            => HashCode.Combine(RuntimeHelpers.GetHashCode(pair.Item1), RuntimeHelpers.GetHashCode(pair.Item2));
    }

    // a declared fixed-size array, by what says what its declaration is now (CurrentOf): Owner is a Static's procedure or a field's Type, and Dimensions what
    // the declaration gave it when it was last looked at.
    private readonly record struct SizedArray(Symbol Declared, Symbol? Owner, (int, int)[] Dimensions);

    private readonly Dictionary<SemanticId, SizedArray> _sizedArrays = [];

    // the version of the table the declarations were last compared at (ApplyEditedSizes).
    private int _sizesComparedAt = -1;

    /// <summary>
    /// Notes the fixed-size arrays a loaded module declares: its variables, its <c>Static</c> locals, and the fields of its class and of its <c>Type</c>s.
    /// </summary>
    /// <param name="members">The members of the module.</param>
    /// <remarks>
    /// One already noted keeps the dimensions it was noted with: what its storage was made with.
    /// </remarks>
    internal void NoteSizes(IReadOnlyList<VBTypeMemberSymbol> members)
    {
        if (Defaults is not Semantics.DeclaredVariableDefaults defaults)
        {
            return;
        }

        foreach (var member in members)
        {
            if (member is VBUserDefinedTypeMemberSymbol type)
            {
                foreach (var field in type.Members)
                {
                    Note(defaults, field, type);
                }

                continue;
            }

            if (member.Kind is SymbolKindExt.Field or SymbolKindExt.Variable)
            {
                Note(defaults, member, null);
            }

            foreach (var local in StaticsOf(member))
            {
                Note(defaults, local, member);
            }
        }
    }

    private void Note(Semantics.DeclaredVariableDefaults defaults, Symbol array, Symbol? owner)
    {
        if (array is ITypedSymbol { ResolvedType: VBFixedSizeArrayType } && !_sizedArrays.ContainsKey(array.SemanticId)
            && defaults.DimensionsOf(array) is { } dimensions)
        {
            _sizedArrays.Add(array.SemanticId, new SizedArray(array, owner, dimensions));
        }
    }

    /// <summary>
    /// Forgets the arrays an unloaded module declared: nothing it held is left, and what a module of its name declares next is not an edit of them.
    /// </summary>
    /// <param name="undefined">What the module declared.</param>
    internal void ForgetSizes(IReadOnlyList<Symbol> undefined)
    {
        var gone = undefined.Select(symbol => symbol.SemanticId).ToHashSet();
        foreach (var (identity, sized) in _sizedArrays.ToList())
        {
            if (gone.Contains((sized.Owner ?? sized.Declared).SemanticId))
            {
                _ = _sizedArrays.Remove(identity);
            }
        }
    }

    /// <summary>
    /// Gives each fixed-size array the bounds its declaration has now (<strong>MS-VBAL §5.2.3.1.3</strong>), where an edit, a constant or an
    /// <c>Option Base</c> changed them: a variable or a <c>Static</c> is allocated again, and a changed field of a <c>Type</c>, or of a class that has a
    /// living object, resets the session (<see cref="SessionWipe.End"/>).
    /// </summary>
    /// <param name="session">The session these are the symbols of, with no program in progress in it.</param>
    internal void ApplyEditedSizes(IRuntimeSession session)
    {
        // nothing was defined since the last comparison: no declaration, constant or option differs.
        if (_sizesComparedAt == table.Version || Defaults is not Semantics.DeclaredVariableDefaults defaults)
        {
            return;
        }

        var reset = false;
        foreach (var (identity, sized) in _sizedArrays.ToList())
        {
            // a bound that cannot be reduced is a compile error of its module, which does not run.
            if (CurrentOf(sized) is not { } current || defaults.DimensionsOf(current) is not { } dimensions)
            {
                continue;
            }

            if (current is VBUserDefinedTypeFieldSymbol)
            {
                // values of the Type may be anywhere in the session's storage, laid out by the bounds it had.
                reset |= !sized.Dimensions.SequenceEqual(dimensions);
            }
            else if (current.ScopeKind is ScopeKind.Instance)
            {
                reset |= !sized.Dimensions.SequenceEqual(dimensions)
                    && objects.Instances.Any(instance => instance.ClassModule.Uri.AbsoluteUri == current.ParentUri.AbsoluteUri);
            }
            else if (current is VBLocalVariableSymbol local)
            {
                // what the storage holds is compared, for a Static and a variable: it may have been allocated since the declaration was noted.
                if (TryGetSessionCell(local, out var held) && IsSizedOtherwise(local, held, dimensions)
                    || objects.Instances.Any(instance => instance.HoldsStatic(local) && instance.TryResolve(local, out var own)
                        && IsSizedOtherwise(local, own, dimensions)))
                {
                    Retired(local);
                }
            }
            else if (TryGetSessionCell(current, out var cell) && IsSizedOtherwise(current, cell, dimensions))
            {
                _ = Replaced(current, current, current.ScopeKind);
            }

            _sizedArrays[identity] = sized with { Dimensions = dimensions };
        }

        if (reset)
        {
            SessionWipe.End(session);
        }

        _sizesComparedAt = table.Version;
    }

    // the declaration as the table has it now; null when it declares no fixed-size array any more.
    private Symbol? CurrentOf(SizedArray sized)
    {
        Symbol? current = null;
        if (sized.Owner is null)
        {
            _ = table.TryGet(sized.Declared, sized.Declared.ScopeKind, out current);
        }
        else if (table.TryGet(sized.Owner, sized.Owner.ScopeKind, out var owner))
        {
            current = owner switch
            {
                VBUserDefinedTypeMemberSymbol type => type.Members.FirstOrDefault(field => field.SemanticId == sized.Declared.SemanticId),
                VBTypeMemberSymbol procedure => StaticsOf(procedure).FirstOrDefault(local => local.SemanticId == sized.Declared.SemanticId),
                _ => null,
            };
        }

        return current is ITypedSymbol { ResolvedType: VBFixedSizeArrayType } ? current : null;
    }

    private static bool IsSizedOtherwise(Symbol array, IBindingHandle cell, (int, int)[] dimensions)
        => ((ITypedSymbol)array).ResolvedType.CreateValue(cell) is VBArrayValue held
            && !held.Dimensions.Select(dimension => (dimension.LowerBound, dimension.UpperBound)).SequenceEqual(dimensions);

    public void ResetStorage()
    {
        // an object goes with the program that made it: nothing of that program is left to run a Terminate.
        objects.DestroyInstances();

        // a variable of a module, or a global, starts again from what it was defined as. Taken before any of them is touched: freeing and allocating
        // storage is what the lookup of the next one would otherwise be made over.
        var variables = table.ModuleLevelSymbols
            .Where(symbol => symbol is ITypedSymbol && symbol.Kind is SymbolKindExt.Field or SymbolKindExt.Variable && SessionBindings.TryGetAddress(symbol, out _))
            .ToList();
        foreach (var variable in variables)
        {
            SessionBindings.TryDeallocate(variable);
            AllocateInitial(variable);
        }

        // a Static local is allocated by its procedure's first call, and so starts from nothing: the call that comes next allocates it again. It is no symbol of
        // the table - the call gives it its storage (RuntimeProcedureInvoker.HoistLocals) - so it is found among the locals of each procedure.
        var statics = table.All().OfType<VBTypeMemberSymbol>().SelectMany(StaticsOf)
            .Where(symbol => SessionBindings.TryGetAddress(symbol, out _))
            .ToList();
        foreach (var local in statics)
        {
            SessionBindings.TryDeallocate(local);
        }
    }

    /// <summary>
    /// Lets go of the objects that the modules' variables, and their procedures' <c>Static</c> locals, hold, as a program that sets each to its initial
    /// value does: an object that loses its last reference runs its <c>Terminate</c> (<strong>MS-VBAL §5.3.1.10</strong>), and the objects it
    /// held are let go of in turn.
    /// </summary>
    /// <param name="session">The session these are the symbols of.</param>
    /// <remarks>
    /// A <c>Terminate</c> that reads a variable already let go of finds its initial value, or what code set it to since; one not let go of yet still holds
    /// its object. It stops at the first <c>Terminate</c> that leaves an error unhandled (<see cref="ISessionErrorState.Untrappable"/>), or that ends or stops
    /// the program (<see cref="ISessionHalt.Pending"/>), as a program stops there: what is still held is the wipe's to let go of.
    /// </remarks>
    internal void LetGoOfModuleVariables(IRuntimeSession session)
    {
        // taken before any of them is touched, as ResetStorage takes them.
        var variables = table.ModuleLevelSymbols
            .Where(symbol => symbol is ITypedSymbol typed && symbol.Kind is SymbolKindExt.Field or SymbolKindExt.Variable
                && ObjectReferences.CanHoldAnObject(typed.ResolvedType))
            .Concat(table.All().OfType<VBTypeMemberSymbol>().SelectMany(StaticsOf).Where(local => ObjectReferences.CanHoldAnObject(local.ResolvedType)))
            .ToList();
        foreach (var variable in variables)
        {
            if (session.Errors.Untrappable is not null || session.Halt.Pending is not null)
            {
                return;
            }

            if (!TryGetSessionCell(variable, out var cell) || ObjectReferences.HeldIn(session, cell) is not { IsEmpty: false } held)
            {
                continue;
            }

            // the variable holds its initial value before anything it held is let go of; a Static is allocated again by its procedure's next call.
            SessionBindings.TryDeallocate(variable);
            if (variable is not VBLocalVariableSymbol)
            {
                AllocateInitial(variable);
            }

            ObjectReferences.Release(session, held);
        }
    }

    public bool TryComposeClassModule(
        string moduleName, ImmutableArray<string> implementedInterfaceNames, ImmutableArray<SourceLocation> implementedInterfaceLocations = default)
    {
        // the module of the name is the session's own project's before a referenced project's; when it is no class, there is nothing to compose.
        return table.TryGetModule(moduleName, out var module) && module is VBClassModuleSymbol classModule
            && Compose(classModule, implementedInterfaceNames, implementedInterfaceLocations);
    }

    public bool TryComposeClassModule(
        Uri moduleUri, ImmutableArray<string> implementedInterfaceNames, ImmutableArray<SourceLocation> implementedInterfaceLocations = default)
    {
        ArgumentNullException.ThrowIfNull(moduleUri);

        return table.TryGetModule(moduleUri, out var module) && module is VBClassModuleSymbol classModule
            && Compose(classModule, implementedInterfaceNames, implementedInterfaceLocations);
    }

    private bool Compose(
        VBClassModuleSymbol module, ImmutableArray<string> implementedInterfaceNames, ImmutableArray<SourceLocation> implementedInterfaceLocations)
    {
        // what the class declares: every member defined under its identity. A class that names no interface implements none, whatever it was composed as; the
        // interfaces of one that names any are resolved below.
        var composed = module with { Members = [.. MembersOf(module.Uri)], ImplementedInterfaceNames = implementedInterfaceNames,
            ImplementedInterfaces = implementedInterfaceNames.IsEmpty ? [] : module.ImplementedInterfaces,
            ImplementedInterfaceLocations = implementedInterfaceLocations.IsDefault ? [] : implementedInterfaceLocations,
        };
        composed = composed with { DefaultInterfaceMembers = VBClassType.FromClassModule(composed).Members };
        Replace(module, composed);
        table.Publish(composed);

        // every class that names an interface is resolved again, whichever it is that has just been composed: it may be the
        // interface another holds, as it was.
        var classModules = table.All().OfType<VBClassModuleSymbol>().ToList();
        var resolved = ImplementedInterfaceResolution.Resolve(classModules, table.TypeNames);
        foreach (var classModule in classModules)
        {
            if (resolved.TryGetValue(classModule.Uri.AbsoluteUri, out var withInterfaces))
            {
                Replace(classModule, withInterfaces);
            }
        }

        return true;
    }

    public IReadOnlyList<VBTypeMemberSymbol> MembersOf(Uri moduleUri) => table.MembersOf(moduleUri);

    // A symbol's Uri is its parent's with the fragment extended by its own name: a symbol is under a module when it is of the same document and its
    // fragment continues the module's with a dot. VBA names are not case sensitive, and so neither is the comparison.
    public IReadOnlyList<Symbol> DeclaredIn(Uri moduleUri)
    {
        var document = moduleUri.GetLeftPart(UriPartial.Path);
        var prefix = SymbolUri.PathOf(moduleUri) + ".";

        return [.. table.All().Where(symbol =>
            string.Equals(symbol.Uri.GetLeftPart(UriPartial.Path), document, StringComparison.Ordinal)
            && SymbolUri.PathOf(symbol.Uri).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))];
    }

    public LexicalScope? ScopeOf(Uri uri) => table.ScopeTree.TryGetScope(uri, out var scope) ? scope : null;

    // what a type name written in a module resolves against (SymbolTable.TypeNames), and the root of the module's project, which ProjectVisibility.ProjectOf
    // finds in the same scope of the whole tree.
    internal (ISymbolResolver Names, Uri? Project) TypeNamesSeenFrom(Uri module)
        => (table.TypeNames, table.TypeScopeTree.TryGetScope(module, out var scope) ? LanguageCore.Symbols.ProjectVisibility.ProjectOf(scope) : null);

    public ScopeTree Scopes => table.ScopeTree;

    // a class module symbol holds no storage and is keyed by its identity, which the newer one shares: it takes the older one's place, and no type finds the
    // class gone between the two.
    private void Replace(Symbol existing, Symbol replacement) => table.Replace(replacement, existing.ScopeKind);

    public IRuntimeSymbolResolver Resolver => Bindings;

    public bool TryGetModule(string moduleName, [NotNullWhen(true)] out VBModuleSymbol? module) => table.TryGetModule(moduleName, out module);

    public bool TryGetModule(Uri moduleUri, [NotNullWhen(true)] out VBModuleSymbol? module) => table.TryGetModule(moduleUri, out module);

    public ICallStackFrame CreateFrame(SyntaxNodeId nodeId, StaticSymbol procedure, ModuleDirectives directives = default)
        => new CallStackFrame(nodeId, procedure, [], storage, directives);

    public IObjectInstance CreateInstance(VBRuntimeObjectId objectId, VBClassModuleSymbol classModule)
    {
        var instance = new ObjectInstance(objectId, LayoutOf(classModule));
        var entry = objects.TryGet(objectId, out var known) ? known : objects.Add(objectId);
        entry.Instance = instance;
        return instance;
    }

    // how many instance fields were defined, and how many there were when the live objects were last given theirs: with none defined since, an object holds
    // every field its class declares, and none is looked for.
    private int _instanceFieldsDefined;
    private int _instancesExtendedAt;

    public int ExtendLiveInstances()
    {
        var defined = Volatile.Read(ref _instanceFieldsDefined);
        if (defined == _instancesExtendedAt)
        {
            return 0;
        }

        _instancesExtendedAt = defined;
        var given = 0;
        foreach (var instance in objects.Instances)
        {
            var held = instance.Fields.Concat(instance.StaticLocals).Select(field => field.SemanticId).ToHashSet();
            foreach (var field in LayoutOf(instance.ClassModule).Fields.Where(field => !held.Contains(field.SemanticId)))
            {
                instance.Push(field, DefaultValueOf(field));
                given++;
            }
        }

        return given;
    }

    // the instance fields a class declares, as the session has them now, numbered, and what each starts as (ObjectLayout): found among every instance field of
    // the session, once for each version of the table (SymbolTable.Version), which a field defined or removed changes. Each object of the class is laid out the
    // same until then. A class is the symbol its object is created as: the layouts of another version, whose symbols an edit replaced, are let go of.
    private ObjectLayout LayoutOf(VBClassModuleSymbol classModule)
    {
        if (_layoutsVersion != table.Version)
        {
            _layouts.Clear();
            _layoutsVersion = table.Version;
        }

        return _layouts.TryGetValue(classModule, out var known) ? known : _layouts[classModule] = LayoutFound(classModule);
    }

    // apart from LayoutOf: a method whose lambda captures the class makes the lambda's closure at each call, a layout found already included, and each New
    // asks LayoutOf.
    private ObjectLayout LayoutFound(VBClassModuleSymbol classModule)
    {
        var key = classModule.Uri.AbsoluteUri;
        return new ObjectLayout(classModule, storage, table, [.. table.InstanceSymbols.Where(field =>
            field.ParentUri.AbsoluteUri == key
            && field.Kind is SymbolKindExt.Field or SymbolKindExt.Variable
            && field is ITypedSymbol { ResolvedType: var _ })], DefaultValueOf);
    }

    private readonly Dictionary<VBClassModuleSymbol, ObjectLayout> _layouts = new(ReferenceEqualityComparer.Instance);
    private int _layoutsVersion;

    // the activation of each procedure the session runs (RuntimeProcedureInvoker.ActivationOf), kept for as long as its symbol lives rather than made again by
    // each execution; it is made again once the table changes (Version), since a change may give its module other Option directives.
    internal ConditionalWeakTable<VBTypeMemberSymbol, RuntimeProcedureInvoker.Activation> Activations { get; } = new();

    internal int Version => table.Version;

    public bool TryGetInstance(VBRuntimeObjectId objectId, [NotNullWhen(true)][MaybeNullWhen(false)] out IObjectInstance? instance)
    {
        instance = objects.TryGet(objectId, out var entry) ? entry.Instance : null;
        return instance is not null;
    }

    public bool DestroyInstance(VBRuntimeObjectId objectId) => objects.TryDestroyInstance(objectId);
}
