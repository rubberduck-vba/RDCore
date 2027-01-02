using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace RDCore.Runtime.Compiled;

/// <summary>
/// Compiles the procedures of a program image to IL: each the first time it is called, or after its first calls when it has no loop
/// (<see cref="FirstCalls"/>), into a collectible assembly, which goes once nothing runs or keeps a procedure of it.
/// </summary>
/// <remarks>
/// A body is compiled for the scopes the session binds its names in: a module defined again binds them anew, and the body is compiled again on its next
/// call; the next run lets go of what was compiled for the scopes there were before (<see cref="LetGoOfOlderCode"/>). A procedure that is not compiled
/// (<see cref="ProcedureAnalysis"/> says why) runs in the interpreter, and so does one whose compiled code the runtime refuses to run, and every one where
/// values are held boxed (<see cref="IneligibilityKind.BoxedEvaluation"/>).
/// <para>
/// A compiler given a <see cref="PersistTarget"/> writes the procedures into the assembly a build saves instead, where nothing is run; one given the procedures
/// of an assembly a build saved (<see cref="Use"/>) runs a procedure that was compiled into it as it was, when it is the same procedure, and compiles the
/// others as their first call does.
/// </para>
/// </remarks>
/// <param name="persist">The assembly the procedures are written into, for a build; <see langword="null"/> for a compiler whose procedures are run.</param>
internal sealed class ProcedureCompiler(PersistTarget? persist = null)
{
    private readonly object _compiling = new();

    // what the next procedure is written into: none until one is compiled, and again once older code was let go of (LetGoOfOlderCode).
    private ModuleBuilder? _module;
    private ModuleBuilder Module => _module ??= persist?.Module ?? NewModule();

    private static ModuleBuilder NewModule()
    {
        var name = new AssemblyName($"RDCore.Compiled.{Guid.NewGuid():N}");
        return AssemblyBuilder.DefineDynamicAssembly(name, AssemblyBuilderAccess.RunAndCollect).DefineDynamicModule(name.Name!);
    }

    private PrebuiltProcedures? _prebuilt;
    private int _bound;

    /// <summary>
    /// Runs the procedures compiled into an assembly a build saved, each where it is the procedure that was compiled: what a built program's session runs.
    /// </summary>
    public void Use(PrebuiltProcedures prebuilt) => _prebuilt = prebuilt;

    /// <summary>
    /// How many procedures run the code a build compiled them to (<see cref="Use"/>), rather than code compiled at their first call.
    /// </summary>
    public int Bound => Volatile.Read(ref _bound);

    private readonly ConditionalWeakTable<InstructionList, Entry> _bodies = [];
    private readonly ConcurrentDictionary<SemanticId, (VBTypeMemberSymbol Procedure, Entry Entry)> _results = [];

    // the scopes procedures were first compiled for since older code was last let go of, and whether any was compiled since for others, or again.
    private ScopeTree? _scopes;
    private bool _hasOlderCode;
    private int _types;
    private long _elapsedTicks;

    // what a procedure was compiled to, for the scopes and the mode of the session it was compiled in: address mode compiles a body otherwise
    // (ProcedureAnalysis.Addresses.cs).
    private sealed record class Entry(ScopeTree Scopes, bool GivesAddresses, CompilationResult Result)
    {
        public bool IsOf(ScopeTree scopes, bool givesAddresses) => ReferenceEquals(Scopes, scopes) && GivesAddresses == givesAddresses;
    }

    // what every procedure is where values are held boxed, which is so for the whole process.
    private static readonly CompilationResult Boxed = new(null, [new Ineligibility(IneligibilityKind.BoxedEvaluation, "RDCORE_UNBOXED=0")], TimeSpan.Zero);

