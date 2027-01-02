using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.Execution.External.Application;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.Runtime.Execution.External.Fonts;
using RDCore.External;
using RDCore.External.Client;
using RDCore.Runtime.Execution.External.Forms;
using RDCore.Runtime.Execution.External.Native;
using RDCore.Runtime.Execution.External.Pictures;
using RDCore.Runtime.Execution.External.ScriptHost;
using RDCore.Runtime.StdLib;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.Runtime.Semantics.Operators;
using RDCore.Runtime.Semantics.SetCoercion;
using RDCore.Runtime.Semantics.Statements;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics.Analysis;
using RDCore.SDK.Semantics.Builders;
using RDCore.SDK.Semantics.Facts;

namespace RDCore.Runtime.Execution;

/// <summary>
/// The whole runtime execution pipeline for one session, composed: every Let-coercion strategy, the
/// operator provider, the expression and statement evaluators, the block evaluators the executor
/// dispatches to, the procedure invoker, and the executor itself.
/// </summary>
/// <remarks>
/// The graph has a cycle in it by nature — a coercion strategy coerces its own operands, so it needs
/// the provider that owns it, and the expression evaluator invokes procedures, so it needs an invoker
/// built from an executor built from a statement provider built from that same evaluator. Composing
/// it is therefore not a matter of constructor order alone, and every caller that needs a running
/// runtime would otherwise have to know exactly how to break those cycles. This is the one place that
/// does.
/// </remarks>
public sealed class RuntimeExecutionPipeline
{
    private readonly IRuntimeSession _session;

    private RuntimeExecutionPipeline(
        IRuntimeSession session,
        RuntimeExpressionEvaluator expressions,
        ILetCoercionRuntimeSemanticsProvider letCoercion,
        IStatementRuntimeSemanticsProvider statements,
        ProcedureExecutor executor,
        IProcedureInvoker invoker,
        RuntimeProcedureInvoker? sweeper)
    {
        _session = session;
        Expressions = expressions;
        LetCoercion = letCoercion;
        Statements = statements;
        Executor = executor;
        Invoker = invoker;
        Sweeper = sweeper;
    }

    /// <summary>
    /// The calls the run makes to the external host, which end with it (<see cref="RunProgram"/>); <see langword="null"/> when its outside world has none.
    /// </summary>
    internal RunCalls? Calls { get; private init; }

    // the pipeline is composed per run, so this is one program's. Never disposed of: it holds nothing to let go of.
    private readonly CancellationTokenSource _ended = new();

    /// <summary>
    /// Cancelled when the program came to its end itself, with no stop asked of it, while handlers of its events were in progress: what they are in is ended
    /// with it (<see cref="RunProgram"/>).
    /// </summary>
    internal CancellationToken Ended => _ended.Token;

    /// <summary>
    /// Enters a procedure to evaluate every instruction of it (<see cref="RuntimeProcedureInvoker.Sweep"/>); <see langword="null"/> unless the
    /// pipeline was composed to sweep (<see cref="CreateForSweep"/>).
    /// </summary>
    public RuntimeProcedureInvoker? Sweeper { get; }

    /// <summary>The Let-coercion strategies, as one provider.</summary>
    public ILetCoercionRuntimeSemanticsProvider LetCoercion { get; }

    /// <summary>Evaluates an expression against the session.</summary>
    public RuntimeExpressionEvaluator Expressions { get; }

    /// <summary>Executes one statement against the session.</summary>
    public IStatementRuntimeSemanticsProvider Statements { get; }

    /// <summary>Drives one activation's program counter through its instruction list.</summary>
    public ProcedureExecutor Executor { get; }

    /// <summary>Invokes a procedure of the session, from a call site or from a host.</summary>
    public IProcedureInvoker Invoker { get; }

    /// <summary>
    /// How long the call of the entry point took in <see cref="RunProgram"/>: from just before <see cref="Invoker"/> is asked to call it to just after the call
    /// returns, as a caller times one call. It leaves out what surrounds the call: starting the run on its thread, the wait for the forms of the program, and
    /// reporting how it ended. <see langword="null"/> until a program has been run with this pipeline, which is composed per run.
    /// </summary>
    public TimeSpan? EntryCallTime { get; private set; }

