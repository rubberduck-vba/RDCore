using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.StdLib;

namespace RDCore.Runtime.Execution.External;

/// <inheritdoc cref="IExternalDispatcher"/>
/// <remarks>
/// Every call to anything outside the workspace passes through here, in order: the interceptors see it and
/// may refuse it or answer it, then the provider that can reach it runs it. A call refused or answered never reaches a
/// provider, and a call nothing can reach is a run-time error saying so rather than a silent nothing.
/// <para>
/// 🎯 That ordering is the point, not an implementation detail. A native library call is a way to run
/// arbitrary code, and the historical answer has been for administrators to turn the whole language off
/// because nothing could see what a macro did. Here every such call is visible to an interceptor, with its
/// arguments, <em>before</em> it happens — and one refusal stops it.
/// </para>
/// </remarks>
/// <param name="Session">The session whose calls this runs, and whose environment its policy reads.</param>
/// <param name="Interceptors">
/// In the order they see a call: each sees it until one refuses it or answers it, which stops it there.
/// </param>
/// <param name="Providers">
/// The things that can actually run a call, asked in order. Which of them exist is what a platform can do:
/// no provider for a kind of target means a workspace using it is told so.
/// </param>
public sealed record class ExternalCallPipeline(
    IRuntimeSession Session,
    ImmutableArray<IExternalCallInterceptor> Interceptors,
    ImmutableArray<IExternalCallProvider> Providers) : IExternalDispatcher
{

    /// <summary>
    /// Composes the pipeline for <paramref name="session"/>.
    /// </summary>
    /// <param name="session">The session whose calls this runs, and whose environment its policy reads.</param>
    /// <param name="providers">The things that can run a call.</param>
    /// <param name="interceptors">
    /// Anything that wants to see calls before they happen, beyond the platform's own policy — which is
    /// always first, so that nothing an extension does can let through what an administrator refused.
    /// </param>
    /// <param name="implementations">
    /// The providers among <paramref name="providers"/> that are the platform's own implementation of a library, whose calls the policy over automation lets through.
    /// </param>
    public static ExternalCallPipeline For(
        IRuntimeSession session,
        IEnumerable<IExternalCallProvider> providers,
        IEnumerable<IExternalCallInterceptor>? interceptors = null,
        IEnumerable<IExternalCallProvider>? implementations = null)
    {
        return new(session, [new ExecutionPolicyInterceptor(session.Environment.ExecutionPolicy, implementations), .. interceptors ?? []], [.. providers]);
    }

    // the program whose calls this makes, which gives each the run's cancellation (ProcedureExecutor.CallCancellation); none for a pipeline that runs
    // no program.
    internal ProcedureExecutor? Run { get; init; }

    // the calls the program makes to the external host, which end with its run; none when its outside world has no external host.
    internal RunCalls? Calls { get; init; }

    // whether anything but the platform's own policy sees the calls: it may answer any of them, so nothing may make a call, or work out what one returns,
    // without asking it.
    internal bool HasOtherInterceptors => Interceptors is not ([] or [ExecutionPolicyInterceptor]);

    // the error the last answered call that raised one raised: what tells an answer's error from the same error of the real member.
    internal IVBRaisableError? AnsweredError { get; private set; }

    // the provider that runs a call: the first that accepts it, in order. A provider that holds an object accepts the calls whose first argument it is, which is
    // the object a member is called on. A function called on none, as CallByName is, may take an object first: the providers are asked without its arguments.
    private IExternalCallProvider? RunnerOf(ExternalCallRequest request)
    {
        var asked = request.Arguments is [VBRuntimeValue<VBRuntimeObjectId>, ..] && !StdLibDispatcher.HasReceiver(request.Member)
            ? request with { Arguments = [] }
            : request;
        foreach (var provider in Providers)
        {
            if (provider.CanDispatch(asked))
            {
                return provider;
            }
        }

        return null;
    }

    // the provider that runs a call, found when it is first asked for: once per call, and never for a call the policy refuses before it needs one (a
    // refused Automation call asks no automation server whether it is there, which would start the external host). A default one has none.
    internal struct Runner(ExternalCallPipeline pipeline, ExternalCallRequest request)
    {
        private IExternalCallProvider? _provider;
        private bool _found;

        public IExternalCallProvider? Get()
        {
            if (!_found && pipeline is not null)
            {
                (_provider, _found) = (pipeline.RunnerOf(request), true);
            }

            return _provider;
        }
    }

    /// <inheritdoc/>
    public RuntimeSemanticsEvaluationResult Invoke(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        // the policy, the interceptors and the providers each read which member is called, from the symbol or from its key: a name no member can have is one
        // they could read differently, and is no member of the object's.
        if (request is { IsAutomation: true, IsCreation: false, Obtains: null } && !Automation.LateBinding.IsAMembersName(request.Member.Name))
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, request.CallSite, $"{request.Describe()}: no object has a member of this name."));
        }

        // nor is a ProgID with a null character any class's: the policy's rules and the server must read the same name.
        if ((request.Obtains?.ProgId ?? request.Creates?.GetProperty(SymbolProperties.ProgId))?.Contains('\0') is true)
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ActiveXComponentCantCreateObject, request.CallSite, $"{request.Describe()}: no class has this ProgID."));
        }

        // a call of a form's, or of what a form handed out, is the program's own user interface: the platform answers it, which every interceptor is told.
        var platform = Forms.PlatformObjects.Of(Session);
        if (!request.IsAnsweredByPlatform && platform.Answers(Session, request))
        {
            request = request with { IsAnsweredByPlatform = true };
        }

        // the provider is found once, where the platform's policy first needs it or after the interceptors: the policy decides the call by what that
        // provider says of it, and the provider then runs it.
        var runner = new Runner(this, request);
        foreach (var interceptor in Interceptors)
        {
            // the platform's policy reads the arguments of a call whose category depends on them; any other interceptor is given the call as it is.
            if (interceptor is ExecutionPolicyInterceptor policy)
            {
                ExternalCallDecision decision;
                try
                {
                    decision = policy.Intercept(request, Session, ref runner, resolver);
                }
                catch (AutomationException failure)
                {
                    // the machine's servers could not say which class the call asks for: it fails as the call to them would have.
                    return RuntimeSemanticsEvaluationResult.Error(Automation.AutomationErrors.ToError(
                        failure, request.CallSite, request.Describe(), obtaining: request.Obtains is not null, creating: request.IsCreation));
                }

                if (decision.IsBlocked)
                {
                    return Refused(request, decision);
                }
            }
            else if (DecidedBy(interceptor, request, resolver) is { } decided)
            {
                return decided;
            }
        }

        if (runner.Get() is not { } provider)
        {
            return Unreachable(request);
        }

        // a provider that waits on something outside the session waits on the run's cancellation too; the standard library, called on every line, has
        // its own, and the request is not copied for it.
        if (provider is not StdLibDispatcher && Run?.CallCancellation is { CanBeCanceled: true } cancellation)
        {
            request = request with { Cancellation = cancellation };
        }

        // the thread of an event's handler makes calls of the run too, and is not the one the run started on.
        RuntimeSemanticsEvaluationResult result;
        using (platform.Answering(request))
        using (RunCalls.OnThisThread(Calls))
        {
            result = provider.Dispatch(request, resolver);
        }

        // the run was stopped, and the call it waited for ended with it: what it failed with is not the program's error, which no handler of the program sees.
        if (Calls is { IsCut: true } && Session.Halt.Pending is not RuntimeHaltKind.End)
        {
            Session.Halt.Request(RuntimeHaltKind.Break, request.CallSite);
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        return Returned(result);
    }

    // what the interceptors beside the platform's policy make of a call whose result is worked out without a provider (Abs of an extended intermediate):
    // what the call yields when one refuses or answers it; null when they all let it through.
    internal RuntimeSemanticsEvaluationResult? Intercept(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        foreach (var interceptor in Interceptors)
        {
            if (interceptor is not ExecutionPolicyInterceptor && DecidedBy(interceptor, request, resolver) is { } decided)
            {
                return decided;
            }
        }

        return null;
    }

    // what a call yields when interceptor refuses or answers it; null when it lets the call through.
    private RuntimeSemanticsEvaluationResult? DecidedBy(IExternalCallInterceptor interceptor, ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        var decision = interceptor.Intercept(request, Session);
        if (decision.IsBlocked)
        {
            return Refused(request, decision);
        }

        if (decision.Answer is not { } answer)
        {
            return null;
        }

        var answered = Returned(AnsweredCalls.Yield(Session, Run?.Expressions, request, answer, resolver));
        AnsweredError = answered.ErrorInfo;
        return answered;
    }

    // MS-VBAL has a code for a blocked call, so a handler written for VBA behaves as its author expected: 70, "Permission denied". A halted
    // call stops the program, whatever handler it has. The verbose says which call, arguments and all.
    private RuntimeSemanticsEvaluationResult Refused(ExternalCallRequest request, ExternalCallDecision decision)
        => RuntimeSemanticsEvaluationResult.Error(
            ExecutionPolicyInterceptor.Refusal(Session, decision.IsHalted, request.CallSite, request.Describe(), decision.Reason!));

    // what a call that was made, or answered, gives its call site.
    private RuntimeSemanticsEvaluationResult Returned(RuntimeSemanticsEvaluationResult result)
    {
        // a handler of an event the call raised ended the program (an End, a Stop with no debugger to wait for, a debugger that ended it there), and the
        // statement that made the call has no answer to go on with: the call ends with the program, as the session says (the End of MS-VBAL §5.4.2.20 runs
        // nothing more of it).
        if (Session.Halt.Pending is not null)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        // so does one whose handler left an error, with that error.
        if (Session.Errors.Untrappable is { } untrappable)
        {
            return RuntimeSemanticsEvaluationResult.Error(untrappable);
        }

        // what the call returned is the value of the expression, which the statement holds until it is over (ObjectReferences.HoldTemporarily):
        // an object a library made for it (CreateObject's, an enumerator) lives until whatever it is assigned to holds it.
        if (result.IsSuccess)
        {
            ObjectReferences.HoldTemporarily(Session, result.Result);
        }

        return result;
    }

    // a call of a function of the standard library made without the pipeline, as compiled code makes it: when the only interceptor is the platform's
    // own policy, with nothing to decide of the member (ExecutionPolicyInterceptor.LetsThrough), and when the library is the provider the pipeline
    // would give it to. Any other interceptor, an extension's or an analysis's, keeps the pipeline and sees every call. What the
    // call returns is held as the pipeline holds it.
    internal bool TryCallLibraryDirectly(
        VBTypeMemberSymbol member, IRuntimeValue[] arguments, IRuntimeSymbolResolver resolver, out RuntimeSemanticsEvaluationResult result)
    {
        result = default;
        if (LibraryOf(member) is not { } library)
        {
            return false;
        }

        result = library.Dispatch(new ExternalCallRequest(member, arguments, default), resolver);
        if (result.IsSuccess)
        {
            ObjectReferences.HoldTemporarily(Session, result.Result);
        }

        return true;
    }

    // a call of a member of a class of the standard library on the object the arguments begin with, made without the pipeline as TryCallLibraryDirectly
    // makes one of a module's function: when the member's calls would go to the library, and the object is not an external object. A provider that
    // answers for a member by its object (an automation server's enumerator, a hosted form's controls, a picture) answers only for an external object
    // it holds, so the library is the provider the pipeline gives any other object's call to. None made: the call is the pipeline's.
    internal bool TryCallLibraryMemberDirectly(
        VBTypeMemberSymbol member, IRuntimeValue[] arguments, IRuntimeSymbolResolver resolver, out RuntimeSemanticsEvaluationResult result)
    {
        result = default;
        if (MemberLibraryOf(member) is not { } library || arguments is not [VBRuntimeValue<VBRuntimeObjectId> { StoredValue: var receiver }, ..]
            || Session.ExternalObjects.TryGet(receiver, out _, out _))
        {
            return false;
        }

        result = library.Dispatch(new ExternalCallRequest(member, arguments, default), resolver);
        if (result.IsSuccess)
        {
            ObjectReferences.HoldTemporarily(Session, result.Result);
        }

        return true;
    }

    // the provider that makes the calls of a Declare, when compiled code may make them without the pipeline, as TryCallLibraryDirectly makes a library's: the
    // only interceptor is the platform's own policy, which has nothing to decide or record of the member's calls (ExecutionPolicyInterceptor.
    // LetsLibraryImportThrough), the provider is the one the pipeline gives them to, and it may call the member in the process that runs the program
    // (DeclaredProcedureProvider.MayCallInProcess). Any other interceptor, an extension's or an analysis's, keeps the pipeline and sees every call; so do a
    // refusal, which the pipeline raises, and an audit. Decided once a member.
    internal Native.DeclaredProcedureProvider? InProcessDeclaresOf(VBTypeMemberSymbol member)
        => _declares.TryGetValue(member, out var provider) ? provider : _declares.GetOrAdd(member, DirectDeclaresOf);

    private readonly ConcurrentDictionary<VBTypeMemberSymbol, Native.DeclaredProcedureProvider?> _declares = new(ReferenceEqualityComparer.Instance);

    private Native.DeclaredProcedureProvider? DirectDeclaresOf(VBTypeMemberSymbol member)
    {
        var request = new ExternalCallRequest(member, [], default);
        if (!request.IsLibraryImport || Interceptors is not [ExecutionPolicyInterceptor policy] || Forms.PlatformObjects.Of(Session).Answers(Session, request))
        {
            return null;
        }

        return policy.LetsLibraryImportThrough(request) && RunnerOf(request) is Native.DeclaredProcedureProvider declared && declared.MayCallInProcess(member)
            ? declared
            : null;
    }

    // whether TryCallLibraryMemberDirectly would give the library a call of member on receiver: what a caller that makes the member's work itself, as
    // compiled code does for the members of a Collection, asks before it skips the dispatcher; the answer is the call's, and nothing is dispatched.
    internal bool CanCallLibraryMemberDirectly(VBTypeMemberSymbol member, VBRuntimeObjectId receiver)
        => MemberLibraryOf(member) is not null && !Session.ExternalObjects.TryGet(receiver, out _, out _);

    private readonly ConcurrentDictionary<VBTypeMemberSymbol, StdLibDispatcher?> _libraryCalls = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<VBTypeMemberSymbol, StdLibDispatcher?> _memberCalls = new(ReferenceEqualityComparer.Instance);

    // the library a member's calls go to directly, or none: decided once a member, from the member alone (a request without its arguments).
    private StdLibDispatcher? LibraryOf(VBTypeMemberSymbol member)
        => _libraryCalls.TryGetValue(member, out var library) ? library : _libraryCalls.GetOrAdd(member, DirectLibraryOf);

    // the same, of a member of a class: the object it is called on is the call's to decide (TryCallLibraryMemberDirectly).
    private StdLibDispatcher? MemberLibraryOf(VBTypeMemberSymbol member)
        => _memberCalls.TryGetValue(member, out var library) ? library
            : _memberCalls.GetOrAdd(member, called => StdLibDispatcher.HasReceiver(called) ? DirectLibraryOf(called, onAnObject: true) : null);

    private StdLibDispatcher? DirectLibraryOf(VBTypeMemberSymbol member) => DirectLibraryOf(member, onAnObject: false);

    private StdLibDispatcher? DirectLibraryOf(VBTypeMemberSymbol member, bool onAnObject)
    {
        // a member of a class is called on an object, which a provider may answer for by the object: a module's function is decided by itself, and a
        // member of a class by its object too (TryCallLibraryMemberDirectly).
        var request = new ExternalCallRequest(member, [], default);
        if (StdLibDispatcher.HasReceiver(member) != onAnObject || request.IsAutomation || request.IsLibraryImport
            || Interceptors is not [ExecutionPolicyInterceptor policy])
        {
            return null;
        }

        // the policy decides the member once, here, and never on the direct path: a member it has something to decide of keeps the pipeline.
        return RunnerOf(request) is StdLibDispatcher library && policy.LetsThrough(library, request)
            ? library
            : null;
    }

    // nothing here can run it. For a library import that is "the library call could not be made", which is what error 48 says, and for a member of a
    // library's class it is 429. Any other member is the standard library's, whose provider every session has: a call of one that reaches none is a fault
    // of the platform's, an internal error.
    private static RuntimeSemanticsEvaluationResult Unreachable(ExternalCallRequest request)
        => RuntimeSemanticsEvaluationResult.Error(request switch
        {
            { IsLibraryImport: true } => VBRuntimeErrorInfo.For(VBRuntimeErrorId.ErrorInLoadingDll, request.CallSite,
                $"{request.Describe()} could not be called: this platform has no provider for library imports."),
            // 429 is what VBA reports for a class it cannot get an object of, and the same for a member of one it cannot reach.
            { IsAutomation: true } => VBRuntimeErrorInfo.For(VBRuntimeErrorId.ActiveXComponentCantCreateObject, request.CallSite,
                string.Format(CultureInfo.CurrentCulture, Exceptions.VBAutomation_NoServers_Verbose, request.Describe())),
            _ => VBRuntimeErrorInfo.For(VBRuntimeErrorId.InternalError, request.CallSite,
                $"{request.Describe()} could not be called: nothing here can reach it."),
        });
}