    /// <summary>How long compiling the procedures took, all told.</summary>
    public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref _elapsedTicks));

    /// <summary>
    /// Each procedure that was compiled, or found not to be, by its identity: the last time it was. One compiled for older scopes is there until the next run
    /// starts (<see cref="LetGoOfOlderCode"/>).
    /// </summary>
    public IEnumerable<(VBTypeMemberSymbol Procedure, CompilationResult Result)> Results => _results.Values.Select(each => (each.Procedure, each.Entry.Result));

    /// <summary>
    /// Lets go of what was compiled for other scopes than the session has now, and has what is compiled next written into an assembly of its own, when older
    /// code was left in the last one: an assembly is freed as a whole. Called as a run starts, when nothing of the last one runs.
    /// </summary>
    /// <remarks>
    /// Code that still runs, or that something still holds, keeps its assembly until it is done. A procedure compiled for the scopes the session has stays as it
    /// was compiled. One that is let go of had its first calls (<see cref="FirstCalls"/>): its next call compiles it.
    /// </remarks>
    /// <param name="session">The session the run is of.</param>
    public void LetGoOfOlderCode(IRuntimeSession session)
    {
        lock (_compiling)
        {
            if (_scopes is null)
            {
                return;
            }

            var scopes = session.Symbols.Scopes;
            if (!_hasOlderCode && ReferenceEquals(_scopes, scopes))
            {
                return;
            }

            foreach (var (list, _) in _bodies.Where(body => !ReferenceEquals(body.Value.Scopes, scopes)).ToList())
            {
                _callsLeft.AddOrUpdate(list, new StrongBox<int>(0));
                _ = _bodies.Remove(list);
            }

            foreach (var (procedure, _) in _results.Where(result => !ReferenceEquals(result.Value.Entry.Scopes, scopes)).ToList())
            {
                _ = _results.TryRemove(procedure, out _);
            }

            (_module, _scopes, _hasOlderCode) = (null, scopes, false);
        }
    }

    /// <summary>
    /// How many calls of a procedure that has no loop the interpreter runs before the procedure is compiled: most procedures of a program are called a few
    /// times, and compiling one takes as long as hundreds of its calls save (about 500, measured with procedures of a few statements). This many cost one
    /// that is called for long about a twentieth of its compilation.
    /// </summary>
    public const int FirstCalls = 30;

    // how many calls of a body are still the interpreter's (FirstCalls), from the first time it is asked for: none of one that has a loop.
    private readonly ConditionalWeakTable<InstructionList, StrongBox<int>> _callsLeft = [];

    /// <summary>
    /// What <paramref name="procedure"/> was compiled to, as <see cref="Compile"/> says, once its first calls were made; <see langword="null"/> for one of
    /// them, which the interpreter runs.
    /// </summary>
    /// <param name="session">The session the procedure is called in.</param>
    /// <param name="evaluator">What binds the expressions of the body, and folds its constants.</param>
    /// <param name="procedure">The procedure.</param>
    /// <param name="list">Its body.</param>
    /// <param name="isCall">Whether the procedure is being called, which counts as one of its calls; it is only asked about otherwise.</param>
    public CompilationResult? AfterFirstCalls(IRuntimeSession session, RuntimeExpressionEvaluator evaluator, VBTypeMemberSymbol procedure, InstructionList list, bool isCall)
    {
        // a body compiled before is asked for at each call: nothing is counted for it any more.
        if (!_bodies.TryGetValue(list, out _))
        {
            var left = _callsLeft.GetValue(list, static body => new(HasLoop(body) ? 0 : CompiledExecution.FirstCalls));
            if ((isCall ? Interlocked.Decrement(ref left.Value) + 1 : Volatile.Read(ref left.Value)) > 0)
            {
                return null;
            }
        }

        return Compile(session, evaluator, procedure, list);
    }

    // whether the next call of the body is not one the interpreter runs as one of its first: it was compiled before, or they were all made. One that has a
    // loop and was never called has not had them.
    private bool HadFirstCalls(InstructionList list)
        => _bodies.TryGetValue(list, out _) || _callsLeft.TryGetValue(list, out var left) && Volatile.Read(ref left.Value) <= 0;

    // whether an instruction of the body may run more than once in a call: one goes back, to itself or to one before it.
    private static bool HasLoop(InstructionList list)
        => list.Items.Any(static instruction => instruction.Target <= instruction.Offset || instruction.Else <= instruction.Offset
            || !instruction.Targets.IsDefaultOrEmpty && instruction.Targets.Any(target => target <= instruction.Offset));

    /// <summary>
    /// The compiled body of <paramref name="procedure"/>, whose body is <paramref name="list"/>, compiled now when it was not for the session's scopes and its
    /// mode (<see cref="ProcedureAnalysis.GivesAddresses"/>).
    /// </summary>
    /// <param name="session">The session the procedure is called in.</param>
    /// <param name="evaluator">What binds the expressions of the body, and folds its constants.</param>
    /// <param name="procedure">The procedure.</param>
    /// <param name="list">Its body.</param>
    public CompilationResult Compile(IRuntimeSession session, RuntimeExpressionEvaluator evaluator, VBTypeMemberSymbol procedure, InstructionList list)
    {
        var scopes = session.Symbols.Scopes;
        var givesAddresses = ProcedureAnalysis.GivesAddresses(session);
        if (_bodies.TryGetValue(list, out var known) && known.IsOf(scopes, givesAddresses))
        {
            return known.Result;
        }

        CompilationResult result;
        Exception? failure = null;
        lock (_compiling)
        {
            if (_bodies.TryGetValue(list, out known) && known.IsOf(scopes, givesAddresses))
            {
                return known.Result;
            }

            // compiled code works on payloads: where the process holds its values boxed, no procedure is compiled, and each says why, once for its body.
            (result, failure) = UnboxedEvaluation.IsEnabled ? Make(session, evaluator, procedure, list) : (Boxed, null);
            var entry = new Entry(scopes, givesAddresses, result);
            _hasOlderCode |= _results.ContainsKey(procedure.SemanticId) || !ReferenceEquals(_scopes ??= scopes, scopes);
            _bodies.AddOrUpdate(list, entry);
            _results[procedure.SemanticId] = (procedure, entry);
        }

        if (failure is not null)
        {
            Report(procedure, failure);
        }

        return Told(procedure, result);
    }

    // the procedure compiled, or found not to be: what is made of it, and the compiler's failure if it failed.
    private (CompilationResult Result, Exception? Failure) Make(IRuntimeSession session, RuntimeExpressionEvaluator evaluator, VBTypeMemberSymbol procedure, InstructionList list)
    {
        // a build writes into the assembly it saves what compiles where it runs: a procedure the compiler fails on, or whose code the runtime refuses, would
        // leave a type the assembly cannot be saved with, and runs in the interpreter, as in any session.
        if (persist?.Validate(session, evaluator, procedure, list) is { Body: null } refused)
        {
            return (refused, null);
        }

        var stopwatch = Stopwatch.StartNew();
        CompiledBody? body;
        IReadOnlyList<Ineligibility> reasons;
        IReadOnlyList<Ineligibility> stepped = [];
        IReadOnlyList<Ineligibility> supportCalls = [];
        Exception? failure = null;
        _ = _inProgress.Add(procedure.SemanticId);
        try
        {
            var analysis = ProcedureAnalysis.Of(session, evaluator, procedure, list, callee => CopyIsEnough(session, evaluator, callee));
            body = analysis.Reasons.Count == 0 ? Bind(session, evaluator, analysis, procedure, list) ?? Emit(session, evaluator, analysis, procedure, list) : null;
            reasons = analysis.Reasons;
            stepped = body is null ? [] : analysis.Stepped;
            supportCalls = body is null ? [] : analysis.SupportCalls;
        }
        catch (Exception exception)
        {
            // a failure to compile a procedure is the compiler's defect, never the program's - a cancellation too, as compiling is told of none: the
            // procedure runs in the interpreter, as one that is not compiled does, and the failure is reported.
            body = null;
            reasons = [new Ineligibility(IneligibilityKind.Refused, $"{exception.GetType().Name}: {exception.Message}")];
            failure = exception;
        }
        finally
        {
            _ = _inProgress.Remove(procedure.SemanticId);
        }

        stopwatch.Stop();
        _ = Interlocked.Add(ref _elapsedTicks, stopwatch.Elapsed.Ticks);
        return (new CompilationResult(body, reasons, stopwatch.Elapsed) { Stepped = stepped, SupportCalls = supportCalls }, failure);
    }

    // whether callee is compiled, for its caller before it, and cannot tell an element given to it by reference from a copy of it (ProcedureAnalysis.CopyIsEnough):
    // one that is being compiled - a procedure that calls the one that calls it - is not.
    private bool CopyIsEnough(IRuntimeSession session, RuntimeExpressionEvaluator evaluator, VBTypeMemberSymbol callee)
        => !_inProgress.Contains(callee.SemanticId) && evaluator.ScalarInvokerOf(callee) is { } invoker && invoker.BodyOf(callee) is { } list
            && Compile(session, evaluator, callee, list).Body is { CopyIsEnough: true };

    // the result made, told to the Compiled handlers: as a failure is told, what is told of a result cannot fail the call.
    private CompilationResult Told(VBTypeMemberSymbol procedure, CompilationResult result)
    {
        try
        {
            Compiled?.Invoke(procedure, result);
        }
        catch (Exception)
        {
        }

        return result;
    }

    /// <summary>
    /// Raised when a procedure was compiled, or found not to be, for the session's scopes: once for each time its <see cref="CompilationResult"/> is made, on
    /// the thread of the call that made it, before the call goes on.
    /// </summary>
    public event Action<VBTypeMemberSymbol, CompilationResult>? Compiled;

    // what is told of a failure is told once it is the procedure's result, and what is told of it cannot fail the call.
    private void Report(VBTypeMemberSymbol procedure, Exception failure)
    {
        try
        {
            Refused?.Invoke(procedure, failure);
        }
        catch (Exception)
        {
            // a handler that fails has no one to tell: the procedure runs in the interpreter all the same.
        }
    }

    /// <summary>
    /// Raised when a procedure could not be compiled because the compiler failed - its analysis, its IL, its type, or the runtime's compilation of the IL:
    /// the procedure runs in the interpreter, and its reason is <see cref="IneligibilityKind.Refused"/>. Whoever hosts the session logs it.
    /// </summary>
    public event Action<VBTypeMemberSymbol, Exception>? Refused;

    // the procedures being compiled, by identity: a callee that is one of them - a procedure that calls the one that calls it - is not compiled for its caller
    // before it, and is called through the invoker (DirectCall).
    private readonly HashSet<SemanticId> _inProgress = [];

    // a type of its own for each procedure, created as soon as its methods are written: what is created is what can be called. Two methods: the typed entry
    // (Body), which a compiled caller calls with the arguments as it holds them and which returns a scalar result as one long (ReturnedDirectly), and Run, which reads them from the frame's cells, as an interpreted caller
    // gives them, and calls it. The argument of a parameter passed by reference is a cell, which the IL holds as an object it only hands back to
    // CompiledActivation.
    private CompiledBody Emit(IRuntimeSession session, RuntimeExpressionEvaluator evaluator, ProcedureAnalysis analysis, VBTypeMemberSymbol procedure, InstructionList list)
    {
        // what only a build does, done before the type is defined: a type of the assembly a build saves that is never created fails the save of all of them.
        var lines = persist?.LinesOf(list);
        var type = Module.DefineType($"P{++_types}.{procedure.Name}", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract);
        var entry = type.DefineMethod("Body", MethodAttributes.Public | MethodAttributes.Static, typeof(long), ParametersOf(analysis));
        var method = type.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(RuntimeExecutionOutcome), [typeof(CompiledActivation)]);

        var directs = analysis.Callees.Select(callee => Link(session, evaluator, procedure, entry, list, callee, analysis.NeedsFrame, mayBeLate: persist is null)).ToArray();
        var bare = BareOf(analysis, procedure, list, entry, directs);
        if (persist is not null && bare is not null)
        {
            _ = Decide(bare);
        }

        ProcedureEmitter.Emit(analysis, method, entry, directs, lines);

        // a type of the assembly a build saves is created to be saved, and runs only once it is loaded: its typed entry is what its compiled callers call.
        if (persist is not null)
        {
            if (bare is { Exists: true })
            {
                EmitBare(bare, type);
            }

            _ = type.CreateType();
            persist.Add(new PersistedProcedure(type.FullName!, procedure.SemanticId.ToString(), FingerprintOf(persist.FingerprintOf(procedure.SemanticId), analysis, session.Environment.Is64Bit),
                [.. directs.Select(direct => direct?.Entry?.DeclaringType!.FullName ?? string.Empty)]));
            return Finish(NotRun, entry, entry, analysis, procedure, directs, bare);
        }

        var created = type.CreateType();
        var run = created.GetMethod("Run") ?? throw new MissingMethodException(type.Name, "Run");
        var body = created.GetMethod("Body") ?? throw new MissingMethodException(type.Name, "Body");
        return Finish(Prepared(run, body), body, entry, analysis, procedure, directs, bare);
    }

    // the second form of a small procedure, called with no activation (BareCallees), neither decided nor written yet, which it is when a call is made of it
    // (Prepares) or a build writes it; none for a procedure that can have none, nor in a run that hands each activation over at random, which is there to run
    // the calls that make one.
    private static BareForm? BareOf(ProcedureAnalysis analysis, VBTypeMemberSymbol procedure, InstructionList list, MethodInfo entry, DirectCall?[] directs)
    {
        if (CompiledExecution.HandsOverAtRandom || !BareCallees.MayBeBare(analysis))
        {
            return null;
        }

        // the form calls no procedure compiled after it (DirectCall.IsLate), which may call it in turn: what a form reaches is written before it.
        var form = new BareForm(procedure, list) { Source = (analysis, [.. directs.Select(direct => direct is { IsLate: true } ? null : direct)]) };
        GiveToItself(form, directs, entry);
        return form;
    }

    // a call the procedure makes of itself is of the form just made.
    private static void GiveToItself(BareForm form, DirectCall?[] directs, MethodInfo entry)
    {
        foreach (var direct in directs)
        {
            if (direct is not null && ReferenceEquals(direct.Entry, entry))
            {
                direct.Bare = form;
            }
        }
    }

    // whether the procedure has the form, once that is decided of every procedure it calls.
    private static bool Decide(BareForm form)
    {
        if (form.Exists is { } decided)
        {
            return decided;
        }

        var (analysis, directs) = form.Source!.Value;
        foreach (var direct in directs)
        {
            if (direct?.Bare is { } callee && callee != form)
            {
                _ = Decide(callee);
            }
        }

        (form.Exists, form.Writes) = (true, BareCallees.Writes(analysis, directs));
        if (BareCallees.ReachedBy(form, directs) is { } reached && BareCallees.IsBare(analysis, directs))
        {
            form.Reached = reached;
            return true;
        }

        (form.Exists, form.Source) = (false, null);
        return false;
    }

    private static Type[] TakenByBare(ProcedureAnalysis analysis)
        => [typeof(CompiledActivation), typeof(int), .. analysis.MeSlot is null ? Type.EmptyTypes : [typeof(object[])], .. ParametersOf(analysis).Skip(1), typeof(long).MakeByRefType()];

    // the form's method written into type, which is to be created; the forms it calls are written already, itself apart.
    private static void EmitBare(BareForm form, TypeBuilder type)
    {
        var (analysis, directs) = form.Source!.Value;
        var method = type.DefineMethod("Bare", MethodAttributes.Public | MethodAttributes.Static, typeof(bool), TakenByBare(analysis));
        form.Method = method;
        ProcedureEmitter.EmitBare(analysis, directs, method);
        form.Source = null;
    }

    // the form, which the procedure has, ready to be called: written, in a type of its own, unless a build wrote it, and compiled by the runtime, after every
    // form it reaches.
    private void Ready(BareForm form)
    {
        if (form.Entry != 0)
        {
            return;
        }

        foreach (var reached in form.Reached.Where(reached => reached != form))
        {
            Ready(reached);
        }

        if (form.Source is not null)
        {
            var type = Module.DefineType($"P{++_types}.{form.Procedure.Name}", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract);
            EmitBare(form, type);
            form.Method = type.CreateType().GetMethod("Bare") ?? throw new MissingMethodException(type.Name, "Bare");
        }

        RuntimeHelpers.PrepareMethod(form.Method!.MethodHandle);
        form.Entry = form.Method.MethodHandle.GetFunctionPointer();
    }

    // the second form of a procedure a build compiled, if its type has one: its calls are of the forms of the types its links name, which are bound already.
    private static BareForm? BindBare(PrebuiltProcedure built, ProcedureAnalysis analysis, VBTypeMemberSymbol procedure, InstructionList list, MethodInfo entry,
        DirectCall?[] directs)
    {
        if (built.Type.GetMethod("Bare") is not { } method)
        {
            return null;
        }

        var form = new BareForm(procedure, list) { Method = method, Exists = true };
        GiveToItself(form, directs, entry);
        form.Writes = BareCallees.Writes(analysis, directs);
        form.Reached = BareCallees.ReachedBy(form, directs) ?? throw new InvalidOperationException($"{procedure.Name} calls more than it did when it was built");
        return form;
    }

    /// <summary>
    /// Whether <paramref name="form"/> can be called: whether its procedure has one is decided now, before its first call, and it is written and compiled,
    /// rather than with its procedure, as most are never called. One the compiler or the runtime fails on is reported as a procedure is
    /// (<see cref="Refused"/>), and its calls are made as any other.
    /// </summary>
    /// <param name="form">The form.</param>
    public bool Prepares(BareForm form)
    {
        Exception failure;
        lock (_compiling)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                if (!Decide(form))
                {
                    return false;
                }

                Ready(form);
                return true;
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                _ = Interlocked.Add(ref _elapsedTicks, stopwatch.Elapsed.Ticks);
            }
        }

        Report(form.Procedure, failure);
        return false;
    }

    // the type a build compiled the procedure to, when it is this procedure still and the procedures it calls directly are the ones it called: run as it was
    // compiled. The calls its code makes are those it was compiled with, so a callee it called through the invoker is called that way still; one it called
    // directly must be bound too, or the procedure is compiled again as at its first call.
    private CompiledBody? Bind(IRuntimeSession session, RuntimeExpressionEvaluator evaluator, ProcedureAnalysis analysis, VBTypeMemberSymbol procedure, InstructionList list)
    {
        if (_prebuilt?.Find(procedure) is not { } built || built.Links.Count != analysis.Callees.Count
            || _prebuilt.FingerprintOf(procedure.SemanticId) is not { } bodyFingerprint || FingerprintOf(bodyFingerprint, analysis, session.Environment.Is64Bit) != built.Fingerprint
            || built.Type.GetMethod("Run") is not { } run || built.Type.GetMethod("Body") is not { } body
            || !body.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(ParametersOf(analysis)))
        {
            return null;
        }

        var directs = new DirectCall?[analysis.Callees.Count];
        for (var callee = 0; callee < directs.Length; callee++)
        {
            if (built.Links[callee].Length == 0)
            {
                continue;
            }

            if (Link(session, evaluator, procedure, body, list, analysis.Callees[callee], analysis.NeedsFrame, mayBeLate: false) is not { Entry: { } linked } direct
                || linked.Module != built.Type.Module || linked.DeclaringType?.FullName != built.Links[callee])
            {
                return null;
            }

            directs[callee] = direct;
        }

        var bound = Finish(Prepared(run, body), body, body, analysis, procedure, directs, BindBare(built, analysis, procedure, list, body, directs));
        _ = Interlocked.Increment(ref _bound);
        return bound;
    }

    // what the code of a procedure is compiled from: its body (ProgramImage.ProcedureFingerprints), and what the analysis made of it for the session's scopes
    // (the kinds of its slots and its result, the Strings it holds in an appender, its steps, its frame, the procedures it calls), which a library that
    // resolves otherwise, a #If whose branch differs, or address mode, changes when the body does not. The size of a pointer in the session's environment is
    // part of it too, since a LongPtr is an integer of that size (MS-VBAL §2.2): code built for one environment never runs in the other, whatever else the
    // analysis made of it.
    private static string FingerprintOf(string body, ProcedureAnalysis analysis, bool is64Bit)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Append(object? text) => hash.AppendData(Encoding.UTF8.GetBytes($"{text}\n"));

        Append(body);
        Append(is64Bit ? "pointer:64" : "pointer:32");
        Append($"{analysis.ResultKind}|{analysis.ResultIsVariant}|{analysis.ResultIsText}|{analysis.ResultIsObject}|{analysis.Length}|{analysis.HandlesErrors}|{analysis.NeedsFrame}|{analysis.MeSlot}|{analysis.EntersWithoutFrame}");
        Append(string.Join(',', analysis.Parameters.Select(parameter => $"{parameter.Slot}:{parameter.Kind}:{parameter.ByReference}")));
        Append(string.Join(',', analysis.CellSlots));
        Append(string.Join(',', analysis.AppendedTextSlots));
        Append(string.Join(',', analysis.SlotSymbols.OrderBy(slot => slot.Key).Select(slot => $"{slot.Key}:{slot.Value.SemanticId}")));
        Append(string.Join(',', analysis.Loops.Select(loop => $"{loop.Opener}:{loop.Kind}")));
        Append(string.Join(',', analysis.Selects.Select(select => $"{select.Opener}:{select.End}:{select.Kind}:{select.IsText}")));
        foreach (var step in analysis.Steps)
        {
            var described = new StringBuilder();
            Describe(described, step);
            Append(described);
        }

        foreach (var callee in analysis.Callees)
        {
            Append($"{callee.Procedure.SemanticId}|{string.Join(',', callee.Parameters)}|{callee.Result}|{callee.CallsOwnMember}"
                + $"|{callee.DefaultOf is not null}|{string.Join(',', callee.TextSlots)}");
        }

        foreach (var library in analysis.Libraries)
        {
            Append($"{library.Function.SemanticId}|{library.Parameters.Length}");
        }

        foreach (var native in analysis.Natives)
        {
            Append($"{native.Procedure.SemanticId}|{native.Returns}|{native.Result}|{string.Join(',', native.Takes)}");
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // a step as what it is made of, each list in it by its items, which a record's own text names by the list's type alone: a constant folded into an
    // argument is part of it. What is not of the compiled model is as its own text gives it.
    private static void Describe(StringBuilder text, object? value)
    {
        switch (value)
        {
            case null or string:
                text.Append(value).Append(';');
                return;

            case IEnumerable items:
                text.Append('[');
                foreach (var item in items)
                {
                    Describe(text, item);
                }

                text.Append(']');
                return;
        }

        var type = value.GetType();
        if (type.IsEnum || type.Namespace != typeof(CompiledStep).Namespace)
        {
            text.Append(value).Append(';');
            return;
        }

        text.Append(type.Name).Append('{');
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => property.GetIndexParameters().Length == 0))
        {
            text.Append(property.Name).Append('=');
            Describe(text, property.GetValue(value));
        }

        text.Append('}');
    }

    // the typed entry's parameters: the compiled activation, then each parameter as compiled code holds it.
    private static Type[] ParametersOf(ProcedureAnalysis analysis)
        => [typeof(CompiledActivation), .. analysis.Parameters.Select(parameter => parameter.ByReference ? typeof(object) : ProcedureEmitter.ClrTypeOf(parameter.Kind))];

    // the IL of both methods compiled now, rather than at the first call, so that code the runtime refuses is refused here.
    private static Func<CompiledActivation, RuntimeExecutionOutcome> Prepared(MethodInfo run, MethodInfo body)
    {
        RuntimeHelpers.PrepareMethod(run.MethodHandle);
        RuntimeHelpers.PrepareMethod(body.MethodHandle);
        return run.CreateDelegate<Func<CompiledActivation, RuntimeExecutionOutcome>>();
    }

    // what a body a build saves is until it is loaded: nothing runs it.
    private static RuntimeExecutionOutcome NotRun(CompiledActivation activation)
        => throw new InvalidOperationException("a procedure compiled into the assembly a build saves runs once the assembly is loaded");

    private static CompiledBody Finish(Func<CompiledActivation, RuntimeExecutionOutcome> run, MethodInfo body, MethodInfo self, ProcedureAnalysis analysis,
        VBTypeMemberSymbol procedure, DirectCall?[] directs, BareForm? bare)
    {
        var compiled = new CompiledBody(run, analysis.ResultKind, analysis.Loops, procedure.Name, [.. analysis.Callees], directs, analysis.SlotSymbols)
        {
            Entry = body, CellSlots = analysis.CellSlots, Fields = analysis.Fields, NeedsFrame = analysis.NeedsFrame, Selects = analysis.Selects,
            Classes = analysis.Classes, News = analysis.News, EntersWithoutFrame = analysis.EntersWithoutFrame, MeSlot = analysis.MeSlot ?? -1, MemberFields = analysis.MemberFields,
            Libraries = analysis.Libraries, ArithmeticSites = analysis.ArithmeticSites, TextSlots = [.. analysis.TextSlots],
            ObjectSlots = [.. analysis.HeldObjectSlots], AliasSlots = [.. analysis.AliasSlots], ResultIsObject = analysis.ResultIsObject,
            CopyIsEnough = analysis.CopyIsEnough, ResultIsText = analysis.ResultIsText, ResultIsVariant = analysis.ResultIsVariant, Natives = analysis.Natives,
            InterpretedLoops = analysis.InterpretedLoops, Bare = bare,
        };

        // a call the body makes of itself is of the body just made.
        foreach (var direct in directs)
        {
            if (direct is not null && ReferenceEquals(direct.Entry, self))
            {
                direct.Body = compiled;
            }
        }

        return compiled;
    }

    // how the body calls callee: directly through its typed entry when the callee is compiled - for the same scopes, before its caller - or is the body
    // itself; through the invoker when it is not compiled, is not run by the invoker the body's own calls are, or is being compiled already (a procedure that
    // calls the one that calls it).
    // A callee whose first calls are still to be made (HadFirstCalls) is not compiled for its caller when it mayBeLate (DirectCall.IsLate): the calls made of
    // it compile it, and are direct from then on. So are those of one that is being compiled.
    // A callee whose frame holds what compiled code does not (ProcedureAnalysis.NeedsFrame) is called through the invoker, which makes it its frame; so is
    // one given anything but scalars, Strings of variable length, objects, and the cells of record and array variables, which its activation is given
    // (CompiledCallee.GivesWhatTheEntryTakes).
    private DirectCall? Link(IRuntimeSession session, RuntimeExpressionEvaluator evaluator, VBTypeMemberSymbol caller, MethodInfo entry, InstructionList list,
        CompiledCallee callee, bool callerNeedsFrame, bool mayBeLate)
    {
        // a member of an object, Me's own and a default member included, is the object's class's to say: its entry is found as the call is made
        // (CompiledActivation.EnterMemberDirectly), or it is called through its binding (CompiledActivation.CallMember).
        if (!callee.IsOfAModule || !callee.GivesWhatTheEntryTakes || evaluator.ScalarInvokerOf(callee.Procedure) is not { } invoker)
        {
            return null;
        }

        if (callee.Procedure.SemanticId == caller.SemanticId)
        {
            return callerNeedsFrame ? null : new DirectCall(entry, callee.Procedure, list);
        }

        if (invoker.BodyOf(callee.Procedure) is not { } calleeList)
        {
            return null;
        }

        var isInProgress = _inProgress.Contains(callee.Procedure.SemanticId);
        if (mayBeLate && CompiledExecution.FirstCalls > 0 && (isInProgress || !HadFirstCalls(calleeList)))
        {
            return new DirectCall(null, callee.Procedure, calleeList) { MayTurnBare = calleeList.Items.Length <= BareCallees.MostNodes && !HasLoop(calleeList) };
        }

        if (isInProgress || Compile(session, evaluator, callee.Procedure, calleeList).Body is not { Entry: { } calleeEntry, NeedsFrame: false } calleeBody)
        {
            return null;
        }

        return new DirectCall(calleeEntry, callee.Procedure, calleeList) { Body = calleeBody, Bare = calleeBody.Bare };
    }
}