    /// <summary>
    /// Runs a program: invokes its entry point, and then, for a program with forms of Visual Basic 6.0's form model (VB6 forms or RDForms forms), waits while
    /// such a form is loaded or a handler of the program is still running, handling the forms' events meanwhile (observed in VB6: the program runs past its
    /// <c>Sub Main</c> while a form is loaded, and a handler that unloads the last one runs to its end). A program run unattended
    /// (<see cref="IRuntimeSession.RunsUnattended"/>) has nobody to unload its forms: one that returns with such a form loaded, or whose handlers leave one
    /// loaded, fails with <c>VBR50001</c>, as a form's <c>Show</c> does.
    /// </summary>
    /// <param name="entryPoint">The procedure the program starts with.</param>
    /// <param name="resolver">What the program's names resolve with.</param>
    /// <param name="arguments">What the entry point is given.</param>
    /// <param name="end">Ends a program that waits for its forms, as an <c>End</c> does.</param>
    /// <param name="endsCalls">
    /// Whether <paramref name="end"/> also ends the call to the external host the program is in, and with it, when that call is the one being made, the
    /// external host and every object it holds (<see cref="RunCalls"/>). The program is then halted, whatever handler it has. It also says whether an error
    /// that nothing handles is the end of the program, and not one its caller goes on after.
    /// </param>
    /// <returns>
    /// What the entry point answered, <c>VBR50001</c> for a program run unattended that left a VB6 form loaded, or the error a handler of an event left, which
    /// ends the program whatever <c>On Error</c> its code has (<see cref="ISessionErrorState.Untrappable"/>). When a handler ends or stops the program, or
    /// <paramref name="end"/> ends it, the session's halt says so.
    /// </returns>
    /// <remarks>
    /// Returns once every handler of the program's events is done, whatever ended the program. When <paramref name="end"/> interrupted one, wherever it was,
    /// the program is ended as an <c>End</c> ends it (<see cref="RuntimeHaltKind.End"/>): the handler left the session part of the way through what it did.
    /// A program that ends itself while a handler is in progress, with an <c>End</c> or an error, ends what the handler is in as <paramref name="end"/> does:
    /// its code, its dialogs, and its call to the external host. That changes nothing of how the program ended. One whose code is done waits for its handlers.
    /// </remarks>
    public RuntimeSemanticsEvaluationResult RunProgram(
        VBTypeMemberSymbol entryPoint, IRuntimeSymbolResolver resolver, IRuntimeValue[] arguments, CancellationToken end = default, bool endsCalls = false)
    {
        SessionTurn.AssertCodeMayRunHere(_session);
        using var making = RunCalls.OnThisThread(Calls);
        using var ending = endsCalls ? Calls?.EndsWith(end) : null;
        using var running = (_session.Turn as SessionTurn)?.RunsUntil(end, Calls);
        using var stopping = Executor.StopsWith(Ended);

        // a program whose addresses native code uses (address mode) has the blocks it makes pinned while it runs, and only then.
        var addressMode = _session.Storage is Memory.SessionStorage { GivesProcessAddresses: true };
        using var pinning = addressMode ? SDK.Model.Values.Intrinsic.ValueBlock.PinNewBlocks() : default;
        var succeeded = false;
        RuntimeSemanticsEvaluationResult result;
        try
        {
            result = RunFrom(entryPoint, resolver, arguments, end);
            succeeded = result.IsSuccess;
        }
        finally
        {
            WaitForHandlers(
                failed: _session.Halt.Pending is null && (_session.Errors.Untrappable is not null || (endsCalls && !succeeded)), endsCalls, end);
        }

        // a handler can leave its error once the program's own code is done, while the program waits for its forms or its handlers.
        return result.IsSuccess && _session.Halt.Pending is null && _session.Errors.Untrappable is { } untrappable
            ? RuntimeSemanticsEvaluationResult.Error(untrappable)
            : result;
    }

