using RDCore.External.Automation;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.Execution.External.Automation;

/// <summary>
/// Raises, in the session, the events that a server's object raises: the procedures that handle them are those of the <c>WithEvents</c> variables that hold the object
/// (<strong>MS-VBAL §5.4.3.9</strong>).
/// </summary>
/// <remarks>
/// <para>
/// This is the other end of <c>RaiseEvent</c>. An event of the workspace's own is raised by code that has the event's arguments written in it; an event of a server's object is
/// raised by the server, with the arguments it has, at a time and on a thread of its own. Everything else is the same: the handlers are found in the order their variables were
/// assigned, they are invoked with the arguments, and what a <c>ByRef</c> parameter holds after one is what the next starts with - and what the server finds when they are done,
/// which is how a handler cancels what the server was about to do.
/// </para>
/// <para>
/// When the event is handled is the session's turn to say (<see cref="ISessionTurn"/>): at once when a call that the program is waiting for raised it, and between two activations
/// when it was not. The objects the server hands over are the program's for as long as a handler keeps them, and the server's after.
/// </para>
/// </remarks>
/// <param name="session">The session whose procedures handle the events.</param>
/// <param name="server">The server that raises them.</param>
/// <param name="route">
/// What an event is, by its name, and the procedures that handle it, in the order they run: the subscribers and their handlers. <see langword="null"/> for an event the
/// source does not declare.
/// </param>
/// <param name="intercept">
/// What handles an event itself, at the time it is handled, instead of the procedures the route names: a form's close, which the session does as <c>Unload</c> does.
/// Returns what its handlers answered, a failure included; <see langword="null"/> for an event it does not handle.
/// </param>
/// <param name="source">
/// The object of the session the events are raised by, whose connected sinks (<see cref="SessionConnections"/>) are called after the procedures the route names;
/// <see langword="null"/> for one that is not the program's to connect to.
/// </param>
internal sealed class ServerEventRouter(
    IRuntimeSession session, IAutomationServer server, Func<string, ServerEventRoute?> route,
    Func<string, object?[], RuntimeSemanticsEvaluationResult?>? intercept = null, VBRuntimeObjectId? source = null) : IAutomationEventSink
{
    private readonly ServerObjects _objects = new(session, server);

    // whether the event is of a program: one that a host runs, whose stack is empty while it waits at its end, or one whose code made the call that raised it.
    private bool IsOfAProgram => session.Turn.IsRunning || session.CallStack.Depth > 0;

    /// <summary>
    /// Routes the events of <paramref name="source"/> to the <c>WithEvents</c> variables that hold it.
    /// </summary>
    /// <param name="session">The session whose procedures handle the events.</param>
    /// <param name="server">The server that raises them.</param>
    /// <param name="source">The object that raises them.</param>
    public ServerEventRouter(IRuntimeSession session, IAutomationServer server, VBRuntimeObjectId source)
        : this(session, server, RoutesOf(session, source), source: source)
    {
    }

    // the events of the source's class, which a late-bound object's server is asked once for (ServerObjects.ClassOf).
    private static Func<string, ServerEventRoute?> RoutesOf(IRuntimeSession session, VBRuntimeObjectId source)
    {
        var raising = session.Symbols.TryGetInstance(source, out var live) ? ServerObjects.ClassOf(session, source, live.ClassModule) : null;
        return name => raising?.FindEvent(name) is { } raised ? new ServerEventRoute(raised, SubscribersOf(session, source, raised)) : null;
    }

    /// <summary>
    /// The handlers of the <c>WithEvents</c> variables that hold <paramref name="source"/>, of the event <paramref name="raised"/>, in the order the variables were
    /// assigned.
    /// </summary>
    /// <param name="session">The session whose variables hold the object.</param>
    /// <param name="source">The object.</param>
    /// <param name="raised">The event.</param>
    public static IEnumerable<(VBRuntimeObjectId Subscriber, VBTypeMemberSymbol Handler)> SubscribersOf(IRuntimeSession session, VBRuntimeObjectId source, VBEventMemberSymbol raised)
    {
        foreach (var subscription in session.Objects.EventSubscribers(source))
        {
            if (session.Symbols.TryGetInstance(subscription.Subscriber, out var subscriber)
                && subscription.Variable is VBTypeMemberSymbol variable
                && ClassModuleEventSemantics.HandlerOf(subscriber.ClassModule, variable, raised, session.Symbols.Resolver) is { } handler)
            {
                yield return (subscription.Subscriber, handler);
            }
        }
    }

    // a synchronous event is the answer to the call the program waits for, and is handled inside it; any other waits for the session to be open to it - nothing runs,
    // or the program pumps - doing meanwhile what is asked of the thread it was raised on.
    /// <inheritdoc/>
    public void OnEvent(AutomationEvent raised)
    {
        // the thread the event was raised on is served while the event waits - for the turn, or for a stop of the program to be over - and while a handler of it
        // waits at a stop itself.
        if (raised.IsSynchronous)
        {
            session.Turn.RunEvent(() => HandleToTheEnd(raised), raised.Serve);
            return;
        }

        using (session.Turn.Waiting())
        {
            while (!session.Turn.IsOpenForEvents)
            {
                raised.Serve(TimeSpan.FromMilliseconds(10));
            }

            session.Turn.RunEvent(() => HandleToTheEnd(raised), raised.Serve);
        }
    }

    // hiding the forms of a program that the handler ended is part of the event, which the program's end waits for: the session is not wiped meanwhile.
    private void HandleToTheEnd(AutomationEvent raised)
    {
        // taken first: a handler can leave another object in an argument.
        var passed = AutomationMarshaller.ObjectsIn(raised.Arguments).ToList();
        try
        {
            Handle(raised.Name, raised.Arguments, raised.DispatchId);
        }
        finally
        {
            _objects.DiscardUnheld(passed);
        }

        Forms.SessionForms.Of(session).HideAllIfEnded(session);
    }

    private void Handle(string name, object?[] arguments, int? dispatchId)
    {
        // a program that is ending, with an End or an error, runs no more of its code: what the server raises as it lets go of the program's objects included.
        if (session.Halt.Pending is RuntimeHaltKind.End || IsOfAProgram && session.Errors.Untrappable is not null)
        {
            return;
        }

        if (intercept?.Invoke(name, arguments) is { } intercepted)
        {
            if (!intercepted.IsSuccess)
            {
                Failed(intercepted);
            }

            return;
        }

        if (session.Callables is not { } callables)
        {
            return;
        }

        // what the server hands over is held for as long as the event is handled: a handler that lets go of it does not release it from under the next, whether a
        // handler of the route or a connected sink (Cancel is one object to all of them).
        var handed = new Dictionary<VBRuntimeObjectId, IBindingHandle>();
        try
        {
            if (route(name) is { } routed && routed.Handlers.ToList() is { Count: > 0 } handlers && !RunRouted(callables, routed.Raised, arguments, handlers, handed))
            {
                return;
            }

            // then the sinks the program connected to the object itself (ConnectToConnectionPoint), in the order they were connected: each is called by its member of
            // the dispatch identifier the event was raised with, with the arguments as that member declares them, as IDispatch hands them over.
            if (source is not { } connectedTo || dispatchId is not { } raisedWith)
            {
                return;
            }

            // the extender's events are raised as Microsoft Forms' ControlEvents (Enter is 0x80018202), which is what MVVM's ControlEventsPunk answers to.
            foreach (var connection in SessionConnections.Of(session).Of(connectedTo))
            {
                if (session.Symbols.TryGetInstance(connection.Sink, out var sink) && SinkMemberOf(sink.ClassModule, raisedWith) is { } member
                    && !Run(callables, MemberParameters.WithoutMe(MemberParameters.Of(member)), arguments, [(connection.Sink, member)], handed))
                {
                    return;
                }
            }
        }
        finally
        {
            foreach (var (identity, holder) in handed)
            {
                _ = session.ReleaseReference(identity, holder);
                _objects.Discard(identity);
            }
        }
    }

    // the public member of a sink's class that answers to a dispatch identifier (VB_UserMemId).
    private static VBTypeMemberSymbol? SinkMemberOf(VBClassModuleSymbol sink, int dispatchId)
        => sink.Members.FirstOrDefault(member => member is VBProcedureMemberSymbol or VBReturningMemberSymbol
            && member.AccessModifier is AccessModifier.Public or AccessModifier.Implicit
            && member.TryGetProperty(SymbolProperties.UserMemId, out var identifier) && identifier == dispatchId);

    // runs the procedures a route names. A handler compared by its number of parameters alone can declare other types than the event's description
    // (ClassModuleEventSemantics.IsComparedByCount): each is then called apart, with the arguments as it declares them.
    private bool RunRouted(
        ICallableBindingFactory callables, VBEventMemberSymbol raised, object?[] arguments,
        IReadOnlyList<(VBRuntimeObjectId Subscriber, VBTypeMemberSymbol Handler)> handlers, Dictionary<VBRuntimeObjectId, IBindingHandle> handed)
        => handlers.All(called => ClassModuleEventSemantics.Matches(called.Handler, raised.Parameters))
            ? Run(callables, raised.Parameters, arguments, handlers, handed)
            : handlers.All(called => Run(callables, MemberParameters.WithoutMe(MemberParameters.Of(called.Handler)), arguments, [called], handed));

    // runs the handlers of an event with its arguments, read as `parameters` declares them: whether they all ran.
    private bool Run(
        ICallableBindingFactory callables, IReadOnlyList<VBParameterSymbol> parameters, object?[] arguments,
        IReadOnlyList<(VBRuntimeObjectId Subscriber, VBTypeMemberSymbol Handler)> handlers, Dictionary<VBRuntimeObjectId, IBindingHandle> handed)
    {
        var resolver = session.Symbols.Resolver;
        var temporaries = new List<(int Parameter, MemoryAddress Address)>();
        var bound = new IRuntimeValue[parameters.Count];
        var given = new VBTypedValue[parameters.Count];

        try
        {
            for (var index = 0; index < parameters.Count; index++)
            {
                var parameter = parameters[index];
                var value = AutomationMarshaller.FromAutomation(
                    index < arguments.Length ? arguments[index] : null,
                    parameter.ResolvedType,
                    session.Environment.Regional,
                    (handle, declared) =>
                    {
                        var wrapped = (VBObjectValue)_objects.Wrap(handle, declared, resolver, handedOutBy: source);
                        if (!handed.ContainsKey(wrapped.Value))
                        {
                            var holder = new ValueBindingHandle(wrapped.RuntimeValue);
                            session.Objects.AddRef(wrapped.Value, holder);
                            handed[wrapped.Value] = holder;
                        }

                        return wrapped;
                    });
                given[index] = value;

                // MS-VBAL §5.4.2.20: the argument of a ByRef parameter is the location the handlers share, and the one the server reads when they are done.
                if (RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind)
                    && session.Storage.TryAllocate(parameter.ResolvedType.DefaultValue.Size, new ValueBindingHandle(value.RuntimeValue), out var address))
                {
                    temporaries.Add((index, address));
                    bound[index] = new VBRuntimeReference(address);
                }
                else
                {
                    bound[index] = value.RuntimeValue;
                }
            }

            var ran = true;
            using (RuntimeCallStack.Begins(session.CallStack, StackFloorKind.ServerEvent))
            {
                foreach (var (subscriber, handler) in handlers)
                {
                    var handled = callables.ForMember(handler).Call(resolver, [new VBObjectValue(subscriber).RuntimeValue, .. bound]);
                    if (!handled.IsSuccess)
                    {
                        Failed(handled);
                        ran = false;
                        break;
                    }
                }
            }

            // what the handlers left in the parameters the server passed by reference is what it finds - and what the next handlers start with. A value that is
            // the one it passed is the server's argument as it is: an object is not handed to the server again, which would count it as held once more. One that
            // cannot cross leaves its argument as the server passed it, and the others are the server's to find.
            foreach (var (index, address) in temporaries)
            {
                if (resolver.TryRead(address, out var cell))
                {
                    var left = parameters[index].ResolvedType.CreateValue(new ValueBindingHandle(cell.Value));
                    if (IsAsGiven(given[index], left))
                    {
                        continue;
                    }

                    try
                    {
                        arguments[index] = AutomationMarshaller.ToAutomation(left, _objects.ToServer);
                    }
                    catch (AutomationException failure)
                    {
                        NotGivenBack(parameters[index], failure);
                    }
                }
            }

            return ran;
        }
        catch (AutomationException)
        {
            // an argument that cannot be read as its parameter's type: the server gets its arguments back as it passed them.
            return true;
        }
        finally
        {
            foreach (var (_, address) in temporaries)
            {
                Free(address);
            }
        }
    }

    // whether what the handlers left in a parameter is what the server gave it. An array is not compared: its elements can have changed.
    private static bool IsAsGiven(VBTypedValue given, VBTypedValue left)
        => AutomationMarshaller.ObjectIn(left) is { } instance
            ? AutomationMarshaller.ObjectIn(given) == instance
            : left.Unwrapped is not VBArrayValue && left.Unwrapped.Equals(given.Unwrapped);

    // a value the server cannot be given is told as a handler that fails is, but ends no program: the handlers did what they were
    // written to do. A program that was stopped, or that an error of theirs ends, is told nothing, as Failed tells it nothing.
    private void NotGivenBack(VBParameterSymbol parameter, AutomationException failure)
    {
        if (session.Halt.Pending is null && session.Errors.Untrappable is null)
        {
            Report(RuntimeSemanticsEvaluationResult.Error(AutomationErrors.ToError(failure, default, $"Giving '{parameter.Name}' back to the server")));
        }
    }

    // lets go of what the handlers left in a location of the event's: an object of the session the server was given is held for it from here on
    // (SessionObjectHost). An object of the server's own that only the location holds is what the server is about to read: letting go of it would release it
    // before it does, so it stays the session's.
    private void Free(MemoryAddress address)
    {
        if (session.Storage.TryRead(address, out var location))
        {
            foreach (var (_, instance) in ObjectReferences.HeldIn(session, location))
            {
                if (_objects.HandleOf(instance) is not null)
                {
                    session.Storage.TryDeallocate(address);
                    return;
                }
            }
        }

        ObjectReferences.FreeLocation(session, address);
    }

    // a handler the program was stopped in (an End, a debugger that ended it, a call that ended with the run) did not fail: there is nothing to tell. The
    // program ends with the error of one that did, which is recorded where it was raised (ProcedureExecutor.InterceptError), and here when none of the
    // handler's code ran: out of stack space, or no body to run. With no program to end, and for an event raised by what the debugger evaluates, it is told.
    private void Failed(RuntimeSemanticsEvaluationResult failed)
    {
        if (session.Halt.Pending is not null)
        {
            return;
        }

        var isOfAProgram = IsOfAProgram;
        if (isOfAProgram && session.Callables is not RuntimeCallableBindingFactory { Invoker: RuntimeProcedureInvoker { RunsBesideTheProgram: true } })
        {
            session.Errors.RaiseUntrappable(failed.ErrorInfo ?? VBRuntimeErrorInfo.For(VBRuntimeErrorId.InternalError, default, NotRun));
            return;
        }

        Report(failed);
        if (!isOfAProgram)
        {
            session.Errors.ClearUntrappable();
        }
    }

    private const string NotRun = "An event handler could not be run.";

    // a handler that fails has nobody to tell but the person who runs the program: what it printed goes where the program's output does.
    private void Report(RuntimeSemanticsEvaluationResult failed)
    {
        var text = failed.ErrorInfo is { } error ? $"Run-time error '{error.AsErrorInfo.ErrorId}': {error.AsErrorInfo.Description}" : NotRun;
        session.Output.Write(text);
        session.Output.WriteLine();
    }
}

/// <summary>
/// An event a server's object raised, and who handles it.
/// </summary>
/// <param name="Raised">The event, as the class that declares it declares it: its parameters are what the server's arguments are read as.</param>
/// <param name="Handlers">The procedures that handle it, in the order they run, each with the object whose procedure it is.</param>
internal sealed record class ServerEventRoute(VBEventMemberSymbol Raised, IEnumerable<(VBRuntimeObjectId Subscriber, VBTypeMemberSymbol Handler)> Handlers);