/// <summary>
/// What runs the procedures of a session when it is asked to run compiled code, whatever its environment says: the test suite runs every procedure
/// compiled this way, to compare each run with the interpreter's, and holds the procedures it expects to be compiled to it.
/// </summary>
internal static class CompiledExecution
{
    /// <summary>
    /// The engine every session runs its procedures with; <see langword="null"/> for the one its environment says. The test assembly sets it from the
    /// <c>RDCORE_ENGINE</c> environment variable; nothing else does.
    /// </summary>
    public static VBExecutionEngine? Engine
    {
        get => _engine;
        set
        {
            _engine = value;
            EngineChanged();
        }
    }

    private static VBExecutionEngine? _engine;

    private static readonly AsyncLocal<VBExecutionEngine?> _scoped = new();

    // how many times the engine was changed, for every session or in a scope (Running), in any asynchronous flow.
    private static int _engineChanges;

    private static void EngineChanged() => Interlocked.Increment(ref _engineChanges);

    /// <summary>
    /// A number that is the same for as long as no engine was changed (<see cref="Engine"/>, <see cref="Running"/>), whichever flow changed it. Compiled code
    /// that found its engine to be the compiled one compares this number at each call instead of asking again.
    /// </summary>
    public static int EngineEpoch => Volatile.Read(ref _engineChanges);

