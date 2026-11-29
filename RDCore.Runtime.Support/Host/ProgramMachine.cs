using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Hosting.Json;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Runtime.Shared;
using System.Globalization;
using System.Text.Json.Nodes;

namespace RDCore.Runtime.Support.Host;

// a machine of a program: the session of one provider, which runs one invocation at a time, by name, with arguments and a result as JSON (JsonValues).
// Composing a pipeline makes the session's lifecycle its own (ClassLifecycle), so one is composed only while nothing runs: an invocation or a reset that
// finds another running is answered without one. ownsSession: whether disposing the machine disposes the provider. A machine disposed while it runs an
// invocation or a reset lets go of its session once that ends, not under it.
internal sealed class ProgramMachine(EnvironmentSessionProvider provider, IErrorDetailsRecorder errorDetails, bool ownsSession) : IProgramMachine
{
    private int _busy;
    private int _disposed;

    // the values of the calls an invocation marks as the machine's (ProgramCall.MachineHeld), by their names, each in a cell of its own that holds it: a
    // reset lets go of them, and an end of the program (an End, an error that ends a run) wipes them with the session. Used only while the machine is busy.
    private readonly Dictionary<string, (VBTypedValue Value, IBindingHandle Cell)> _held = new(StringComparer.Ordinal);

    public async Task<ProgramInvocationResult> InvokeAsync(ProgramInvocation invocation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        CheckShape(invocation);
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return ProgramInvocationResult.Ended(ExecutionOutcome.Refused, Resources.Host_AProgramIsRunning);
        }

