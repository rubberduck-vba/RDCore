using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.Compiled;

// what compiled code does of a RaiseEvent.
public sealed partial class CompiledActivation
{
    // the event the raise compiled code is making raises, the subscribers it calls, and the number the program had waited when it began: the raise is over
    // before the activation makes any other call, since each handler runs in an activation of its own (EndRaise).
    private VBEventMemberSymbol? _raised;
    private RaiseReceivers? _raising;
    private int _raiseSuspensions;

    // the event's floor on the stack, from BeginRaise to EndRaise: an error that leaves a handler above it ends the program.
    private RuntimeCallStack.FloorScope _raiseFloor;

    /// <summary>
    /// Begins the <c>RaiseEvent</c> compiled code makes of the event the call numbered <paramref name="callee"/> of the body stands for, once its arguments
    /// are evaluated (MS-VBAL §5.4.2.20), as the interpreter raises it (<c>RuntimeExpressionEvaluator.RaiseEvent</c>): on the object the activation runs
    /// on, the event its class declares of that name, and the subscribers as the raise starts, which a handler that attaches or detaches one does not
    /// change. Not when a debugger or an analysis is to see the program, or compiled code makes no call now (<see cref="EnterMemberDirectly"/>), or the
    /// class's event does not take what compiled code gives: the interpreter's statement then raises it, as a support call.
    /// </summary>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <returns>How many subscribers the raise calls (<see cref="CanCallHandler"/>); <c>-1</c> when the interpreter is to raise the event.</returns>
    public int BeginRaise(int callee)
    {
        var called = _body.Callees[callee];
        var site = called.Raise!;
        if (IsDebugged || _executor.Observation is not null || !MayEnterDirectly()
            || (_instance ?? (Frame.Target is { } target && _session.Symbols.TryGetInstance(target, out var on) ? on : null)) is not { } source)
        {
            return -1;
        }

        var raised = site.Raised is { } kept && ReferenceEquals(kept.Class, source.ClassModule) ? kept.Event : RaisedOn(called, source.ClassModule);
        if (raised is null)
        {
            return -1;
        }

        // the reference each handler is called on, made again only when the subscribers changed: the session replaces their list then.
        var subscribers = _session.Objects.EventSubscribers(source.ObjectId);
        var receivers = site.Receivers;
        if (receivers is null || !ReferenceEquals(receivers.Subscribers, subscribers))
        {
            var values = new IRuntimeValue[subscribers.Count];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = new VBObjectValue(subscribers[i].Subscriber).RuntimeValue;
            }

            receivers = new RaiseReceivers(subscribers, values);
            site.Receivers = receivers;
        }

        (_raised, _raising, _raiseSuspensions) = (raised, receivers, Suspensions);
        if (subscribers.Count > 0)
        {
            _raiseFloor = RuntimeCallStack.Begins(_session.CallStack, StackFloorKind.Event);
        }

        return subscribers.Count;
    }

    // the event of the site's name that a class declares (RuntimeExpressionEvaluator.EventOf), when compiled code gives what its parameters take: as many
    // arguments, each a scalar of the kind of the parameter or a String of variable length, passed by value. Kept for the class.
    private VBEventMemberSymbol? RaisedOn(CompiledCallee called, VBClassModuleSymbol type)
    {
        if (_executor.Expressions.EventOf(type, called.Raise!.Name) is not { } raised || raised.Parameters.Length != called.Parameters.Count)
        {
            return null;
        }

        for (var i = 0; i < called.Parameters.Count; i++)
        {
            var parameter = raised.Parameters[i];
            if (parameter is ParamArrayParameterSymbol || RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind)
                || (called.Parameters[i] is { } kind ? ScalarKinds.Of(parameter.ResolvedType) != kind : !ProcedureAnalysis.IsText(parameter.ResolvedType)))
            {
                return null;
            }
        }

        called.Raise.Raised = new RaisedEvent(type, raised);
        return raised;
    }

    /// <summary>
    /// How compiled code calls the subscriber at <paramref name="index"/> of the raise <see cref="BeginRaise"/> began: as the interpreter does, it calls
    /// nothing of one the session has no instance of any more, or whose class has no handler of the event for its <c>WithEvents</c> variable. A handler it
    /// calls is called as a member of the subscriber is (<see cref="CanCallMember"/>): through its typed entry when its parameters are of the kinds the
    /// event's are, passed by value (<see cref="EnterMemberDirectly"/>), and through its binding otherwise (<see cref="CallMember"/>), with the arguments
    /// evaluated once for the raise.
    /// </summary>
    /// <param name="callee">The number of the call among the body's callees.</param>
    /// <param name="index">The position of the subscriber among those of the raise.</param>
    /// <returns>
    /// <c>0</c> when no handler is called; <c>1</c> when it is called through its typed entry; <c>2</c> when it is called through its binding.
    /// </returns>
    public int CanCallHandler(int callee, int index)
    {
        (_member, _receiver, _memberInstance) = (null, null, null);
        var subscription = _raising!.Subscribers[index];
        if (!TryGetInstance(subscription.Subscriber, out var subscriber) || subscription.Variable is not VBTypeMemberSymbol variable
            || _executor.Expressions.HandlerOf(subscriber.ClassModule, variable, _raised!, _session.Symbols.Resolver) is not { } handler)
        {
            return 0;
        }

        (_member, _receiver, _memberInstance) = (handler, _raising.Values[index], subscriber);
        return Takes(_body.Callees[callee], handler) ? 1 : 2;
    }

    /// <summary>
    /// Ends the raise <see cref="BeginRaise"/> began, every handler called, or one that did not return: whether the program waited is asked of the whole
    /// raise (<see cref="ReadsBackAfterCall"/>), as of a call.
    /// </summary>
    public void EndRaise()
    {
        _suspensionsBeforeCall = _raiseSuspensions;
        (_raised, _raising) = (null, null);
        _raiseFloor.Dispose();
        _raiseFloor = default;
    }
}