    /// <summary>
    /// The engine a session whose environment says <paramref name="configured"/> runs its procedures with: the one a scope says (<see cref="Running"/>), then
    /// the one every session is told (<see cref="Engine"/>), then its own.
    /// </summary>
    public static VBExecutionEngine EngineFor(VBExecutionEngine configured) => _scoped.Value ?? Engine ?? configured;

    private static readonly AsyncLocal<int> _firstCalls = new();

    /// <summary>
    /// How many calls of a procedure with no loop the interpreter runs before it is compiled: as many as the scope says (<see cref="Running"/>), none when
    /// every session is told its engine (<see cref="Engine"/>), and <see cref="ProcedureCompiler.FirstCalls"/> in any other session.
    /// </summary>
    public static int FirstCalls => _scoped.Value is not null ? _firstCalls.Value : Engine is not null ? 0 : ProcedureCompiler.FirstCalls;

    /// <summary>Runs what follows, in this asynchronous flow, with <paramref name="engine"/>, until the scope is disposed of: a test that compares the two.</summary>
    /// <param name="engine">The engine.</param>
    /// <param name="firstCalls">
    /// How many calls of a procedure with no loop the interpreter runs before it is compiled (<see cref="FirstCalls"/>); none when omitted, so that a test
    /// that asks for compiled code runs it from the first call.
    /// </param>
    public static IDisposable Running(VBExecutionEngine engine, int firstCalls = 0)
    {
        var (previous, previousCalls) = (_scoped.Value, _firstCalls.Value);
        (_scoped.Value, _firstCalls.Value) = (engine, firstCalls);
        EngineChanged();
        return new Scope(() =>
        {
            (_scoped.Value, _firstCalls.Value) = (previous, previousCalls);
            EngineChanged();
        });
    }