    // the one place that decides whether a stop ended the program, on the program's own thread: its handlers are done, and nothing of it changes that any more.
    // failed: the program ended with an error, or with what the interpreter can't run.
    private void WaitForHandlers(bool failed, bool endsCalls, CancellationToken end)
    {
        if (_session.Turn is not SessionTurn turn)
        {
            return;
        }

        if (turn.StoppedAHandler)
        {
            // a handler can be waiting in the Show of a modal form, which returns once the form is hidden.
            (_session.Halt as SessionHalt)?.EndTheProgram();
            SessionForms.Of(_session).HideAll(_session);
        }

        // a stop that was asked for ends what the handlers are in already.
        var endsItself = !end.IsCancellationRequested
            && (failed ? endsCalls : _session.Halt.Pending is RuntimeHaltKind.End || (endsCalls && _session.Halt.Pending is not null));
        using var ending = endsItself && turn.HasHandlers ? EndWhatTheHandlersAreIn() : null;
        turn.WaitForHandlers();
        if (turn.StoppedAHandler)
        {
            (_session.Halt as SessionHalt)?.EndTheProgram();
        }
        else if (failed)
        {
            // the break of a handler that was ended with the program: the program ended with its error.
            _session.Halt.Clear();
        }
    }

    // the callbacks run on another thread: hiding a form can need the turn, which this one has. A call has the same grace to return as at a stop.
    private IDisposable? EndWhatTheHandlersAreIn()
    {
        _ = _ended.CancelAsync();
        return Calls?.EndsWith(Ended);
    }