        try
        {
            var session = provider.Session;
            if (PlanOf(session, invocation, out var explanation) is not { } plan)
            {
                return ProgramInvocationResult.Ended(ExecutionOutcome.NotFound, explanation);
            }

            var pipeline = RuntimeExecutionPipeline.Create(session, provider.Image, errorDetails, cancellationToken, outside: provider.Outside);
            var run = new PlanRun();
            var result = await provider.Execution.InvokeAsync(
                pipeline, plan.First, (running, calls) => Run(running, pipeline, calls, plan, invocation, run), cancellationToken);

            // an End, or an error that ended the run, wiped the session: the objects the machine held are gone with it.
            if (result.Outcome is ExecutionOutcome.Halted or ExecutionOutcome.NotImplemented
                || result.Outcome is ExecutionOutcome.RuntimeError && run.Calls?.Ended is not null)
            {
                _held.Clear();
            }

            return result.Outcome switch
            {
                ExecutionOutcome.Completed when run.Returns => ProgramInvocationResult.Returned(run.Value),
                ExecutionOutcome.Completed => ProgramInvocationResult.Completed(),
                ExecutionOutcome.RuntimeError => ProgramInvocationResult.RuntimeError(result.ErrorNumber, result.ErrorMessage, result.ErrorCode),
                ExecutionOutcome.Halted => ProgramInvocationResult.Ended(ExecutionOutcome.Halted, Resources.Host_TheProgramEnded),
                var other => ProgramInvocationResult.Ended(other, result.ErrorMessage),
            };
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
            ReleaseIfDisposed();
        }
    }

    public async Task<bool> ResetAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return false;
        }

        try
        {
            var pipeline = RuntimeExecutionPipeline.Create(provider.Session, provider.Image, errorDetails, cancellationToken, outside: provider.Outside);
            var reset = await provider.Execution.ResetAsync(pipeline, cancellationToken, LetGoOfHeld);
            _held.Clear();

            // an error a Terminate left unhandled ends that Terminate, and the reset goes on: the machine is as it was made either way.
            return reset.Outcome is ExecutionOutcome.Completed or ExecutionOutcome.RuntimeError;
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
            ReleaseIfDisposed();
        }
    }

    public ValueTask DisposeAsync()
    {
        Volatile.Write(ref _disposed, 1);
        ReleaseIfDisposed();
        return ValueTask.CompletedTask;
    }

    // once the machine is disposed, whichever comes last, the dispose or the end of what runs, lets go of the session, only once: it holds the machine as
    // busy for good, so that nothing runs in the session after.
    private void ReleaseIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0 && Interlocked.CompareExchange(ref _busy, 1, 0) == 0 && ownsSession)
        {
            provider.Dispose();
        }
    }

    // the held values are let go of in the reverse of the order they were made in, as a run lets go of its calls' values; a Terminate that ends the
    // program stops it there, and the wipe does the rest.
    private void LetGoOfHeld(IRuntimeSession session)
    {
        foreach (var (_, cell) in _held.Values.Reverse())
        {
            if (session.Halt.Pending is not null || session.Errors.Untrappable is not null)
            {
                return;
            }

            ObjectReferences.Release(session, cell);
        }
    }

    // what the host got wrong in the shape of the invocation, before anything runs: two calls of one name; an argument that names a call that is not one
    // of the calls made before it; a guard or a result call that is machine-held or makes a new object; a new object given arguments; an argument that
    // passes the error or the run's value to a call that is given neither.
    private static void CheckShape(ProgramInvocation invocation)
    {
        var named = new HashSet<string>(StringComparer.Ordinal);
        var made = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in invocation.Calls)
        {
            CheckCall(call, inPlace: true, Taken.None);
            made.Add(call.Name);
        }

        CheckArguments(invocation.ProcedureArguments, Taken.None);
        foreach (var guard in invocation.Guards)
        {
            CheckCall(guard, inPlace: guard.Procedure is not null && !guard.MachineHeld, Taken.None);
        }

        CheckArguments(invocation.Factory?.Arguments ?? [], Taken.None);
        CheckArguments(invocation.BeforeProcedure?.Arguments ?? [], Taken.None);
        CheckArguments(invocation.OnError?.Arguments ?? [], Taken.Error);
        foreach (var result in invocation.ResultCalls)
        {
            CheckCall(result, inPlace: result.Procedure is not null && !result.MachineHeld, Taken.Result);
        }

        void CheckCall(ProgramCall call, bool inPlace, Taken taken)
        {
            if (!inPlace)
            {
                throw new ArgumentException(Verbose(Resources.Host_CallOutOfPlace, call.Name), nameof(invocation));
            }

            if (call.Procedure is null && call.Arguments.Count > 0)
            {
                throw new ArgumentException(Verbose(Resources.Host_NewWithArguments, call.Name), nameof(invocation));
            }

            CheckArguments(call.Arguments, taken);
            if (!named.Add(call.Name))
            {
                throw new ArgumentException(Verbose(Resources.Host_CallNamedTwice, call.Name), nameof(invocation));
            }
        }

        void CheckArguments(IReadOnlyList<ProgramArgument> arguments, Taken taken)
        {
            foreach (var argument in arguments)
            {
                if (argument is ProgramCallArgument { Call: var call } && !made.Contains(call))
                {
                    throw new ArgumentException(Verbose(Resources.Host_NoEarlierCall, argument.Parameter, call), nameof(invocation));
                }

                if (argument is ProgramErrorArgument && taken is not Taken.Error || argument is ProgramResultArgument && taken is not Taken.Result)
                {
                    throw new ArgumentException(Verbose(Resources.Host_ArgumentOutOfPlace, argument.Parameter), nameof(invocation));
                }
            }
        }
    }

    // what a call is given besides its JSON values and the values of the calls: the procedure's error (the error hook), or the run's value (a result call).
    private enum Taken
    {
        None,
        Error,
        Result,
    }

    // a call of the invocation, found before anything runs: the function it calls, run on the default instance of Class when it has one; with no function,
    // a new object of Class, or, with no class either, the value the machine holds for it already, which is not made again. OfAnExtension: the function is
    // of a library of an extension, whose provider answers it.
    private sealed record class PlannedCall(ProgramCall Call, VBTypeMemberSymbol? Function, VBClassModuleSymbol? Class, bool OfAnExtension = false);

    // a hook, found before anything runs: the interface, and its member, which the object calls its own implementation of.
    private sealed record class PlannedHook(ProgramHookCall Hook, VBClassModuleSymbol Interface, VBTypeMemberSymbol Member);

    // what an invocation calls, each found before anything runs: its calls, its guards, its factory, its procedure (which a factory's object has instead
    // when there is one), its hooks and its result calls.
    private sealed record class Plan(
        IReadOnlyList<PlannedCall> Calls, IReadOnlyList<PlannedCall> Guards, VBClassModuleSymbol? Class, VBTypeMemberSymbol? Factory,
        VBTypeMemberSymbol? Procedure, PlannedHook? BeforeProcedure, PlannedHook? OnError, IReadOnlyList<PlannedCall> ResultCalls)
    {
        public VBTypeMemberSymbol First => Factory ?? Procedure!;
    }

    private Plan? PlanOf(IRuntimeSession session, ProgramInvocation invocation, out string explanation)
    {
        explanation = string.Empty;
        if (CallsOf(session, invocation.Calls, held: true, ref explanation) is not { } calls
            || CallsOf(session, invocation.Guards, held: false, ref explanation) is not { } guards
            || CallsOf(session, invocation.ResultCalls, held: false, ref explanation) is not { } results)
        {
            return null;
        }

        PlannedHook? before = null, onError = null;
        var extensions = provider.Outside.ExtensionLibraries;
        if (invocation.BeforeProcedure is { } beforeHook && (before = HookOf(session, beforeHook, extensions, out explanation)) is null
            || invocation.OnError is { } errorHook && (onError = HookOf(session, errorHook, extensions, out explanation)) is null)
        {
            return null;
        }

        if (invocation.Factory is { } factoryCall)
        {
            if (!session.Symbols.TryGetModule(invocation.Module, out var module)
                || module is not VBClassModuleSymbol { IsDocument: false } classModule || IsOfALibrary(module)
                || !classModule.GetProperty(SymbolProperties.PredeclaredId))
            {
                explanation = Verbose(Resources.Host_NoDefaultInstance, invocation.Module);
                return null;
            }

            if (PublicProcedureOf(session, module, factoryCall.Procedure, functionsOnly: true) is not { } factory)
            {
                explanation = Verbose(Resources.Host_NoSuchFunction, module.Name, factoryCall.Procedure);
                return null;
            }

            return new Plan(calls, guards, classModule, factory, Procedure: null, before, onError, results);
        }

        if (ProcedureOf(session, invocation, out var target, out explanation) is not { } procedure)
        {
            return null;
        }

        return new Plan(calls, guards, target, Factory: null, procedure, before, onError, results);
    }

    // each call found as PlannedCall has it: a held one (held) is not looked for again once the machine holds its value.
    private List<PlannedCall>? CallsOf(IRuntimeSession session, IReadOnlyList<ProgramCall> calls, bool held, ref string explanation)
    {
        var planned = new List<PlannedCall>(calls.Count);
        foreach (var call in calls)
        {
            if (held && call.MachineHeld && _held.ContainsKey(call.Name))
            {
                planned.Add(new PlannedCall(call, Function: null, Class: null));
                continue;
            }

            if (CallOf(session, call, provider.Outside.ExtensionLibraries, out explanation) is not { } found)
            {
                return null;
            }

            planned.Add(found);
        }

        return planned;
    }

    // a function of a standard module, the program's, an RD-VBA library's or a library's of one of the extensions (Library.Module); a function of a
    // predeclared class of the program, run on its default instance; or, with no procedure, a new object of a class of the program.
    private static PlannedCall? CallOf(
        IRuntimeSession session, ProgramCall call, IReadOnlyList<LoadedExtensionLibrary> extensions, out string explanation)
    {
        explanation = string.Empty;
        var module = ModuleNamed(session, call.Module, extensions, out var ofALibrary);
        if (ofALibrary && module is not VBStandardModuleSymbol)
        {
            explanation = Verbose(Resources.Host_NoSuchLibraryModule, call.Module);
            return null;
        }

        if (module is not (VBStandardModuleSymbol or VBClassModuleSymbol { IsDocument: false }))
        {
            explanation = Verbose(Resources.Host_NoSuchModule, call.Module);
            return null;
        }

        if (call.Procedure is not { } name)
        {
            if (module is not VBClassModuleSymbol made)
            {
                explanation = Verbose(Resources.Host_NoClassToMake, call.Module);
                return null;
            }

            return new PlannedCall(call, Function: null, made);
        }

        var classModule = module as VBClassModuleSymbol;
        if (classModule is not null && !classModule.GetProperty(SymbolProperties.PredeclaredId))
        {
            explanation = Verbose(Resources.Host_NoDefaultInstance, call.Module);
            return null;
        }

        if (PublicProcedureOf(session, module, name, functionsOnly: true) is not { } function)
        {
            explanation = Verbose(Resources.Host_NoSuchFunction, module.Name, name);
            return null;
        }

        return new PlannedCall(call, function, classModule, OfAnExtension: ofALibrary && IsOfAnExtension(module, extensions));
    }

    // the interface, a class of the program or of a library (Library.Class), and its member, a function.
    private static PlannedHook? HookOf(
        IRuntimeSession session, ProgramHookCall hook, IReadOnlyList<LoadedExtensionLibrary> extensions, out string explanation)
    {
        explanation = string.Empty;
        if (ModuleNamed(session, hook.Interface, extensions, out _) is not VBClassModuleSymbol @interface)
        {
            explanation = Verbose(Resources.Host_NoSuchInterface, hook.Interface);
            return null;
        }

        if (PublicProcedureOf(session, @interface, hook.Member, functionsOnly: true) is not { } member)
        {
            explanation = Verbose(Resources.Host_NoSuchFunction, @interface.Name, hook.Member);
            return null;
        }

        return new PlannedHook(hook, @interface, member);
    }

    // a module by the name a host gives it: the program's own, or Library.Module, a module of a library the program references whose code runs in the
    // session (an RD-VBA project's), private modules included, or one of a library of the extensions, whose provider answers its calls. Names are compared
    // as RD-VBA compares them.
    private static VBModuleSymbol? ModuleNamed(
        IRuntimeSession session, string name, IReadOnlyList<LoadedExtensionLibrary> extensions, out bool ofALibrary)
    {
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        ofALibrary = dot >= 0;
        if (!ofALibrary)
        {
            return session.Symbols.TryGetModule(name, out var module) && !IsOfALibrary(module) ? module : null;
        }

        var (library, moduleName) = (name[..dot], name[(dot + 1)..]);
        return session.Symbols is SessionSymbols { Table: var table }
            ? table.All().OfType<VBModuleSymbol>().FirstOrDefault(module => module.Name.Equals(moduleName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(module.GetProperty(SymbolProperties.Library), library, StringComparison.OrdinalIgnoreCase)
                && (module is VBClassModuleSymbol || module.GetProperty(SymbolProperties.OfSourceProject) || IsOfAnExtension(module, extensions)))
            : null;
    }

    private static bool IsOfAnExtension(Symbol module, IReadOnlyList<LoadedExtensionLibrary> extensions)
        => module.GetProperty(SymbolProperties.Library) is { } library
            && extensions.Any(extension => string.Equals(extension.Library.Name, library, StringComparison.OrdinalIgnoreCase));

    // a Public (or implicitly public) Sub, Function or Property Get of a standard module, or of a class of the program, which runs on the class's default
    // instance or on an object made for the invocation (Bind). A document module's object is its host's, a library's class has no code of the program, and
    // a Declare is not code the program wrote. The program's JSON schemas describe the same procedures (ComposedProgram.JsonSchemasAsync).
    internal static VBTypeMemberSymbol? ProcedureOf(
        IRuntimeSession session, ProgramInvocation invocation, out VBClassModuleSymbol? classModule, out string explanation)
    {
        (classModule, explanation) = (null, string.Empty);
        if (!session.Symbols.TryGetModule(invocation.Module, out var module)
            || module is not (VBStandardModuleSymbol or VBClassModuleSymbol { IsDocument: false })
            || module is VBClassModuleSymbol && IsOfALibrary(module))
        {
            explanation = Verbose(Resources.Host_NoSuchModule, invocation.Module);
            return null;
        }

        classModule = module as VBClassModuleSymbol;
        var procedure = PublicProcedureOf(session, module, invocation.Procedure, functionsOnly: false);
        if (procedure is null)
        {
            explanation = Verbose(Resources.Host_NoSuchProcedure, module.Name, invocation.Procedure);
        }

        return procedure;
    }

    private static bool IsOfALibrary(Symbol module) => module.GetProperty(SymbolProperties.Library) is not null;

    // a Public (or implicitly public) Property Get or Function, or Sub, of a module, none of them a Declare. The members of a class of a library whose code
    // is not in the session (an extension's) are those of its description, which its class holds.
    private static VBTypeMemberSymbol? PublicProcedureOf(IRuntimeSession session, Symbol module, string name, bool functionsOnly)
        => (module is VBClassModuleSymbol classModule && IsOfALibrary(module) && !module.GetProperty(SymbolProperties.OfSourceProject)
                ? classModule.DefaultInterfaceMembers.AsEnumerable()
                : session.Symbols.MembersOf(module.Uri)).FirstOrDefault(member =>
            member.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            && member.AccessModifier is AccessModifier.Public or AccessModifier.Implicit
            && member is VBPropertyGetMemberSymbol
                or VBFunctionMemberSymbol and not VBExternalFunctionMemberSymbol
                or VBProcedureMemberSymbol and not (VBExternalSubMemberSymbol or VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol)
            && (!functionsOnly || member is VBPropertyGetMemberSymbol or VBFunctionMemberSymbol));

    // what one run of a plan leaves for the machine: the calls it made, and the run's value, as JSON.
    private sealed class PlanRun
    {
        public InvocationCalls? Calls { get; set; }

        public bool Returns { get; set; }

        public JsonNode? Value { get; set; }
    }

    // what the arguments of a call are made of besides JSON values: the values of the calls, by their names; the run's value, for a result call; the
    // procedure's error, for the error hook.
    private sealed record class Given(IReadOnlyDictionary<string, VBTypedValue> Values, VBTypedValue? Result = null, IVBRaisableError? Error = null);

    // the plan, in one run: the values its calls and its factory make, and the objects that answer for the procedure, are held in cells of their own for
    // as long as the run needs them, and let go of in the reverse of the order they were made in once the run's value is taken, or the invocation is
    // refused. A value the machine holds is kept, and one made for a call the machine holds is the machine's from then on. A call that ended the run
    // leaves everything to the run's end.
    private IVBRaisableError? Run(
        IRuntimeSession session, RuntimeExecutionPipeline pipeline, InvocationCalls calls, Plan plan, ProgramInvocation invocation, PlanRun run)
    {
        run.Calls = calls;
        var made = new List<IBindingHandle>();
        var refusal = RunPlan(session, pipeline, calls, plan, invocation, run, made);
        if (calls.Ended is null && session.Halt.Pending is null)
        {
            for (var index = made.Count - 1; index >= 0 && session.Halt.Pending is null; index--)
            {
                ObjectReferences.Release(session, made[index]);
            }
        }

        return refusal;
    }

    private IVBRaisableError? RunPlan(
        IRuntimeSession session, RuntimeExecutionPipeline pipeline, InvocationCalls calls, Plan plan, ProgramInvocation invocation, PlanRun run,
        List<IBindingHandle> made)
    {
        var values = new Dictionary<string, VBTypedValue>(StringComparer.Ordinal);
        var given = new Given(values);
        foreach (var planned in plan.Calls)
        {
            var call = planned.Call;
            if (planned is { Function: null, Class: null })
            {
                values[call.Name] = _held[call.Name].Value;
                continue;
            }

            if (!TryValueOf(session, pipeline, calls, planned, given, out var returned, out var refused))
            {
                return refused;
            }

            if (ObjectOf(returned) is not { } service)
            {
                return Refused(
                    VBRuntimeErrorId.TypeMismatch, Verbose(Resources.Host_CallReturnedNoObject_Verbose, call.Module, call.Procedure ?? string.Empty));
            }

            var (kept, cell) = ObjectReferences.Keep(session, service);
            if (call.MachineHeld)
            {
                _held[call.Name] = (kept, cell);
            }
            else
            {
                made.Add(cell);
            }

            values[call.Name] = kept;
        }

        // a guard that answers for the procedure skips everything up to the result calls.
        foreach (var guard in plan.Guards)
        {
            if (!TryValueOf(session, pipeline, calls, guard, given, out var returned, out var refused))
            {
                return refused;
            }

            if (Answer(session, returned, $"{guard.Call.Module}.{guard.Call.Procedure}", made, out var answer) is { } notAnObject)
            {
                return notAnObject;
            }

            if (answer is not null)
            {
                return Finish(session, pipeline, calls, plan, given, run, made, answer);
            }
        }

        var procedure = plan.Procedure;
        VBObjectValue? controller = null;
        (Func<RuntimeSemanticsEvaluationResult> Make, string Class)? me = null;
        if (plan.Factory is { } factory)
        {
            var classModule = plan.Class!;
            var factoryCall = invocation.Factory!;
            var (arguments, refused) = Bind(
                session, pipeline, factory, (() => RuntimeExpressionEvaluator.DefaultInstanceOf(session, classModule), classModule.Name),
                factoryCall.Arguments, given);
            if (refused is not null)
            {
                return refused;
            }

            if (!calls.TryCall(session, factory, arguments!, out var returned))
            {
                return null;
            }

            if (ObjectOf(returned) is not { } factoryValue)
            {
                return Refused(VBRuntimeErrorId.TypeMismatch, Verbose(Resources.Host_FactoryReturnedNoObject_Verbose, classModule.Name, factory.Name));
            }

            if (factoryValue.IsNothing())
            {
                return Refused(
                    VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet,
                    Verbose(Resources.Host_FactoryReturnedNothing_Verbose, classModule.Name, factory.Name));
            }

            var (kept, cell) = ObjectReferences.Keep(session, factoryValue);
            made.Add(cell);

            // the procedure is a member of the object's own class, which the factory's declared type does not say: it is found as a late-bound call finds it.
            procedure = session.Symbols.TryGetInstance(factoryValue.Value, out var instance) && !IsOfALibrary(instance.ClassModule)
                ? PublicProcedureOf(session, instance.ClassModule, invocation.Procedure, functionsOnly: false)
                : null;
            if (procedure is null)
            {
                return Refused(
                    VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod,
                    Verbose(Resources.Host_ObjectHasNoProcedure_Verbose, factory.Name, invocation.Procedure));
            }

            controller = (VBObjectValue)kept;
            me = (() => RuntimeSemanticsEvaluationResult.Success(kept), instance!.ClassModule.Name);
        }
        else if (plan.Class is { } classModule)
        {
            Func<RuntimeSemanticsEvaluationResult> make = classModule.GetProperty(SymbolProperties.PredeclaredId)
                ? () => RuntimeExpressionEvaluator.DefaultInstanceOf(session, classModule)
                : () => RuntimeExpressionEvaluator.CreateObject(session, classModule);

            // a hook needs the object before the procedure's arguments are bound: it is made then, and the procedure runs on it.
            if (plan.BeforeProcedure is not null || plan.OnError is not null)
            {
                var madeObject = make();
                if (!madeObject.IsSuccess || madeObject.Result is not VBObjectValue instance)
                {
                    return madeObject.ErrorInfo ?? Refused(
                        VBRuntimeErrorId.ApplicationDefinedOrObjectDefinedError, Verbose(Resources.Host_InitializeEnded_Verbose, classModule.Name));
                }

                controller = instance;
                make = () => RuntimeSemanticsEvaluationResult.Success(instance);
            }

            me = (make, classModule.Name);
        }

        if (plan.BeforeProcedure is { } before && controller is not null && ImplementationOf(session, controller, before) is { } beforeMember)
        {
            if (!TryHook(session, pipeline, calls, before, beforeMember, controller, me!.Value.Class, given, out var returned, out var refused))
            {
                return refused;
            }

            if (Answer(session, returned, $"{before.Interface.Name}.{before.Member.Name}", made, out var answer) is { } notAnObject)
            {
                return notAnObject;
            }

            if (answer is not null)
            {
                return Finish(session, pipeline, calls, plan, given, run, made, answer);
            }
        }

        var procedureArguments = invocation.Arguments.Select(pair => (ProgramArgument)new ProgramValueArgument(pair.Key, pair.Value))
            .Concat(invocation.ProcedureArguments).ToList();
        var (bound, refusal) = Bind(session, pipeline, procedure!, me, procedureArguments, given);
        if (refusal is not null)
        {
            return refusal;
        }

        VBTypedValue? value;
        if (plan.OnError is { } onError && controller is not null && ImplementationOf(session, controller, onError) is { } handler)
        {
            if (!calls.TryCatch(session, procedure!, bound!, out value, out var caught))
            {
                return null;
            }

            if (caught is { } error)
            {
                return Handled(session, pipeline, calls, plan, given with { Error = error.ErrorInfo }, run, made, onError, handler, controller, error);
            }
        }
        else if (!calls.TryCall(session, procedure!, bound!, out value))
        {
            return null;
        }

        return procedure is VBReturningMemberSymbol
            ? Finish(session, pipeline, calls, plan, given, run, made, value ?? VBEmptyValue.Empty)
            : Finish(session, pipeline, calls, plan, given, run, made, answer: null);
    }

    // MS-VBAL §6.1.3.2.1.1: the error hook handles the procedure's error as the error handler of a caller does, and an object it returns is the run's
    // value; the error is cleared then, as leaving a handler clears it. Nothing, or a value that is not an object, leaves the error unhandled: it ends the
    // run. An error in the hook, or one its arguments raise, ends the run with that error.
    private IVBRaisableError? Handled(
        IRuntimeSession session, RuntimeExecutionPipeline pipeline, InvocationCalls calls, Plan plan, Given given, PlanRun run, List<IBindingHandle> made,
        PlannedHook onError, VBTypeMemberSymbol handler, VBObjectValue controller, RuntimeSemanticsEvaluationResult caught)
    {
        var (arguments, refused) = Bind(
            session, pipeline, onError.Member, (() => RuntimeSemanticsEvaluationResult.Success(controller), onError.Interface.Name),
            onError.Hook.Arguments, given);
        if (refused is not null)
        {
            calls.End(RuntimeSemanticsEvaluationResult.Error(refused));
            return null;
        }

        if (!calls.TryCall(session, handler, arguments!, out var returned))
        {
            return null;
        }

        if (ObjectOf(returned) is not { } answer || answer.IsNothing())
        {
            calls.End(caught);
            return null;
        }

        var (kept, cell) = ObjectReferences.Keep(session, answer);
        made.Add(cell);
        _ = session.Errors.Clear();
        return Finish(session, pipeline, calls, plan, given, run, made, kept);
    }

    // the result calls, each given the run's value (Empty for a Sub's), which its value replaces; then the run's value, as JSON. A run with no value (a
    // Sub's, with no result call) returns none.
    private IVBRaisableError? Finish(
        IRuntimeSession session, RuntimeExecutionPipeline pipeline, InvocationCalls calls, Plan plan, Given given, PlanRun run, List<IBindingHandle> made,
        VBTypedValue? answer)
    {
        var current = answer;
        foreach (var result in plan.ResultCalls)
        {
            if (!TryValueOf(session, pipeline, calls, result, given with { Result = current ?? VBEmptyValue.Empty }, out var returned, out var refused))
            {
                return refused;
            }

            current = returned ?? VBEmptyValue.Empty;
            if (ObjectOf(current) is { } held && !held.IsNothing())
            {
                var (kept, cell) = ObjectReferences.Keep(session, held);
                made.Add(cell);
                current = kept;
            }
        }

        run.Returns = current is not null;
        if (current is null)
        {
            return null;
        }

        // the value is converted after the procedure has run, and a conversion can run more of the program (an object's Property Get): an End in it ends
        // the invocation as an End in the procedure does.
        var untaken = new JsonValues(session, session.Symbols.Resolver).ToJson(current, out var json);
        run.Value = json;
        return untaken;
    }

    // a guard's or a hook's value: Nothing lets the run go on (answer is null), an object answers for the procedure and is held for the rest of the run,
    // and any other value is 13.
    private static IVBRaisableError? Answer(IRuntimeSession session, VBTypedValue? returned, string name, List<IBindingHandle> made, out VBTypedValue? answer)
    {
        answer = null;
        if (ObjectOf(returned) is not { } value)
        {
            return Refused(VBRuntimeErrorId.TypeMismatch, Verbose(Resources.Host_AnswerNotAnObject_Verbose, name));
        }

        if (!value.IsNothing())
        {
            var (kept, cell) = ObjectReferences.Keep(session, value);
            made.Add(cell);
            answer = kept;
        }

        return null;
    }

    // a call's value: a new object of its class, made as New makes one (MS-VBAL §5.6.8), or what its function returned, run on its class's default
    // instance when it has a class (MS-VBAL §5.2.4.1.2). False when the call ended the run (refusal is null) or was refused.
    private static bool TryValueOf(
        IRuntimeSession session, RuntimeExecutionPipeline pipeline, InvocationCalls calls, PlannedCall planned, Given given, out VBTypedValue? value,
        out IVBRaisableError? refusal)
    {
        (value, refusal) = (null, null);
        if (planned.Function is not { } function)
        {
            var classModule = planned.Class!;
            var made = RuntimeExpressionEvaluator.CreateObject(session, classModule);
            if (!made.IsSuccess || made.Result is not VBObjectValue created)
            {
                refusal = made.ErrorInfo ?? Refused(
                    VBRuntimeErrorId.ApplicationDefinedOrObjectDefinedError, Verbose(Resources.Host_InitializeEnded_Verbose, classModule.Name));
                return false;
            }

            value = created;
            return true;
        }

        var me = planned.Class is { } predeclared
            ? (() => RuntimeExpressionEvaluator.DefaultInstanceOf(session, predeclared), predeclared.Name)
            : ((Func<RuntimeSemanticsEvaluationResult> Make, string Class)?)null;
        var (arguments, refused) = Bind(session, pipeline, function, me, planned.Call.Arguments, given);
        if (refused is not null)
        {
            refusal = refused;
            return false;
        }

        return planned.OfAnExtension
            ? calls.TryCallLibrary(session, function, arguments!, out value)
            : calls.TryCall(session, function, arguments!, out value);
    }

    private static bool TryHook(
        IRuntimeSession session, RuntimeExecutionPipeline pipeline, InvocationCalls calls, PlannedHook hook, VBTypeMemberSymbol implementation,
        VBObjectValue controller, string className, Given given, out VBTypedValue? value, out IVBRaisableError? refusal)
    {
        value = null;
        (var arguments, refusal) = Bind(
            session, pipeline, hook.Member, (() => RuntimeSemanticsEvaluationResult.Success(controller), className), hook.Hook.Arguments, given);
        return refusal is null && calls.TryCall(session, implementation, arguments!, out value);
    }

    // MS-VBAL §5.2.4.2, §5.3.1.9: the member of the object's class that implements the hook's member, when the object is of the interface (TypeOf,
    // MS-VBAL §5.6.7); null when it is not, and the hook does not run. The arguments are bound for the interface's member, as a call through a variable
    // declared as the interface binds them: the implementation has parameters of its own names.
    private static VBTypeMemberSymbol? ImplementationOf(IRuntimeSession session, VBObjectValue controller, PlannedHook hook)
    {
        if (RuntimeExpressionEvaluator.IsInstanceOf(session, controller.Value, hook.Interface) != true
            || !session.Symbols.TryGetInstance(controller.Value, out var instance))
        {
            return null;
        }

        return instance.ClassModule.Uri.AbsoluteUri == hook.Interface.Uri.AbsoluteUri
            ? hook.Member
            : instance.ClassModule.FindImplementation(hook.Interface, hook.Member);
    }

    // the object a call returned, as an object or in a Variant; null for a value that is not an object.
    private static VBObjectValue? ObjectOf(VBTypedValue? value) => value switch
    {
        VBObjectValue held => held,
        VBVariantValue { TypedValue: VBObjectValue held } => held,
        _ => null,
    };

    // the arguments by their parameters' names, as RD-VBA compares names: one naming no parameter is 448, a parameter given none that is not Optional is 449,
    // and a value of no parameter's type is the error its conversion is (13, or 94 for null). An Optional one given none is what a call that omits it passes;
    // a ParamArray is given nothing. Two names that differ only by case are one name given twice: 448 as well. A call's value is passed as it is, to a
    // parameter it can be assigned to without a conversion (Passed); a part of the error is converted as the JSON value it is.
    // The Me of a member of a class is taken once the names are bound and before the arguments are made. A predeclared class's is its default instance,
    // the program's, which keeps its state from one invocation to the next: a reference to it makes it when it holds none, as the class's name does in code.
    // Any other class's is a new object of the class, made as New makes one and held as the invocation's temporary, which lets go of it once the value is
    // taken: its Class_Terminate runs then. A Class_Initialize runs when the object is made, and an error it leaves unhandled is the invocation's.
    private static (IRuntimeValue[]? Arguments, IVBRaisableError? Refusal) Bind(
        IRuntimeSession session, RuntimeExecutionPipeline pipeline, VBTypeMemberSymbol procedure,
        (Func<RuntimeSemanticsEvaluationResult> Make, string Class)? me, IReadOnlyList<ProgramArgument> arguments, Given given)
    {
        var parameters = RuntimeProcedureInvoker.GetParameters(procedure);
        var named = new Dictionary<string, ProgramArgument>(StringComparer.OrdinalIgnoreCase);
        foreach (var argument in arguments)
        {
            var name = argument.Parameter;
            if (!parameters.Any(parameter => parameter is not ParamArrayParameterSymbol && !IsMe(parameter)
                && parameter.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                return (null, Refused(VBRuntimeErrorId.NamedArgumentNotFound, Verbose(Resources.Host_NamedArgumentNotFound_Verbose, procedure.Name, name)));
            }

            if (!named.TryAdd(name, argument))
            {
                return (null, Refused(VBRuntimeErrorId.NamedArgumentNotFound, Verbose(Resources.Host_ArgumentGivenTwice_Verbose, name)));
            }
        }

        var json = new JsonValues(session, session.Symbols.Resolver);
        var bound = new IRuntimeValue[parameters.Length];
        for (var index = 0; index < parameters.Length; index++)
        {
            var parameter = parameters[index];
            if (IsMe(parameter) && me is { } target)
            {
                var made = target.Make();
                if (!made.IsSuccess || made.Result is not VBObjectValue instance)
                {
                    return (null, made.ErrorInfo ?? Refused(
                        VBRuntimeErrorId.ApplicationDefinedOrObjectDefinedError, Verbose(Resources.Host_InitializeEnded_Verbose, target.Class)));
                }

                bound[index] = instance.RuntimeValue;
            }
            else if (parameter is ParamArrayParameterSymbol)
            {
                bound[index] = new VBRuntimeValue<VBRuntimeArrayValue>(new VBRuntimeArrayValue(new VBFixedSizeArrayValue([(0, -1)])));
            }
            else if (named.TryGetValue(parameter.Name, out var argument))
            {
                var refusal = argument switch
                {
                    ProgramCallArgument { Call: var call }
                        => Passed(session, (VBObjectValue)given.Values[call], parameter, call, out var value) ?? Bound(value),
                    ProgramValueArgument { Value: var value } => Converted(value),
                    ProgramErrorArgument { Part: ProgramErrorPart.Number } => Converted(JsonValue.Create(given.Error!.ErrorId)),
                    ProgramErrorArgument => Converted(JsonValue.Create(given.Error!.Description)),
                    ProgramResultArgument => PassedResult(session, given.Result!, parameter, out var value) ?? Bound(value),
                    _ => throw new ArgumentException(argument.GetType().Name, nameof(arguments)),
                };
                if (refusal is not null)
                {
                    return (null, refusal);
                }
            }
            else if (parameter.IsOptional && pipeline.Expressions.OmittedArgument(session, parameter) is { IsSuccess: true, Result: { } omitted })
            {
                bound[index] = omitted.RuntimeValue;
            }
            else
            {
                return (null,
                    Refused(VBRuntimeErrorId.ArgumentNotOptional, Verbose(Resources.Host_ArgumentNotOptional_Verbose, parameter.Name, procedure.Name)));
            }

            IVBRaisableError? Converted(JsonNode? value) => json.FromJson(value, parameter.ResolvedType, out var converted) ?? Bound(converted!.RuntimeValue);

            IVBRaisableError? Bound(IRuntimeValue value)
            {
                bound[index] = value;
                return null;
            }
        }

        return (bound, null);
    }

    // MS-VBAL §5.6.7: a call's value, an object, passed to a parameter declared Object, Variant, or as a class or an interface the object is of (TypeOf);
    // any other is 13. Nothing is passed to any of them.
    private static IVBRaisableError? Passed(
        IRuntimeSession session, VBObjectValue held, VBParameterSymbol parameter, string call, out IRuntimeValue passed)
    {
        passed = parameter.ResolvedType is VBVariantType ? new VBVariantValue(held).RuntimeValue : held.RuntimeValue;
        var fits = parameter.ResolvedType switch
        {
            VBVariantType or VBObjectType => true,
            VBClassType { Symbol: { } classModule } => held.IsNothing() || RuntimeExpressionEvaluator.IsInstanceOf(session, held.Value, classModule) == true,
            _ => false,
        };

        return fits ? null : Refused(VBRuntimeErrorId.TypeMismatch, Verbose(Resources.Host_CallValueNotParameterType_Verbose, call, parameter.Name));
    }

    // the run's value, passed as a call's value is when it is an object, and otherwise only to a Variant: any other parameter is 13.
    private static IVBRaisableError? PassedResult(IRuntimeSession session, VBTypedValue result, VBParameterSymbol parameter, out IRuntimeValue passed)
    {
        if (ObjectOf(result) is { } held)
        {
            return Passed(session, held, parameter, parameter.Name, out passed);
        }

        passed = (result as VBVariantValue ?? new VBVariantValue(result)).RuntimeValue;
        return parameter.ResolvedType is VBVariantType
            ? null
            : Refused(VBRuntimeErrorId.TypeMismatch, Verbose(Resources.Host_ResultNotVariant_Verbose, parameter.Name));
    }

    // the first parameter of every member of a class, which no argument names.
    private static bool IsMe(VBParameterSymbol parameter) => parameter.Name == Tokens.Me && parameter.ParameterKind == ParameterKind.ImplicitByRef;

    private static VBRuntimeErrorInfo Refused(VBRuntimeErrorId id, string verbose) => VBRuntimeErrorInfo.For(id, default, verbose);

    private static string Verbose(string format, params object[] arguments) => string.Format(CultureInfo.CurrentCulture, format, arguments);
}