    /// <summary>
    /// Whether every compiled activation is handed to the interpreter at a safepoint chosen at random - any instruction boundary, a different one for each
    /// activation - whether or not anything asks for it: what the suite runs under to show that what a walk-back writes into the frame is all the
    /// interpreter needs, wherever it happens. The test assembly sets it from the <c>RDCORE_WALKBACK=random</c> environment variable; nothing else does.
    /// </summary>
    public static bool WalksBackAtRandom { get; set; }

    /// <summary>
    /// Whether each compiled activation fails one access of its frame chosen at random - a variable read back after the interpreter ran an instruction, or
    /// written into the frame before it does - as compiled code fails one when the frame holds a variable where it cannot read or write it: the read hands
    /// the rest of the activation to the interpreter, and the write, made all the same, has the interpreter run the activation from the instruction instead
    /// of that instruction alone. The first read-back after a call the program waited in fails too, whatever the seed
    /// (<see cref="CompiledActivation.ReadsBackAfterCall"/>). The frame holds what it always does, so a program runs the same; what the suite runs under to
    /// show that each of those hand-overs leaves the interpreter what it needs. The test assembly sets it from <c>RDCORE_RELOADS=fail-at-random</c>; nothing
    /// else does.
    /// </summary>
    public static bool FailsReloadsAtRandom { get; set; }