    private RuntimeSemanticsEvaluationResult RunFrom(
        VBTypeMemberSymbol entryPoint, IRuntimeSymbolResolver resolver, IRuntimeValue[] arguments, CancellationToken end)
    {
        if (_session.Symbols is SessionSymbols symbols && !symbols.TryReserveLargeArrays(_session))
        {
            return RuntimeSemanticsEvaluationResult.Error(ArrayMemory.OutOfMemory());
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        RuntimeSemanticsEvaluationResult result;
        try
        {
            result = Invoker.Invoke(entryPoint, resolver, arguments);
        }
        finally
        {
            EntryCallTime = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        }

        if (result.IsSuccess && _session.Halt.Pending is null && _session.Errors.Untrappable is null)
        {
            var forms = External.Forms.SessionForms.Of(_session);
            if (_session.RunsUnattended && forms.LoadedVisualBasic6(_session) is { } loaded)
            {
                return RuntimeSemanticsEvaluationResult.Error(Unattended.NobodyToUnload(_session, loaded));
            }

            if (forms.WaitWhileLoaded(_session, end) is { } leftLoaded)
            {
                return leftLoaded;
            }
        }

        return result;
    }

    /// <summary>
    /// Composes the pipeline for <paramref name="session"/>.
    /// </summary>
    /// <param name="session">The session every part of the pipeline runs against.</param>
    /// <param name="bodies">Every procedure's lowered body, keyed by its <see cref="Symbol.SemanticId"/>.</param>
    /// <param name="errorDetails">Records the details of the run-time errors raised.</param>
    /// <param name="cancellation">
    /// Stops the interpreter between instructions. A pipeline is composed per run, so this is that
    /// run's own cancellation — it is what makes a program that will never finish on its own
    /// interruptible.
    /// </param>
    /// <param name="observer">
    /// Told of every conversion and operation the pipeline evaluates, as the facts the language core states about the code
    /// being evaluated. <see langword="null"/> (the default) when the pipeline runs code rather than analyzes it: then nothing
    /// is observed, and nothing about how the code runs is different.
    /// </param>
    /// <param name="outside">
    /// What a program reaches outside the platform: the automation servers that the objects of a referenced library are held by, and the native libraries that
    /// <c>Declare</c> statements name. The runtime does not know the platform it runs on: its host says, and a pipeline it does not say it for reaches none
    /// (<see cref="ExternalWorld.None"/>).
    /// </param>
    public static RuntimeExecutionPipeline Create(
        IRuntimeSession session,
        IReadOnlyDictionary<SemanticId, InstructionList> bodies,
        IErrorDetailsRecorder errorDetails,
        CancellationToken cancellation = default,
        IAnalysisObserver? observer = null,
        ExternalWorld? outside = null)
        => Build(session, bodies, errorDetails, cancellation, observer, PipelineMode.Run, outside);

    /// <summary>
    /// Composes the pipeline for <paramref name="session"/>, a session composed to be analyzed (<see cref="RuntimeSessionComposer.ComposeForAnalysis"/>).
    /// </summary>
    /// <param name="session">The session every part of the pipeline runs against.</param>
    /// <param name="bodies">Every procedure's lowered body, keyed by its <see cref="Symbol.SemanticId"/>.</param>
    /// <param name="errorDetails">Records the details of the run-time errors raised.</param>
    /// <param name="observer">Told of every conversion and operation the analysis evaluates.</param>
    /// <param name="cancellation">
    /// Stops the interpreter between instructions, and while it makes the elements of a fixed-size array a procedure declares
    /// (<see cref="DeclaredVariableDefaults"/>), which throws <see cref="OperationCanceledException"/>.
    /// </param>
    /// <remarks>
    /// <para>
    /// The code runs: assignments, objects, and the workspace's own procedures are evaluated for real, against state that belongs to the
    /// session. What differs is where the program meets what is not its own: a variable that outlives an activation starts as a value that is
    /// not known (<see cref="AnalysisDefaults"/>), and a call to the outside world is not made, and yields a value that is not known
    /// (<see cref="OutsideWorldCallProvider"/>).
    /// </para>
    /// </remarks>
    public static RuntimeExecutionPipeline CreateForAnalysis(
        IRuntimeSession session,
        IReadOnlyDictionary<SemanticId, InstructionList> bodies,
        IErrorDetailsRecorder errorDetails,
        IAnalysisObserver observer,
        CancellationToken cancellation = default)
        => Build(session, bodies, errorDetails, cancellation, observer, PipelineMode.Analysis);

    /// <summary>
    /// Composes the pipeline for <paramref name="session"/>, a session composed to be analyzed (<see cref="RuntimeSessionComposer.ComposeForAnalysis"/>),
    /// to sweep the code of a module: every instruction evaluated once, wherever the code paths lead (<see cref="Sweeper"/>).
    /// </summary>
    /// <param name="session">The session every part of the pipeline runs against.</param>
    /// <param name="bodies">Every procedure's lowered body, keyed by its <see cref="Symbol.SemanticId"/>.</param>
    /// <param name="errorDetails">Records the details of the run-time errors raised.</param>
    /// <param name="observer">Told of every conversion and operation the sweep evaluates.</param>
    /// <param name="cancellation">
    /// Stops the sweep between instructions, and while it makes the elements of a fixed-size array a procedure declares
    /// (<see cref="DeclaredVariableDefaults"/>), which throws <see cref="OperationCanceledException"/>.
    /// </param>
    /// <remarks>
    /// <para>
    /// A sweep follows no path, so it can trust nothing that a path made true: what a variable holds is not known whatever was assigned to it
    /// (<see cref="RuntimeExpressionEvaluator.AssumesVariables"/>), and a call to a procedure of the workspace returns a value that is not known
    /// (<see cref="AssumedProcedureInvoker"/>) - the callee is swept as an entry point of its own. What stays known is what the code says: literals
    /// and constants. Facts that follow from the types alone (a <c>Double</c> narrowed into a <c>Long</c>) are stated for every line, and the
    /// run-time errors that the values the code says guarantee (<c>Dim b As Byte: b = 300</c>) are stated for the lines that raise them.
    /// </para>
    /// </remarks>
    public static RuntimeExecutionPipeline CreateForSweep(
        IRuntimeSession session,
        IReadOnlyDictionary<SemanticId, InstructionList> bodies,
        IErrorDetailsRecorder errorDetails,
        IAnalysisObserver observer,
        CancellationToken cancellation = default)
        => Build(session, bodies, errorDetails, cancellation, observer, PipelineMode.Sweep);

    /// <summary>
    /// Composes the pipeline that loads the code of a module of <paramref name="session"/>: what it evaluates is what the code says (its <c>#If</c>
    /// conditions, its constants, the bounds of its fixed-size arrays), and it runs none of the code.
    /// </summary>
    /// <param name="session">The session the module is loaded into.</param>
    /// <param name="bodies">Every procedure's lowered body, keyed by its <see cref="Symbol.SemanticId"/>.</param>
    /// <param name="errorDetails">Records the details of the run-time errors raised.</param>
    /// <remarks>
    /// Of the pipeline, the session takes only what its declared variables start as (<see cref="ISessionSymbols.Defaults"/>), which evaluates nothing but the
    /// bounds of its fixed-size arrays: a module loaded while a program runs or waits at a break, or while its forms and servers are alive, leaves the session
    /// the outside world, the object lifecycle and the bindings the program's own pipeline attached.
    /// </remarks>
    public static RuntimeExecutionPipeline CreateForLoad(
        IRuntimeSession session,
        IReadOnlyDictionary<SemanticId, InstructionList> bodies,
        IErrorDetailsRecorder errorDetails)
        => Build(session, bodies, errorDetails, default, null, PipelineMode.Load);

    private enum PipelineMode
    {
        Run,
        Load,
        Analysis,
        Sweep,
    }

    private static readonly IReadOnlyDictionary<string, SDK.Workspace.Forms.FormDescriptor> NoForms = new Dictionary<string, SDK.Workspace.Forms.FormDescriptor>();

    private static RuntimeExecutionPipeline Build(
        IRuntimeSession session,
        IReadOnlyDictionary<SemanticId, InstructionList> bodies,
        IErrorDetailsRecorder errorDetails,
        CancellationToken cancellation,
        IAnalysisObserver? observer,
        PipelineMode mode,
        ExternalWorld? outside = null)
    {
        var analysis = mode is PipelineMode.Analysis or PipelineMode.Sweep;
        // the parts of the pipeline that state facts share one observation, so that describing a fact is not itself observed.
        var observation = observer is null ? null : new AnalysisObservation(observer);
        var handle = new ProviderHandle();
        var objectCoercion = new VBObjectLetCoercionRuntimeSemantics(handle, errorDetails);

        var letCoercion = new LetCoercionRuntimeSemanticsProvider(
            [
                // a String Let-coerced to a number, a Boolean or a date is read by the platform's regional settings (MS-VBAL 5.5.1.2.4).
                new VBNumericLetCoercionTypeRuntimeSemantics(errorDetails, handle, session.Environment.Regional),
                new VBBooleanLetCoercionRuntimeSemantics(handle, errorDetails, session.Environment.Regional),
                // every number and date Let-coerced to String is written in the environment's regional settings.
                new VBStringLetCoercionRuntimeSemantics(errorDetails, session.Environment.Culture, session.Environment.Regional),
                new VBDateLetCoercionRuntimeSemantics(handle, errorDetails, session.Environment.Regional),
                new VBFixedStringLetCoercionRuntimeSemantics(handle, errorDetails),
                new VBVariantTypeLetCoercionRuntimeSemantics(handle, errorDetails),
                new VBEmptyTypeLetCoercionRuntimeSemantics(errorDetails),
                new VBNullTypeLetCoercionRuntimeSemantics(errorDetails),
                new VBErrorTypeLetCoercionRuntimeSemantics(handle, errorDetails),
                objectCoercion,
                new VBUserDefinedTypeLetCoercionRuntimeSemantics(handle, errorDetails),
                new VBResizableByteArrayLetCoercionRuntimeSemantics(handle, errorDetails),
                new VBResizableArrayLetCoercionRuntimeSemantics(handle, errorDetails),
            ],
            errorDetails,
            observation);
        handle.Inner = letCoercion;

        var setCoercion = new SetCoercionRuntimeSemantics(errorDetails);
        var operators = new OperatorRuntimeSemanticsProvider(letCoercion, errorDetails, observation);
        var expressions = new RuntimeExpressionEvaluator(operators);
        var print = new PrintOutputEvaluator(expressions, letCoercion);
        var conditions = new ConditionEvaluator(expressions, letCoercion);
        var assignments = new LetAssignmentEvaluator(letCoercion, operators, expressions);
        var files = new FileStatementRuntimeSemantics(
            expressions, print, new WriteOutputEvaluator(expressions), letCoercion,
            assignments, new InputListEvaluator(assignments));
        var statements = new StatementRuntimeSemanticsProvider(
            expressions, assignments, setCoercion, print, conditions, files,
            new FixedAssignmentRuntimeSemantics(expressions, letCoercion, assignments, setCoercion) { Observation = observation },
            new ArrayStatementRuntimeSemantics(expressions, letCoercion, assignments),
            new MidStatementRuntimeSemantics(expressions, letCoercion, assignments))
        {
            Observation = observation,
        };

        var executor = new ProcedureExecutor(
            statements,
            conditions,
            new WithTargetEvaluator(expressions, new WithStatementRuntimeSemantics(setCoercion, letCoercion), observation),
            new CaseMatchEvaluator(expressions, operators, letCoercion, observation),
            new ForLoopEvaluator(expressions, operators, letCoercion, assignments),
            new ForEachEvaluator(expressions, operators, setCoercion),
            new JumpTableEvaluator(expressions, letCoercion),
            new ErrorHandlingEvaluator(expressions, letCoercion),
            cancellation,
            observation);

        // the evaluator needs the invoker, which needs the executor, which needs the evaluator: the
        // last edge of the cycle is closed by assignment rather than by construction.
        // the standard library is part of every session (RD-VBAL 6.1), so the dispatcher that reaches it is
        // composed here with the rest of the pipeline rather than being something a caller opts into.
        var running = new RuntimeProcedureInvoker(session, bodies, executor);
        // a sweep calls nothing: it enters each procedure itself, and a call is the value that the procedure is declared to return.
        IProcedureInvoker invoker = mode is PipelineMode.Sweep ? new AssumedProcedureInvoker(observation) : running;
        // every external call goes through the pipeline: the interceptors see it and may refuse it, then
        // whichever provider can reach it runs it.
        // an analysis does not make a call the platform does not run itself, and no policy decides whether it may: the outside world answers
        // with a value that is not known. What the library does depends on state the analysis does not have, which the observation is told of.
        var world = outside ?? ExternalWorld.None;
        var servers = new AutomationCallProvider(session, world.Automation);
        var forms = new FormCallProvider(session, world, servers, bodies is ProgramImage image ? image.Forms : NoForms)
        {
            Pictures = (bodies as ProgramImage)?.FormPictures,
        };
        var pictures = new PictureCallProvider(session);
        var fonts = new FontCallProvider(session);
        var app = new AppCallProvider(session) { Forms = world.Forms };
        var screen = new ScreenCallProvider(session) { Forms = world.Forms };
        var clipboard = new ClipboardCallProvider(session) { Forms = world.Forms };
        var units = new UnitsCallProvider();
        var script = new ScriptHostCallProvider(session);
        var scripting = new External.Scripting.ScriptingCallProvider(session);
        var json = new Hosting.Json.JsonCallProvider(session);
        // the libraries the platform's extensions provide, whose providers are the session's own; an analysis calls none of them.
        IReadOnlyList<IExternalCallProvider> extensions = analysis
            ? []
            : External.Extensions.SessionExtensionLibraries.For(session, world.ExtensionLibraries, operators, letCoercion);
        var calls = mode is PipelineMode.Run && world.Host is { } externalHost ? new RunCalls(externalHost) : null;
        var external = analysis
            ? new ExternalCallPipeline(session, observation is null ? [] : [new AssumedCallInterceptor(observation)], [StdLibDispatcher.For(session), new OutsideWorldCallProvider()])
            // a member a form's designer declares is the form host's, which calls the members of the form object itself through the servers' provider.
            // The servers' provider is asked next: it answers the members of the standard library's enumerator for the enumerators it holds, and for nothing else of it.
            // A Declare'd procedure is a native library's, and is called when the policy over library imports lets it through.
            : ExternalCallPipeline.For(session,
                [
                    // the image keeps what the designers of its forms declare; bodies that are only bodies have no forms.
                    forms,
                    // stdole's pictures and fonts are the platform's own, which no server holds.
                    pictures,
                    fonts,
                    // and Visual Basic 6.0's App, which says what the session knows of its program.
                    app,
                    // and its Screen, whose size the form host reads.
                    screen,
                    // and RDForms' Units, whose arithmetic asks no host.
                    units,
                    // and RDForms' Clipboard, which the form host reads and writes.
                    clipboard,
                    // and Windows Script Host's WScript, which says what the session knows of its script.
                    script,
                    // the Scripting library's Dictionary and FileSystemObject are the platform's own too, ahead of the server that would answer them
                    // where there is one.
                    scripting,
                    // and RDJson's JsonValue, which converts the program's values to JSON and back.
                    json,
                    // then the extensions' libraries: after the platform's own, so that a core library is never shadowed, and before the servers, so that
                    // a call of one never reaches an automation server.
                    .. extensions,
                    servers,
                    StdLibDispatcher.For(session, outside, () => executor.CallCancellation),
                    // the shlwapi function that connects an object of the program's own to a server's events is the session's to run, not the native library's.
                    new ConnectionPointCallProvider(session, world.Automation),
                    new DeclaredProcedureProvider(session, world, bodies),
                ],
                // a library the platform implements does not count as automation: an environment that allows none still has stdole's pictures
                // and fonts, App, Screen, Units, Clipboard, WScript, Scripting's Dictionary and FileSystemObject, RDJson, and the extensions' libraries.
                world.Interceptors,
                implementations: [pictures, fonts, app, screen, units, clipboard, script, scripting, json, .. extensions])
                with { Run = executor, Calls = calls };
        running.Interprets = external.HasOtherInterceptors;
        var bindings = new RuntimeCallableBindingFactory(invoker, external);
        // Unload runs a form's QueryClose and Terminate, which are code the bindings call: the last edge of that cycle too.
        forms.Bindings = bindings;
        // a New of a form's class asks the form host whether its form can be made, and a program that runs asks this pipeline's; an analysis makes no form, and a
        // load leaves the session its program's.
        if (mode is PipelineMode.Run)
        {
            SessionForms.Of(session).CreatesWith(forms);
        }

        expressions.ProcedureInvoker = invoker;
        expressions.Bindings = bindings;
        expressions.AssumesVariables = mode is PipelineMode.Sweep;
        expressions.Observation = observation;
        objectCoercion.Expressions = expressions;
        objectCoercion.Session = session;
        expressions.LetCoercionProvider = letCoercion;
        expressions.SetCoercion = setCoercion;
        // a fixed-size array is as big as its declaration says, which takes evaluating its bounds: this is what can.
        // an analysis that is stopped stops while it makes an array too; a program that runs is stopped between its instructions.
        var defaults = new DeclaredVariableDefaults(session, new ArrayBoundEvaluator(expressions, letCoercion), analysis ? cancellation : default);
        if (analysis)
        {
            // the session shares the declared symbols of another, and holds none of its storage yet: what that starts as is the analysis's to say.
            session.Symbols.Defaults = new AnalysisDefaults(defaults);
            ((SessionSymbols)session.Symbols).AllocateDeclaredStorage();
        }
        else
        {
            // a program whose addresses native code uses is in address mode: its blocks are pinned while it runs (RunProgram).
            if (mode is PipelineMode.Run && session.Storage is Memory.SessionStorage
                && External.Native.SessionTrustedLibraries.GivesProcessAddresses(session, bodies, world.InProcessLibraries is not null))
            {
                ((SessionSymbols)session.Symbols).EnterAddressMode();
            }

            session.Symbols.Defaults = defaults;
        }

        var pipeline = new RuntimeExecutionPipeline(
            session, expressions, letCoercion, statements, executor, invoker, mode is PipelineMode.Sweep ? running : null)
        {
            Calls = calls,
        };
        // a pipeline that loads code runs none of it (CreateForLoad): the session keeps what the pipeline of its program attached.
        if (mode is PipelineMode.Load)
        {
            return pipeline;
        }

        // an object's lifecycle events run its class's handlers, which is code only this pipeline can run.
        session.Lifecycle = new ClassLifecycle(session, bindings);
        // an object of a library's class is made by whatever reaches that library, through the same pipeline as every call into it.
        session.External = external;
        // and an event that something outside the workspace raises, when nothing runs, is handled by the procedures this pipeline binds.
        session.Callables = bindings;
        return pipeline;
    }

    /// <summary>
    /// Stands in for the coercion provider while the strategies that make it up are being built, and
    /// forwards to the real one once there is one.
    /// </summary>
    /// <remarks>
    /// A coercion strategy Let-coerces its own operands — a numeric coercion of a <c>Variant</c>
    /// coerces the wrapped value first — so it needs the provider that owns it, which cannot exist
    /// until every strategy does. This breaks that construction cycle without any strategy having to
    /// know about it.
    /// </remarks>
    private sealed class ProviderHandle : ILetCoercionRuntimeSemanticsProvider
    {
        public ILetCoercionRuntimeSemanticsProvider Inner { get; set; } = default!;

        public LetCoercionResult EvaluateLetCoercionSemantics(IRuntimeSymbolResolver resolver, ExpressionNode expression, LetCoercionStackFrame frame)
            => Inner.EvaluateLetCoercionSemantics(resolver, expression, frame);

        public LetCoercionAnalysisContext Analyze(IRuntimeSymbolResolver resolver, ILetCoercionSemanticContextBuilder builder, ExpressionNode expression, LetCoercionStackFrame frame)
            => Inner.Analyze(resolver, builder, expression, frame);

        public LetCoercionResult EvaluateUnstated(IRuntimeSymbolResolver resolver, ExpressionNode expression, LetCoercionStackFrame frame)
            => Inner.EvaluateUnstated(resolver, expression, frame);
    }
}