    /// <summary>
    /// Whether a compiled activation may be handed to the interpreter where nothing asks for it (<see cref="WalksBackAtRandom"/>,
    /// <see cref="FailsReloadsAtRandom"/>): how many times compiled code recovers or walks back is then not the program's.
    /// </summary>
    public static bool HandsOverAtRandom => WalksBackAtRandom || FailsReloadsAtRandom;

    /// <summary>
    /// What the random walk-back's safepoints, and the random failed accesses, are chosen with (<see cref="CompiledBody.NextRandomSafepoint"/>,
    /// <see cref="CompiledBody.NextRandomFailedAccess"/>): a run that fails is replayed with the same seed. The test assembly sets it from
    /// <c>RDCORE_WALKBACK_SEED</c>, and to 1 when that is not set.
    /// </summary>
    public static int WalkBackSeed { get; set; } = 1;

    private static readonly AsyncLocal<bool> _strict = new();

    /// <summary>
    /// Whether a procedure that is not compiled fails its call, rather than running in the interpreter: what a test that expects its procedures to be compiled
    /// runs them under, so that what stops one compiling cannot go unnoticed.
    /// </summary>
    public static bool IsStrict => _strict.Value;

    /// <summary>Runs what follows, in this asynchronous flow, strictly (<see cref="IsStrict"/>), until the scope is disposed of.</summary>
    public static IDisposable Strictly()
    {
        var previous = _strict.Value;
        _strict.Value = true;
        return new Scope(() => _strict.Value = previous);
    }

    private sealed class Scope(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
