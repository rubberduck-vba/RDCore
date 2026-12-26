using Microsoft.Extensions.Logging;
using RDCore.External.Client;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Native;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.Flow;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.Symbols;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Collections.Immutable;
using RDCore.SDK.Platform.Components;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Support.Host;

/// <summary>
/// Whether the host is running a program.
/// </summary>
public enum ProgramState
{
    /// <summary>There is no program. A request to run one is accepted.</summary>
    Idle,

    /// <summary>A program is running, and so owns the session.</summary>
    Running,

    /// <summary>A program that was run under a debugger waits where it stopped, with its activations on the call stack.</summary>
    Suspended,
}

/// <summary>
/// The one owner of the program that runs in the host's session: it starts it, and it is what resumes, steps, pauses and ends it.
/// </summary>
/// <remarks>
/// A program is a thread and a call stack, and the session has one of each to give. Everything that would run something else in the session while a program waits
/// at a <c>Stop</c> - another run, a module taken out from under its activations - used to be free to, and wrecked it; this is what says no.
/// <para>
/// A run that is not under a debugger is what it always was: it runs to the end on the thread of the request, and a <c>Stop</c> ends it. A run under a debugger
/// is a <see cref="SuspendableExecution"/>: a <c>Stop</c> suspends it, the request that ran it answers <see cref="ExecutionOutcome.Suspended"/>, and
/// <see cref="ResumeAsync"/> is the request that runs it on to the next place it waits or its end.
/// </para>
/// <para>
/// A suspended program is resumed only on the code it was suspended with. The code of each module is fingerprinted when the program stops, and again when it is asked
/// to go on; the analysis pass is free to load whatever it likes in between, because what matters is whether the code came out the same.
/// </para>
/// </remarks>
/// <param name="provider">The provider of the session, which is composed again from time to time, and with it this.</param>
/// <param name="logger">Where a failure of the host itself, met while running something at a stop, is said.</param>
public sealed class ProgramExecution(IEnvironmentSessionProvider provider, ILogger? logger = null)
{
    private readonly Lock _sync = new();

    // the breakpoints of a module that was not defined when they were set: a client's own module is defined by the run that first loads it.
    private readonly Dictionary<string, (Uri? Document, IReadOnlyList<HostBreakpointLine> Lines)> _undefinedModuleBreakpoints = new(StringComparer.OrdinalIgnoreCase);
    private ProgramState _state;
    private SuspendableExecution? _execution;

    // the debugger's End of the program that runs under it (TerminateAsync): the run's own cancellation, which its pipeline is composed with. It ends a call
    // the program makes outside it, one that waits on it (a library's) at once and one to the external host after a grace (RunCalls), and the wait of a
    // program for its Visual Basic 6.0 forms to be unloaded (RuntimeExecutionPipeline.RunProgram).
    private CancellationTokenSource _ending = new();

    /// <summary>
    /// How long a program that was stopped is waited for: past it, what asked for the stop says that a call goes on.
    /// </summary>
    internal static readonly TimeSpan StopWait = TimeSpan.FromSeconds(5);

    // what runs the session's code: the pipeline of the run, and once it is over, of the handlers of the objects it left in the session.
    private RuntimeExecutionPipeline? _pipeline;
    private RuntimeOutputBuffer _output = new();
    private ProgramEdits? _suspendedWith;
    private bool _terminating;
    private bool _wipeOnTerminate;

    // whether the program that runs was started under a debugger, which can stop it; and a stop asked of it before it executes, which it is asked as it starts.
    private bool _debugging;
    private bool _stopWhenStarted;
    private TaskCompletionSource _idle = Settled();
    private readonly ProgramInspector _inspector = new(provider);
    private bool _streaming;
    private long _streamed;
    private bool _inTurn;

    // whether a run of the session asked for what makes its calls to a library's objects, and to the functions it declares, to be started (PrepareOutside).
    // Used only by the run that starts, which is one at a time.
    private bool _automationPrepared;
    private bool _librariesPrepared;

    // a statement or an expression runs alongside the program that waits, in its session and on its stack: nothing else resumes, moves, ends or runs beside the program
    // until it is done. Set and cleared with the lock held; the code itself runs with nothing locked (OffTheConnectionAsync).
    private bool _alongside;

    // the session's gate while no program runs, when somebody is told of a handler that stops (IEnvironmentSessionProvider.SessionStopped): the handler that
    // waits at it is then the program that waits.
    private SuspendableExecution? _sessionEvents;

    /// <summary>
    /// Holds the handler of an event of the session that stops while no program runs, or lets it be stopped, as
    /// <see cref="IEnvironmentSessionProvider.SessionStopped"/> says. Called when it is set.
    /// </summary>
    internal void SessionStopsChanged()
    {
        lock (_sync)
        {
            if (_state is ProgramState.Idle)
            {
                OpenToSessionStops();
            }
        }
    }

    // with no program, a handler that stops waits when somebody is told of it, and is stopped otherwise. A breakpoint is waited at only under a gate, and so is
    // never one with nobody to tell. Called with the lock held.
    private void OpenToSessionStops()
    {
        var session = provider.Session;
        if (provider.SessionStopped is null)
        {
            CloseToSessionStops(session);
            return;
        }

        _sessionEvents ??= SuspendableExecution.ForSessionEvents(session, TellSessionStopAsync);
        session.Halt.Gate = _sessionEvents;
    }

    // a program runs: the session's gate is not its. Called with the lock held.
    private void CloseToSessionStops(IRuntimeSession session)
    {
        if (_sessionEvents is not null && ReferenceEquals(session.Halt.Gate, _sessionEvents))
        {
            session.Halt.Gate = null;
        }
    }

    // A handler of an event of the session stopped (SuspendableExecution.ForSessionEvents): it is the program that waits, as a run under a debugger that stopped
    // would be, when nothing else runs and somebody takes the stop. Called while the handler waits for the answer.
    private async Task<bool> TellSessionStopAsync(ExecutionStop stop)
    {
        if (provider.SessionStopped is not { } tell)
        {
            return false;
        }

        var session = provider.Session;
        ExecuteResult stopped;
        lock (_sync)
        {
            if (_state is not ProgramState.Idle || _alongside || _sessionEvents is not { } gate)
            {
                return false;
            }

            _execution = gate;
            _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            (_terminating, _debugging, _stopWhenStarted, _streaming) = (false, true, false, false);
            _output = new RuntimeOutputBuffer();
            HeldDefinitions.Hold(session);
            stopped = Segment(session, stop);
        }

        bool taken;
        try
        {
            taken = await tell(stopped);
        }
        catch (Exception exception)
        {
            logger?.LogError(exception, "❌ A handler that stopped with no program running could not be told.");
            taken = false;
        }

        if (!taken)
        {
            lock (_sync)
            {
                if (_state is ProgramState.Suspended && _execution is not null && ReferenceEquals(_execution, _sessionEvents))
                {
                    _execution = null;
                    _suspendedWith = null;
                    _ = HeldDefinitions.Release(session);
                    Become(ProgramState.Idle);
                    _inspector.Forget();
                    _idle.TrySetResult();
                }
            }
        }

        return taken;
    }

    /// <summary>
    /// Runs program code on a thread of its own, and not on the thread of the request that asked for it.
    /// </summary>
    /// <remarks>
    /// The thread of a request is the thread that reads the connection: a handler is called on it, and a handler that does not return until a program is over keeps
    /// it for as long. A program that waits for an answer over the same connection - a <c>MsgBox</c> the client answers - then waits for an answer nothing reads, and
    /// a <c>$/cancelRequest</c> that would stop it is not read either. Code that runs for as long as a program pleases runs here instead.
    /// <para>
    /// The thread's stack has room for every activation the call stack takes (<see cref="RuntimeCallStack.ProgramThreadStackSize"/>): a thread's default stack
    /// holds fewer than a hundred, and a deeper recursion would be error 28 far sooner than its limit.
    /// </para>
    /// </remarks>
    internal static Task<T> OffTheConnectionAsync<T>(Func<T> run) => SDK.Platform.LargeStackThread.RunAsync(run, "RDCore program");

    // gives the turn back when the program is over. Called with the lock held, or by what ends the program.
    private void LeaveTurn(IRuntimeSession session)
    {
        if (_inTurn)
        {
            _inTurn = false;
            session.Turn.Exit();
        }
    }

    // called first by whatever runs code of the program, or its end, on this thread: the program's hold on the turn is this thread's from now on, and a call made
    // here lets the events it raises in. On a thread that does not have that hold, the event a call raises waits for ever.
    private static void RunProgramHere(IRuntimeSession session) => (session.Turn as SessionTurn)?.RunProgramHere();

    // the output of a stretch of the program under a debugger: said as it is printed when the run asked for that and somebody listens, kept for the answer otherwise.
    private RuntimeOutputBuffer NewSegmentOutput()
        => _streaming && provider.OutputStreamed is { } stream
            ? new RuntimeOutputBuffer(line => stream([line], Interlocked.Increment(ref _streamed)))
            : new RuntimeOutputBuffer();

    /// <summary>
    /// Whether a program is running or waits.
    /// </summary>
    public ProgramState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// Raised each time the program's <see cref="State"/> changes, with the state it is now in: as it starts, as it waits, as it goes on, and as it ends.
    /// </summary>
    /// <remarks>
    /// Raised with the execution's lock held, on the thread that changed the state: a handler says that it happened (it completes a task, or queues a message), and
    /// does not wait for anything, nor ask anything of the execution but its <see cref="State"/>.
    /// </remarks>
    public event Action<ProgramState>? StateChanged;

    // the state changes here and nowhere else, so that every change is told. Called with the lock held.
    private void Become(ProgramState state)
    {
        _state = state;
        StateChanged?.Invoke(state);
    }

    /// <summary>
    /// Runs a program from its entry point.
    /// </summary>
    /// <param name="compose">
    /// Composes what runs it, for this run, with the run's cancellation: <paramref name="token"/> for a run that is not under a debugger, and for one that is,
    /// what ends it (<see cref="TerminateAsync"/>), which a pause does not cancel. A call the program makes outside it waits on it, and ends when it is
    /// cancelled.
    /// </param>
    /// <param name="entryPoint">The procedure to run.</param>
    /// <param name="debug">Whether the program runs under a debugger.</param>
    /// <param name="token">The cancellation of the request: for a program under a debugger it is a break, and not the end of it.</param>
    /// <param name="streamOutput">
    /// Whether the program's output is said as it is printed (<see cref="IEnvironmentSessionProvider.OutputStreamed"/>), for the whole of a run under a debugger, and not
    /// kept for the answers. Ignored for a run that is not.
    /// </param>
    /// <param name="unattended">
    /// Whether nobody is there to answer a dialog the program opens, which fails the run (<see cref="IRuntimeSession.RunsUnattended"/>), for the whole of the run.
    /// </param>
    /// <returns>
    /// How it ended, or where it waits. A program that is suspended is let go of, and not refused: running one is what <c>RUN</c> does, and in BASIC it starts the
    /// program over. A program that is running is refused.
    /// </returns>
    public Task<ExecuteResult> RunAsync(
        Func<CancellationToken, RuntimeExecutionPipeline> compose, VBTypeMemberSymbol entryPoint, bool debug, CancellationToken token, bool streamOutput = false,
        bool unattended = false)
    {
        // the request's cancellation is a pause of a program under a debugger, and not its end: what ends it is its own, which only the debugger's End cancels.
        var ending = debug ? new CancellationTokenSource() : null;
        return StartAsync(compose(ending?.Token ?? token), entryPoint, ending, token, streamOutput, unattended, started: null);
    }

    /// <summary>
    /// Runs a program from its entry point to its end as a command line starts one: not under a debugger, with the arguments it was started with, and its output
    /// said as it is printed.
    /// </summary>
    /// <param name="pipeline">What runs it. Composed for this run: the run is cancelled through it.</param>
    /// <param name="entryPoint">The procedure to run.</param>
    /// <param name="arguments">
    /// What the program was started with, which a <c>ParamArray</c> the entry point declares collects
    /// (<see cref="RuntimeProcedureInvoker.ProgramArguments(VBTypeMemberSymbol, IReadOnlyList{string})"/>).
    /// </param>
    /// <param name="printed">Receives each line the program prints, as it is completed. A line the program leaves open is the output of the result.</param>
    /// <param name="token">The cancellation of the run.</param>
    /// <param name="unattended">Whether nobody is there to answer a dialog the program opens, which fails the run (<see cref="IRuntimeSession.RunsUnattended"/>).</param>
    /// <returns>How it ended. A program that is suspended is let go of, and one that is running is refused, as they are for any run.</returns>
    public Task<ExecuteResult> RunAsync(
        RuntimeExecutionPipeline pipeline, VBTypeMemberSymbol entryPoint, IReadOnlyList<string> arguments, Action<string> printed, CancellationToken token,
        bool unattended = false)
        => StartAsync(pipeline, entryPoint, ending: null, token, streamOutput: false, unattended, new ProgramStart(arguments, printed));

    /// <summary>
    /// Runs procedures of the program as one run of a host that serves the program's procedures: not under a debugger, with nobody to answer a dialog, each
    /// called by <paramref name="invocation"/> through <see cref="InvocationCalls"/>, with arguments it makes in the session, and what each returned taken
    /// where it ran.
    /// </summary>
    /// <param name="pipeline">What runs them. Composed for this invocation with <paramref name="token"/>: the invocation is interrupted through it.</param>
    /// <param name="first">The first procedure the run calls.</param>
    /// <param name="invocation">
    /// Calls the procedures, one after the other, and stops at the first that ends the run (<see cref="InvocationCalls.TryCall"/>); or gives the run-time
    /// error that refuses the invocation, which code it runs to make the arguments or to take a value may raise (an object's <c>Class_Initialize</c> or
    /// <c>Property Get</c>). The objects it makes as temporaries are held until the invocation is over, as a statement holds the objects it makes.
    /// </param>
    /// <param name="token">The cancellation of the invocation, which <paramref name="pipeline"/> was composed with.</param>
    /// <param name="keepsSession">
    /// Whether an error nothing handles ends only the invocation, the session kept as the procedures left it, as a caller that handles the error keeps it:
    /// a run session's runner (<see cref="RunSessions"/>). Otherwise it ends the run as an <c>End</c> does.
    /// </param>
    /// <returns>
    /// How it ended, as a run ends. An invocation that is refused ends as a run-time error that ends nothing: the session is as the procedures left it. An
    /// <c>End</c> in code that making the arguments or taking a value runs ends the invocation as one in a procedure does. An invocation while a program
    /// runs is refused, and a program that is suspended is let go of.
    /// </returns>
    public Task<ExecuteResult> InvokeAsync(
        RuntimeExecutionPipeline pipeline, VBTypeMemberSymbol first, Func<IRuntimeSession, InvocationCalls, IVBRaisableError?> invocation,
        CancellationToken token, bool keepsSession = false)
        => StartAsync(pipeline, first, ending: null, token, streamOutput: false, unattended: true, started: null,
            invoked: session => InvokeToTheEnd(session, pipeline, invocation, token, keepsSession));

    // what a command line starts a program with, and where it says what the program prints.
    private sealed record class ProgramStart(IReadOnlyList<string> Arguments, Action<string> Printed);

    // a run under a debugger is given what ends it, which its pipeline was composed with: it is the run's from the moment the run is accepted, and one that
    // is refused never had it. A run that is not has none.
    private async Task<ExecuteResult> StartAsync(
        RuntimeExecutionPipeline pipeline, VBTypeMemberSymbol entryPoint, CancellationTokenSource? ending, CancellationToken token, bool streamOutput,
        bool unattended, ProgramStart? started, Func<IRuntimeSession, ExecuteResult>? invoked = null)
    {
        var session = provider.Session;
        var debug = ending is not null;

        // every run starts here: a program, a statement of a console, a procedure of a run session or of a machine.
        if (session.Environment.ExecutionPolicy.RefusedSettings is { } refusal)
        {
            return Refused(refusal.Message);
        }

        // code loaded after the session's trusted libraries were decided to run in this process (a statement at a prompt, an edit that applies when the
        // program runs again, in a session that is run again on attach) gives them no address of the session's own, and declares nothing the settings do not
        // trust: a run of a program that holds one is not started.
        if (SessionTrustedLibraries.RunInProcess(session)
            && (SessionTrustedLibraries.FirstSiteIn(session, provider.Image) is { } site
                ? string.Format(Resources.Host_Edit_GivesAnAddress, site)
                : SessionTrustedLibraries.ChainOf(session, provider.Image.Select(body => body.Key)) is [var untrusted, ..]
                    ? string.Format(Resources.Host_Edit_DeclaresUntrusted, untrusted)
                    : null) is { } why)
        {
            return Refused(string.Format(Resources.Host_NotRun, why));
        }

        await EndTheOneThatWaitsAsync(session, token);
        lock (_sync)
        {
            if (_state is not ProgramState.Idle || _alongside)
            {
                return Refused(Resources.Host_AProgramIsRunning);
            }

            CloseToSessionStops(session);
            Become(ProgramState.Running);
            _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _terminating = false;
            (_debugging, _stopWhenStarted) = (debug, false);
            _streaming = debug && streamOutput;
            _ending = ending ?? _ending;
            _pipeline = pipeline;
            session.RunsUnattended = unattended;
        }

        // the program is in its turn for as long as it runs or waits at a Stop: an event that something outside the workspace raises is handled between two programs and not
        // in the middle of one (ISessionTurn). It waits here for the handlers of an event that is being handled, which are short.
        session.Turn.Enter();
        lock (_sync)
        {
            _inTurn = true;
        }

        // a program starts as one that was never stopped, whatever the one before it did: what a Stop left of its activations is let go of, and the error that
        // ended it, or that a Class_Terminate left as it was let go of.
        session.Halt.Clear();
        session.Errors.ClearUntrappable();
        SessionWipe.Abandon(session);

        // an edit of an array's bounds applies now; one made while it runs or waits takes no value from it (HeldDefinitions).
        HeldDefinitions.Start(session);
        PrepareOutside(session);

        return await (invoked is not null
            ? OffTheConnectionAsync(() => invoked(session))
            : ending is not null
                ? RunUnderDebuggerAsync(session, pipeline, entryPoint, ending.Token, token)
                : OffTheConnectionAsync(() => RunToTheEnd(session, pipeline, entryPoint, token, started)));
    }

    // what makes the program's calls to the outside world is started as the program starts, in the background, and never before: a workspace that is only
    // opened starts none. The program does not wait for it: a call made before it is up does. A project that references no library makes no call of an
    // object of one, and a console application's user interface is its console: what makes such a call, which hosts its forms too, is started when the
    // program first makes one.
    // Each is asked for once a session, by the first run that may need it, which an edit can make a later one: where it cannot start, a host that runs a
    // program for every request does not try again at each. A call that needs it starts it all the same. A failure here is not the program's, which runs.
    private void PrepareOutside(IRuntimeSession session)
    {
        try
        {
            var world = provider.Outside;
            if (!_automationPrepared && provider.Composed is { Libraries.Count: > 0 } composed && !session.Environment.ExecutionPolicy.Automation.Refuses
                && !Build.ProgramDialogs.IsConsole(composed.Project.Build))
            {
                _automationPrepared = true;
                world.Automation.Prepare();
            }

            if (!_librariesPrepared
                && SessionTrustedLibraries.Of(session).DeclaresForTheExternalHost(session, provider.Image, world.InProcessLibraries is not null))
            {
                _librariesPrepared = true;
                world.Libraries.Prepare();
            }
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "🔌 The external host could not be got ready for the program: the first call that needs it starts it.");
        }
    }

    /// <summary>
    /// Writes the session's memory where no program runs in it: at a stop, or with no program. A program that runs owns its memory, and a byte written into a variable
    /// while the program writes it could leave the variable part the one value and part the other.
    /// </summary>
    /// <param name="write">What writes it. Called with the lock held: nothing resumes, starts or runs alongside the program until it is done.</param>
    /// <param name="refusal">Why nothing was written, when a program runs; <see langword="null"/> otherwise.</param>
    /// <returns>What <paramref name="write"/> returned, or <see langword="false"/> when a program runs.</returns>
    public bool TryWriteMemory(Func<bool> write, out string? refusal)
    {
        lock (_sync)
        {
            if (_state is ProgramState.Running || _alongside)
            {
                refusal = Resources.Host_TheProgramIsRunning;
                return false;
            }

            refusal = null;
            return write();
        }
    }

    /// <summary>
    /// Goes on with the program that waits, to the next place it waits or to its end.
    /// </summary>
    /// <param name="step">How far it goes, or <see langword="null"/> for as far as it goes.</param>
    /// <param name="token">The cancellation of the request, which is a break.</param>
    /// <returns>Where the program is by then, or <see cref="ExecutionOutcome.Refused"/> when it cannot be resumed.</returns>
    public async Task<ExecuteResult> ResumeAsync(StepKind? step, CancellationToken token)
    {
        var session = provider.Session;
        SuspendableExecution execution;
        lock (_sync)
        {
            if (_state is not ProgramState.Suspended || _alongside || _execution is not { } suspended)
            {
                return Refused(_alongside ? Resources.Host_TheProgramIsRunning : NotSuspended(_state));
            }

            if (ChangedCode() is { Length: > 0 } changed)
            {
                return Refused(string.Format(Resources.Host_ChangedWhileWaiting_Resume, string.Join(", ", changed)));
            }

            GoOnInTheEditedCode();
            execution = suspended;
            Become(ProgramState.Running);
            _inspector.Forget();
            _output = NewSegmentOutput();
            provider.Output.Target = _output;
        }

        using var registration = token.Register(() => Pause());
        var stop = await (step is { } kind ? execution.StepAsync(kind) : execution.ResumeAsync());
        return Segment(session, stop);
    }

    /// <summary>
    /// The edits made while the program waits that are not applied to it: what resuming it, stepping it or moving its point of execution is refused for.
    /// </summary>
    /// <returns>None, and not suspended, when no program waits.</returns>
    public DebugEditStatusResult EditStatus()
    {
        lock (_sync)
        {
            if (_state is not ProgramState.Suspended || _alongside || _suspendedWith is null)
            {
                return new DebugEditStatusResult();
            }

            return new DebugEditStatusResult
            {
                Suspended = true,
                Edits = [.. ProgramEdits.Since(_suspendedWith, provider.Session, provider.Image)
                    .Select(edit => new DebugEdit
                    {
                        Name = edit.Name,
                        Kind = edit.Kind switch
                        {
                            ProgramEditKind.Restart => DebugEditKind.Restart,
                            ProgramEditKind.DoesNotCompile => DebugEditKind.DoesNotCompile,
                            _ => DebugEditKind.NotYet,
                        },
                        Reason = edit.Reason,
                        ModuleUri = edit.Module,
                        Range = edit.Range,
                    })],
            };
        }
    }

    /// <summary>
    /// Moves the point the program that waits goes on from, within the activation it waits in.
    /// </summary>
    /// <param name="line">The zero-based line of the source to go on from. Ignored when <paramref name="label"/> is given.</param>
    /// <param name="label">A statement label or line number of the procedure to go on from.</param>
    /// <param name="moduleName">The module <paramref name="line"/> is a line of, or <see langword="null"/> for the module of the procedure the program waits in.</param>
    /// <param name="peek">Whether nothing is moved, and the answer only says where the program would go on from.</param>
    /// <returns>Where the program goes on from, or why it was not moved.</returns>
    /// <remarks>
    /// A line is a line of the procedure the program waits in, as the session defines it now: the first statement that begins on it or after it is one of that
    /// procedure only when the line is, and a line of another procedure or module would otherwise land on a statement nobody pointed at.
    /// </remarks>
    public DebugGotoResult Goto(int line, string? label, string? moduleName = null, bool peek = false)
    {
        lock (_sync)
        {
            if (_state is not ProgramState.Suspended || _alongside)
            {
                return NotMoved(_alongside ? Resources.Host_TheProgramIsRunning : NotSuspended(_state));
            }

            if (ChangedCode() is { Length: > 0 } changed)
            {
                return NotMoved(string.Format(Resources.Host_ChangedWhileWaiting_Goto, string.Join(", ", changed)));
            }

            if (provider.Session.CallStack.Current is not CallStackFrame { Body: { } waitedIn } frame)
            {
                return NotMoved(Resources.Host_WaitsInNoProcedure);
            }

            // the line to go on from is a line of the code as it is now, which a move goes on in and a peek only looks at.
            var body = waitedIn;
            if (!peek)
            {
                GoOnInTheEditedCode();
                body = frame.Body ?? waitedIn;
            }
            else if (frame.Procedure is { } waiting && provider.Image.TryGetValue(waiting.SemanticId, out var edited))
            {
                body = edited;
            }

            int offset;
            if (label is { Length: > 0 })
            {
                if (!body.TryGetLabelOffset(label, out offset))
                {
                    return NotMoved(string.Format(Resources.Host_NoSuchLabel, label));
                }
            }
            else
            {
                if (frame.Procedure is { } procedure)
                {
                    var module = ProgramInspector.ModuleNameOf(frame);
                    if (moduleName is { Length: > 0 } && !string.Equals(moduleName, module, StringComparison.OrdinalIgnoreCase))
                    {
                        return NotMoved(string.Format(Resources.Host_GotoInAnotherModule, moduleName, module));
                    }

                    var extent = (ProgramEdits.CurrentProcedureOf(provider.Session, frame) ?? procedure).Range;
                    if (line < extent.Start.Line || line > extent.End.Line)
                    {
                        return NotMoved(string.Format(Resources.Host_GotoOutsideTheProcedure, $"{module}.{procedure.Name}"));
                    }
                }

                if (!BreakpointTable.TryGetOffsetAtLine(body, line, out offset))
                {
                    return NotMoved(Resources.Host_NoStatementAtOrAfterLine);
                }
            }

            if (peek)
            {
                return MovedTo(body, offset);
            }

            frame.MoveTo(offset);
            return MovedTo(body, offset);
        }
    }

    private static DebugGotoResult MovedTo(InstructionList body, int offset)
    {
        var location = offset < body.Items.Length ? BreakpointTable.LocationOf(body.Items[offset]) : null;
        return new DebugGotoResult
        {
            Moved = true,
            Line = location?.Range.Start.Line ?? -1,
            Character = location?.Range.Start.Character ?? -1,
        };
    }

    private static DebugGotoResult NotMoved(string reason) => new() { Reason = reason };

    /// <summary>
    /// Sets the lines of a module that a program under a debugger waits at.
    /// </summary>
    /// <param name="moduleName">The programmatic name of the module.</param>
    /// <param name="documentUri">
    /// The document the lines are of (<see cref="HostDebugBreakpointsParams.DocumentUri"/>), or none. A module written in one document takes them as that
    /// document's lines; a module of parts, as those of the part it names.
    /// </param>
    /// <param name="breakpoints">The breakpoints, one per zero-based line of the document. None removes them.</param>
    /// <returns>Each line, and whether a statement of the module's loaded code begins on it.</returns>
    /// <remarks>
    /// A breakpoint is where an instruction is, and a line no statement begins on is reported as not verified - nothing would ever wait there, and a client is to drop it.
    /// Every line is kept all the same, since the code can be loaded again before the program runs (a shell redefines its program at each <c>RUN</c>), and what is
    /// verified is a fact about the code that is loaded now. Whether it is the code the person means is what <see cref="DebugBreakpointsResult.Judged"/> says.
    /// A disabled breakpoint is judged as any other is, and is not waited at; neither is one whose condition the request did not carry an expression for.
    /// </remarks>
    public DebugBreakpointsResult SetBreakpoints(string moduleName, Uri? documentUri, IReadOnlyList<HostBreakpointLine> breakpoints)
    {
        var session = provider.Session;

        // the module of that name, and not what the name means in code: a class module's name is no value, and a form's is its default instance.
        if (!session.Symbols.TryGetModule(moduleName, out var module))
        {
            lock (_undefinedModuleBreakpoints)
            {
                _undefinedModuleBreakpoints[moduleName] = (documentUri, breakpoints);
            }

            return new DebugBreakpointsResult { Breakpoints = [.. breakpoints.Select(breakpoint => new DebugBreakpoint(breakpoint.Line, false))] };
        }

        // the lines are of the one document the module is written in, however the request writes its address; a module of parts written in several takes
        // them as lines of the one the request names. Lines of none of them are lines of no file: each breakpoint is refused, with why, and not set in every
        // file.
        var bodies = provider.Image.BodiesOf(module.Uri);
        var documents = DocumentsOf(module, bodies);
        var document = documents.Length == 1 ? documents[0] : documents.FirstOrDefault(each => each == documentUri);
        if (document is null)
        {
            var why = string.Format(Resources.Host_ModuleInSeveralFiles, moduleName);
            return new DebugBreakpointsResult
            {
                Breakpoints = [.. breakpoints.Select(breakpoint => new DebugBreakpoint(breakpoint.Line, false, Message: why))],
                Judged = true,
            };
        }

        var refused = new string?[breakpoints.Count];
        var waited = new List<RuntimeBreakpoint>(breakpoints.Count);
        for (var i = 0; i < breakpoints.Count; i++)
        {
            var breakpoint = breakpoints[i];
            if (!TryReadCondition(breakpoint.ConditionJson, out var condition))
            {
                refused[i] = Resources.Host_RequestCarriedNoExpression;
            }
            else if (breakpoint.IsEnabled)
            {
                waited.Add(new RuntimeBreakpoint(breakpoint.Line, condition));
            }
        }

        session.Halt.Breakpoints.Set(module.Uri.AbsoluteUri, document, waited);
        return new DebugBreakpointsResult
        {
            Breakpoints = [.. breakpoints.Select((breakpoint, i)
                => new DebugBreakpoint(breakpoint.Line, BreakpointTable.Verify(bodies, document, breakpoint.Line), refused[i]))],
            Judged = bodies.Any(),
        };
    }

    /// <summary>
    /// Sets the breakpoints that were asked of a module before it was defined, now that its code is loaded.
    /// </summary>
    /// <param name="moduleName">The programmatic name of the module.</param>
    public void ApplyBreakpointsAskedBeforeDefinition(string moduleName)
    {
        (Uri? Document, IReadOnlyList<HostBreakpointLine> Lines) asked;
        bool kept;
        lock (_undefinedModuleBreakpoints)
        {
            kept = _undefinedModuleBreakpoints.Remove(moduleName, out asked);
        }

        if (kept)
        {
            _ = SetBreakpoints(moduleName, asked.Document, asked.Lines);
        }
    }

    // the documents a module is written in: those its members name (WorkspaceSymbol.DocumentUri), one per part for a module of parts. A module no file
    // holds, as a session's, is written where its loaded code is (the location its instructions carry), or else at its own address before it is loaded.
    private static Uri[] DocumentsOf(VBModuleSymbol module, IReadOnlyList<InstructionList> bodies)
    {
        Uri[] named = [.. module.Members.OfType<WorkspaceSymbol>().Select(member => member.DocumentUri).OfType<Uri>().Distinct()];
        if (named.Length > 0)
        {
            return named;
        }

        Uri[] loaded = [.. bodies.SelectMany(body => body.Items).Select(BreakpointTable.LocationOf).OfType<SourceLocation>().Select(location => location.Uri)
            .Distinct()];
        return loaded.Length > 0 ? loaded : [module.Uri];
    }

    // a breakpoint without a condition has none to read; one with a condition that is not an expression's tree is refused.
    private static bool TryReadCondition(string? json, out ExpressionNode? condition)
    {
        condition = null;
        if (string.IsNullOrEmpty(json))
        {
            return true;
        }

        try
        {
            condition = PlatformJson.Deserialize<ExpressionNode>(json);
            return condition is not null;
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// The activations of the program that waits, innermost first.
    /// </summary>
    /// <returns>None when no program waits.</returns>
    public DebugStackResult Stack()
    {
        lock (_sync)
        {
            return _state is ProgramState.Suspended ? _inspector.Stack() : new DebugStackResult();
        }
    }

    /// <summary>
    /// The variables of an activation of the program that waits, or the parts of one of them.
    /// </summary>
    /// <param name="frameId">The activation, by its place on the stack.</param>
    /// <param name="scope">Which of its variables.</param>
    /// <param name="reference">The reference of a variable that has parts, or <c>0</c>.</param>
    /// <returns>None when no program waits.</returns>
    public DebugVariablesResult Variables(int frameId, DebugVariableScope scope, int reference)
    {
        // reading a variable that holds a server's object is a call to it, beside the program that waits.
        lock (_sync)
        {
            if (_state is not ProgramState.Suspended)
            {
                return new DebugVariablesResult();
            }

            using (provider.Session.Turn.Alongside())
            {
                return _inspector.Variables(frameId, scope, reference);
            }
        }
    }

    /// <summary>
    /// The value of an expression in an activation of the program that waits.
    /// </summary>
    /// <param name="pipeline">What evaluates it.</param>
    /// <param name="frameId">The activation, by its place on the stack.</param>
    /// <param name="expression">The expression.</param>
    /// <remarks>
    /// The expression is evaluated with the activation selected on the call stack: its names are the activation's names, and a call in it
    /// pushes an activation above, as any call does. The program stays where it waits. Something that stops - a <c>Stop</c> in a procedure the expression calls - stops
    /// the expression and not the program, and an <c>End</c> is the end of it.
    /// </remarks>
    public DebugEvaluateResult Evaluate(RuntimeExecutionPipeline pipeline, int frameId, ExpressionNode expression)
        => InFrame(frameId, ofAStatement: false, (session, stack, frame, procedure) =>
        {
            if (AddressRefused(session, procedure.Uri, context => SessionAddressSites.FirstIn(expression, context)) is { } refused)
            {
                return (null, refused);
            }

            RuntimeSemanticsEvaluationResult result;
            using (stack.Select(frame))
            {
                result = pipeline.Expressions.Evaluate(session, expression, new RuntimeEvaluationContext(procedure.Uri));
            }

            return result.IsSuccess
                ? (result.Result, null)
                : (null, result.IsInternalError ? UnevaluableBecause(session, expression, procedure.Uri) : result.ErrorInfo!.Description);
        });

    /// <summary>
    /// Runs a statement in an activation of the program that waits, as if it were written in the procedure that activation is of.
    /// </summary>
    /// <param name="pipeline">What runs it.</param>
    /// <param name="frameId">The activation, by its place on the stack.</param>
    /// <param name="statement">The statement: an assignment, a call, anything a person could type in the Immediate window of a procedure that is stopped.</param>
    /// <remarks>
    /// Like <see cref="Evaluate"/>, with the activation selected, so that its names are the activation's: an assignment to one of its locals
    /// changes the local the program will go on with. The statement is a body of its own, in an activation of its own that is not on the call stack - the activation
    /// selected is the program's, and where it waits is not for the statement to move.
    /// </remarks>
    public DebugEvaluateResult Execute(RuntimeExecutionPipeline pipeline, int frameId, SyntaxNode statement)
        => InFrame(frameId, ofAStatement: true, (session, stack, selected, procedure) =>
        {
            if (DeclareImplicitly(session, statement, selected, procedure) is { } refused)
            {
                return (null, refused);
            }

            // what is wrong with the statement is found out as it is for the procedure's own code (ModuleLoader), in the procedure's scope - an assignment to a
            // function of a library is not a variable there either - and a statement that is wrong does not run.
            var block = new StatementBlock([statement]);
            var options = new InstructionLoweringOptions(IsReleaseBuild: !session.IsDebugBuild(), Language: session.Environment.Language,
                DropsDebugStatements: session.Environment.ReleaseDropsDebugStatements,
                DrawsOnMe: GraphicsStatementStaticSemantics.DrawsOnMe(provider.Image.Forms.GetValueOrDefault(procedure.ParentUri.AbsoluteUri)));
            if (session.Symbols.ScopeOf(procedure.Uri) is { } scope
                && StatementStaticSemanticsEvaluator.Analyze(procedure.SemanticId, block, options.StaticSemantics(), MemberKind.Procedure,
                    new StaticEvaluationContext(session.Symbols.Resolver, scope, Environment: new StaticEnvironment(session.Environment.Is64Bit))).CompileErrors is [var error, ..])
            {
                return (null, VerboseOf(error) is { } verbose ? $"{error.Description}: {verbose}" : error.Description);
            }

            var lowered = InstructionListLowering.Lower(block, options, MemberKind.Procedure);
            if (AddressRefused(session, procedure.Uri, context => SessionAddressSites.FirstIn(lowered.InstructionList, context)) is { } givesAnAddress)
            {
                return (null, givesAnAddress);
            }

            var scratch = (CallStackFrame)session.Symbols.CreateFrame(selected.NodeId, selected.StaticSymbol, selected.Directives);
            (scratch.Procedure, scratch.Body) = (procedure, lowered.InstructionList);

            RuntimeExecutionOutcome outcome;
            using (stack.Select(selected))
            {
                outcome = pipeline.Executor.Run(session, scratch, lowered.InstructionList, new RuntimeEvaluationContext(procedure.Uri));
            }

            return outcome.Kind switch
            {
                RuntimeExecutionOutcomeKind.Error => (null, outcome.ErrorInfo!.Description),
                RuntimeExecutionOutcomeKind.InternalError => (null, UnevaluableBecause(session, statement, procedure.Uri, Resources.Host_CannotRunYet)),
                _ => (null, null),
            };
        });

    // code added to a session whose trusted libraries run in the process that runs the program gives no address of the session's own, which they could be
    // given and could not read: it is not run, and its place applies when the program runs again (ProgramEdits.Since).
    private static string? AddressRefused(IRuntimeSession session, Uri procedure, Func<StaticEvaluationContext?, string?> site)
        => SessionTrustedLibraries.RunInProcess(session) && site(SessionTrustedLibraries.ContextOf(session, procedure)) is { } found
            ? string.Format(Resources.Host_NotRun, string.Format(Resources.Host_Edit_GivesAnAddress, found))
            : null;

    // What it takes to run something in an activation of the program that waits, whichever the something is: the program waits, the activation is on its stack, what the
    // something prints is its own, and whatever it leaves on the call stack - a Stop in a procedure it calls - is let go of. The program is claimed with the lock held
    // (_alongside), and the something runs with nothing locked, so that a request that asks about the program while it runs - while a dialog it opened waits for its
    // answer - is answered rather than waiting for it. Called on a thread of its own by the handlers (OffTheConnectionAsync).
    private DebugEvaluateResult InFrame(
        int frameId, bool ofAStatement, Func<IRuntimeSession, RuntimeCallStack, CallStackFrame, VBTypeMemberSymbol, (VBTypedValue? Value, string? Failure)> run)
    {
        IRuntimeSession session;
        CallStackFrame selected;
        VBTypeMemberSymbol procedure;
        RuntimeCallStack stack;
        lock (_sync)
        {
            session = provider.Session;
            if (_state is not ProgramState.Suspended || _alongside)
            {
                return Unevaluated(_alongside ? Resources.Host_TheProgramIsRunning : NotSuspended(_state));
            }

            var frames = session.CallStack.Frames.OfType<CallStackFrame>().ToArray();
            if (frameId < 0 || frameId >= frames.Length || frames[frameId].Procedure is not { } activated || session.CallStack is not RuntimeCallStack callStack)
            {
                return Unevaluated(Resources.Host_NoSuchActivation);
            }

            (selected, procedure, stack) = (frames[frameId], activated, callStack);
            _alongside = true;
        }

        var output = new RuntimeOutputBuffer();
        var depth = session.CallStack.Depth;
        provider.Output.Target = output;
        try
        {
            var (value, failure) = RunGuarded(session, stack, selected, procedure, run);

            lock (_sync)
            {
                var halt = session.Halt.Pending;
                if (halt is not null)
                {
                    session.Halt.Clear();
                }

                if (halt is RuntimeHaltKind.End)
                {
                    ClaimTheOneThatWaits(wipe: true);
                }
                else if (halt is not null)
                {
                    return Unevaluated(ofAStatement ? Resources.Host_TheStatementWasStopped : Resources.Host_TheExpressionWasStopped, output);
                }
                else if (failure is not null)
                {
                    return Unevaluated(failure, output);
                }
                else if (value is null)
                {
                    // a statement has no value: it is done.
                    return new DebugEvaluateResult { Success = true, Output = output.Lines };
                }
                else
                {
                    var described = _inspector.Describe(string.Empty, value);
                    return new DebugEvaluateResult
                    {
                        Success = true,
                        Value = described.Value,
                        Type = described.Type,
                        Reference = described.Reference,
                        Output = output.Lines,
                    };
                }
            }

            EndSuspended(session);
            return Unevaluated(ofAStatement ? Resources.Host_TheStatementEndedTheProgram : Resources.Host_TheExpressionEndedTheProgram, output) with
            {
                EndedTheProgram = true,
            };
        }
        finally
        {
            provider.Output.Target = NullRuntimeOutput.Instance;
            UnwindTo(session, depth);
            lock (_sync)
            {
                _alongside = false;
            }
        }
    }

    // a statement or an expression typed at the stop that throws is a failure of the host, not of the program's code: it is said with its stack, the statement is
    // answered with the runtime's own internal error (51), and the program waits on. The request is answered, and never with the exception.
    private (VBTypedValue? Value, string? Failure) RunGuarded(IRuntimeSession session, RuntimeCallStack stack, CallStackFrame selected, VBTypeMemberSymbol procedure,
        Func<IRuntimeSession, RuntimeCallStack, CallStackFrame, VBTypeMemberSymbol, (VBTypedValue? Value, string? Failure)> run)
    {
        try
        {
            // what the code as edited declares, the statement names: the locals an edit added, the fields a class was given.
            ProgramEdits.Prepare(session);

            // the code runs beside the program that waits: the events its calls raise are its own, and none of the program's runs meanwhile.
            using (session.Turn.Alongside())
            {
                return run(session, stack, selected, procedure);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogError(exception, "❌ A statement typed at the stop in {procedure} failed in the host.", procedure.Name);
            return (null, VBRuntimeErrorInfo.For(VBRuntimeErrorId.InternalError, new SourceLocation(procedure.Uri, procedure.Range), exception.Message).Description);
        }
    }

    // MS-VBAL 5.6.10: a name the procedure does not see, typed where the program waits, declares a variable as it would in the procedure's own code - a Variant
    // that is Empty, so ?x prints an empty line - unless the module says Option Explicit (MS-VBAL 5.2.1.3), where it is not defined and nothing runs. Where the
    // variable lives is the environment's to say (ImplicitDeclarationScope), as for code: in a BASIC shell a variable of the module, which a statement typed at
    // the prompt with no program waiting declares as well; in VBA and VB6 a local of the procedure the activation is of, on that activation. A class member's
    // activation has no module storage to give it, and gives it a local. The name is declared before the statement runs, so that what it reads is a variable.
    private static string? DeclareImplicitly(IRuntimeSession session, SyntaxNode statement, CallStackFrame selected, VBTypeMemberSymbol procedure)
    {
        var resolver = session.Symbols.Resolver;
        var references = SymbolBuilder.ImplicitDeclarationCandidates(statement)
            .DistinctBy(name => name.IdentifierName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // an implicit local declared by a statement typed in another activation of the procedure is one this activation has no storage for yet.
        foreach (var reference in references)
        {
            if (resolver.ResolveValue(reference, ScopeKind.Local, procedure.Uri).Symbol is VBLocalVariableSymbol { DeclaredBy: LocalDeclarationKind.Implicit } local
                && local.ParentUri.AbsoluteUri == procedure.Uri.AbsoluteUri && !selected.TryResolve(local, out _))
            {
                selected.PushDeclaredAtAStop(local, local.ResolvedType.DefaultValue);
            }
        }

        // MS-VBAL 5.4.3.3: a ReDim of a name the procedure does not see declares a dynamic array local to it, as it does in the procedure's own code
        // (SymbolBuilder.BuildRedimLocal), Option Explicit or not: on this activation.
        var builder = new SymbolBuilder(procedure.WorkspaceRoot, procedure.ParentUri, ScopeKind.Module, resolver, VBVariantType.TypeInfo);
        foreach (var redim in Descendants(statement).OfType<RedimDeclarationNode>().DistinctBy(redim => redim.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (redim.Target is not SimpleNameExpressionNode target || !resolver.ResolveValue(target, ScopeKind.Local, procedure.Uri).IsUnbound)
            {
                continue;
            }

            var array = (VBLocalVariableSymbol)builder.BuildRedimLocal(redim, procedure.Uri);
            if (session.Symbols.TryDefine(array, ScopeKind.Local))
            {
                selected.PushDeclaredAtAStop(array, array.ResolvedType.DefaultValue);
            }
        }

        var undeclared = references.Where(name => resolver.ResolveValue(name, ScopeKind.Local, procedure.Uri).IsUnbound).ToArray();
        if (undeclared.Length == 0)
        {
            return null;
        }

        if (selected.Directives.Explicit)
        {
            return string.Format(Resources.Host_VariableNotDefined, undeclared[0].IdentifierName);
        }

        var ofTheModule = session.Environment.Language.ImplicitDeclarationScope is ImplicitDeclarationScope.Module && selected.Target is null;
        foreach (var name in undeclared)
        {
            if (ofTheModule)
            {
                _ = session.Symbols.TryDefine(builder.BuildImplicitModuleVariable(name), ScopeKind.Module);
                continue;
            }

            var local = (VBLocalVariableSymbol)builder.BuildImplicitLocal(name, procedure.Uri);
            if (session.Symbols.TryDefine(local, ScopeKind.Local))
            {
                selected.PushDeclaredAtAStop(local, local.ResolvedType.DefaultValue);
            }
        }

        return null;
    }

    // The evaluator answers an internal error for a name nothing defines, since static semantics were to have rejected it. What a person is told is the name: the first
    // one in the expression - or the statement - that does not resolve from the procedure. One every name of which resolves is one the interpreter cannot run yet.
    private static string UnevaluableBecause(IRuntimeSession session, SyntaxNode node, Uri scope, string? otherwise = null)
    {
        var undefined = Descendants(node)
            .OfType<SimpleNameExpressionNode>()
            .FirstOrDefault(name => !session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, scope).IsResolved);

        return undefined is null ? otherwise ?? Resources.Host_CannotEvaluateYet : string.Format(Resources.Host_NameIsNotDefined, undefined.IdentifierName);
    }

    // what an error says beyond its description, which a client shows under it: nothing, when it says only that again.
    private static string? VerboseOf(VBErrorInfo error) => string.IsNullOrEmpty(error.Verbose) || error.Verbose == error.Description ? null : error.Verbose;

    // why nothing can be asked of the program that does not wait.
    private static string NotSuspended(ProgramState state) => state is ProgramState.Running ? Resources.Host_TheProgramIsRunning : Resources.Host_NoProgramIsSuspended;

    private static IEnumerable<SyntaxNode> Descendants(SyntaxNode node) => node.Children.SelectMany(Descendants).Prepend(node);

    private static DebugEvaluateResult Unevaluated(string reason, RuntimeOutputBuffer? output = null)
        => new() { Error = reason, Output = output?.Lines ?? [] };

    /// <summary>
    /// Stops the program that is running, at the next instruction, so that it waits there.
    /// </summary>
    /// <returns>Whether there was a program under a debugger running.</returns>
    public bool Pause()
    {
        lock (_sync)
        {
            if (_state is not ProgramState.Running || !_debugging)
            {
                return false;
            }

            StopAtTheNextInstruction();
            return true;
        }
    }

    /// <summary>
    /// Ends the program that waits, as the session it waits in is replaced or let go of: its thread runs out of the entry point, and the session keeps what
    /// the program made of it.
    /// </summary>
    /// <remarks>
    /// Does nothing for a program that is over, or that is running: one that is running ends when it ends. What runs alongside a program that waits is let
    /// finish, as <see cref="TerminateAsync"/> lets it, and the program is not ended.
    /// </remarks>
    public void EndWaiting()
    {
        lock (_sync)
        {
            if (_state is not ProgramState.Suspended || _alongside)
            {
                return;
            }

            ClaimTheOneThatWaits(wipe: false);
        }

        EndSuspended(provider.Session);
    }

    // ends the program that waits, if one does, before something else runs in its place: off the thread that asks, which can be the one that reads the
    // connection. What can't wait for its end any longer (token) finds a program that is running.
    private async Task EndTheOneThatWaitsAsync(IRuntimeSession session, CancellationToken token)
    {
        lock (_sync)
        {
            if (_state is not ProgramState.Suspended || _alongside)
            {
                return;
            }

            ClaimTheOneThatWaits(wipe: false);
        }

        try
        {
            await EndSuspendedAsync(session).WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Ends the program that is running or waits.
    /// </summary>
    /// <param name="wipe">Whether the session is wiped, as an <c>End</c> wipes it, or keeps what the program made of it.</param>
    /// <param name="token">
    /// Stops the wait for the program, running or at a stop, to be over. A call outside it that waits on the run's cancellation (a library's, a dialog, a
    /// script host's <c>Sleep</c>) is ended at once. A call of a <c>Declare</c>d procedure or to an automation object, made in the external host, is ended after
    /// <see cref="ExternalHost.StopGrace"/>, with the external host when it is the call being made (<see cref="RunCalls"/>). A modal form is hidden, which
    /// ends its <c>Show</c>. A <c>Declare</c> of a trusted library, called in this process, and any other call that acts on a form's window end when they
    /// return, and the end that was asked of the program stands meanwhile. The calls of the handlers of its events are ended the same way: the program is over
    /// once they are done.
    /// </param>
    /// <returns>Whether there was a program to end, and whether it was not over yet when the wait was stopped.</returns>
    /// <remarks>
    /// The session is kept when <paramref name="wipe"/> says so, also when a handler of the program's events was in progress: its variables are then as the
    /// handler left them.
    /// </remarks>
    public async Task<DebugAck> TerminateAsync(bool wipe, CancellationToken token = default)
    {
        Task idle;
        CancellationTokenSource? ending = null;
        IRuntimeSession session;
        lock (_sync)
        {
            session = provider.Session;
            switch (_state)
            {
                case ProgramState.Idle:
                    return new DebugAck();

                // what runs alongside the program is let finish: it is short, and it is what the program would be ended in the middle of.
                case ProgramState.Suspended when _alongside:
                    return new DebugAck();

                case ProgramState.Suspended:
                    ClaimTheOneThatWaits(wipe);
                    idle = _idle.Task;
                    break;

                default:
                    // a program that is not under a debugger has nothing to stop it at: it ends when it ends, or when its request is cancelled.
                    if (!_debugging)
                    {
                        return new DebugAck();
                    }

                    // a program that is running is stopped first, and ended by the request that runs it when it waits. Its own cancellation is cancelled: a
                    // call it is in that waits on it ends now, and one that waits for its forms to be unloaded runs no code to stop at, and is ended there.
                    EndIsAsked(wipe);
                    idle = _idle.Task;
                    ending = _ending;
                    StopAtTheNextInstruction();
                    break;
            }
        }

        // what the cancellation calls can wait too, for the external host to close a dialog: it is in the bound of the wait, as the end itself is.
        var stopped = ending is null ? EndSuspendedAsync(session) : ending.CancelAsync();
        try
        {
            await Task.WhenAll(stopped, idle).WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // the end stands: the program ends once the call it is in, or one of its handlers, returns.
            return new DebugAck { Acted = true, Stopping = true };
        }

        return new DebugAck { Acted = true };
    }

    /// <summary>
    /// Resets the session to what a new session of the program is: the objects the module variables and <c>Static</c> locals hold are let go of
    /// (<see cref="SessionWipe.Release"/>), each that loses its last reference running its <c>Terminate</c>, and the session is then wiped as an <c>End</c>
    /// wipes it (<see cref="SessionWipe.End"/>). A host that runs the program once for each request resets the session between two requests, so that
    /// nothing one request left reaches the next. What the host holds of the program is let go of first, by <paramref name="first"/>, in the same turn:
    /// the <c>Terminate</c> of an object it lets go of runs as one of a module variable does.
    /// </summary>
    /// <param name="pipeline">
    /// What runs the <c>Terminate</c> handlers: composed with <paramref name="token"/>, which interrupts it between two of its instructions, or before the
    /// next one runs.
    /// </param>
    /// <param name="token">Cuts the reset short. The session is wiped all the same, and its objects are let go of with no <c>Terminate</c> run.</param>
    /// <param name="first">
    /// Lets go of what the host holds, before the module variables are let go of. An error a <c>Terminate</c> it runs leaves unhandled is the reset's, and
    /// the module variables are then let go of with the wipe, running no <c>Terminate</c>.
    /// </param>
    /// <returns>
    /// What the <c>Terminate</c> handlers printed, and the error one left unhandled, reported as a run reports it; <see cref="ExecutionOutcome.Interrupted"/>
    /// when <paramref name="token"/> cut the reset short, whatever a <c>Terminate</c> left unhandled; a refusal while a program is running.
    /// </returns>
    /// <remarks>
    /// A program that waits is ended first, as a run ends it.
    /// </remarks>
    public async Task<ExecuteResult> ResetAsync(RuntimeExecutionPipeline pipeline, CancellationToken token, Action<IRuntimeSession> first)
    {
        var session = provider.Session;

        // a reset that is cut short wipes the session all the same, and so waits for the program that is in it.
        await EndTheOneThatWaitsAsync(session, CancellationToken.None);
        lock (_sync)
        {
            if (_state is not ProgramState.Idle || _alongside)
            {
                return Refused(Resources.Host_AProgramIsRunning);
            }

            // a Terminate is program code, and runs as a program does: in the session's turn, on a thread of its own, with nothing else started meanwhile.
            CloseToSessionStops(session);
            Become(ProgramState.Running);
            _pipeline = pipeline;
            _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            (_terminating, _debugging, _stopWhenStarted, _streaming) = (false, false, false, false);
        }

        session.Turn.Enter();
        lock (_sync)
        {
            _inTurn = true;
        }

        session.Halt.Clear();
        HeldDefinitions.Hold(session);

        // a Terminate runs through the session's lifecycle (ClassLifecycle), with the bindings of the pipeline it was made of, and stops where that
        // pipeline's cancellation stops it: this reset's, and not the last run's.
        if (pipeline.Expressions.Bindings is { } bindings)
        {
            session.Lifecycle = new ClassLifecycle(session, bindings);
        }

        return await OffTheConnectionAsync(() => ResetToTheStart(session, token, first));
    }

    // the error a Terminate left unhandled is reported before the wipe clears the session's error state, which says where it was raised.
    private ExecuteResult ResetToTheStart(IRuntimeSession session, CancellationToken token, Action<IRuntimeSession> first)
    {
        RunProgramHere(session);
        var output = new RuntimeOutputBuffer();
        provider.Output.Target = output;
        try
        {
            var unhandled = ReleasedFirst(session, first) ?? SessionWipe.Release(session);
            var result = token.IsCancellationRequested
                ? new ExecuteResult { Outcome = ExecutionOutcome.Interrupted, Output = output.Lines, ErrorMessage = Resources.Host_TheProgramWasInterrupted }
                : unhandled is not null
                    ? Report(RuntimeSemanticsEvaluationResult.Error(unhandled), session, output, CancellationToken.None)
                    : new ExecuteResult { Outcome = ExecutionOutcome.Completed, Output = output.Lines };
            session.Halt.Clear();
            SessionWipe.End(session);
            session.Errors.ClearUntrappable();
            // the next run starts where a new session does: the ChDir of a run, or of a Terminate, is left behind with the rest of it. A directory that is
            // gone leaves the session where it is, as a new session is left where the host was.
            if (provider.StartingDirectory is { } starting)
            {
                _ = session.Files.TryChangeDirectory(starting);
            }

            return result;
        }
        finally
        {
            Finished(session);
        }
    }

    // what the host holds is let go of on an empty stack, as the module variables are (SessionWipe.Release); the error a Terminate it ran left unhandled
    // stops the release there, as one of a module variable's does.
    private static IVBRaisableError? ReleasedFirst(IRuntimeSession session, Action<IRuntimeSession> first)
    {
        SessionWipe.Abandon(session);
        session.Errors.ClearUntrappable();
        first(session);
        return session.Errors.Untrappable;
    }

    // a step into is due at the very next instruction, whichever procedure it is in: that is a pause. A program that was started and is not executing yet - it
    // waits for its turn, or is being set up - would lose a step asked of it now (a run starts as one that was never stopped): it is asked of it as it starts.
    // Called with the lock held.
    private void StopAtTheNextInstruction()
    {
        if (_execution is null)
        {
            _stopWhenStarted = true;
            return;
        }

        provider.Session.Halt.RequestStep(StepKind.Into, callDepth: 0);
    }

    // A statement or an expression that a Stop stopped leaves the activations it pushed on the stack, as a program that is stopped does, to be looked at. It is not a
    // program that waits, so they are let go of: the stack is the program's, and is what it was.
    private static void UnwindTo(IRuntimeSession session, int depth)
    {
        while (session.CallStack.Depth > depth && session.CallStack.TryPop(out _))
        {
        }
    }

    // ---- a run that is not under a debugger ----

    private ExecuteResult RunToTheEnd(IRuntimeSession session, RuntimeExecutionPipeline pipeline, VBTypeMemberSymbol entryPoint, CancellationToken token, ProgramStart? started)
    {
        RunProgramHere(session);
        // the session is this host's own and outlives the run; the output buffer and the cancellation
        // are this run's, so the pipeline is composed per run and the output routed for its duration.
        var output = started is null ? new RuntimeOutputBuffer() : new RuntimeOutputBuffer(started.Printed);
        provider.Output.Target = output;
        try
        {
            var arguments = started is null
                ? RuntimeProcedureInvoker.ProgramArguments(entryPoint)
                : RuntimeProcedureInvoker.ProgramArguments(entryPoint, started.Arguments);
            var invocation = pipeline.RunProgram(entryPoint, session.Symbols.Resolver, arguments, token, endsCalls: true);
            using var lettingGo = LettingGoOnce(token, pipeline);
            return ReportEnd(invocation, session, output, token);
        }
        finally
        {
            using var lettingGo = LettingGoOnce(token, pipeline);
            Finished(session);
        }
    }

    // a run that was stopped, or that ended the calls of its handlers as it ended, lets go of its objects without waiting: another session's call may be in
    // progress in the external host, which lets go of them after it.
    private static RunCalls.ThreadScope LettingGoOnce(CancellationToken stopped, RuntimeExecutionPipeline pipeline)
        => stopped.IsCancellationRequested || pipeline.Ended.IsCancellationRequested ? RunCalls.LettingGo() : RunCalls.OnThisThread(null);

    private ExecuteResult InvokeToTheEnd(
        IRuntimeSession session, RuntimeExecutionPipeline pipeline, Func<IRuntimeSession, InvocationCalls, IVBRaisableError?> invocation,
        CancellationToken token, bool keepsSession)
    {
        RunProgramHere(session);
        var output = new RuntimeOutputBuffer();
        provider.Output.Target = output;
        try
        {
            // the objects the arguments are made of (a New object of a class) are held by the invocation, as a statement holds the objects it makes, and let
            // go of when it is over: one the program kept nothing of is destroyed then. An End lets go of everything, and so does an error nothing handles,
            // which ends the run.
            var temporaries = session.Objects.TemporaryCount;
            var calls = new InvocationCalls(pipeline, token);
            var refusal = invocation(session, calls);
            if (calls.Ended is { } ended)
            {
                return ReportEnd(ended, session, output, token, wipes: !keepsSession);
            }

            if (session.Halt.Pending is not null)
            {
                // code that making the arguments or taking a value ran ended the program: the halt is reported before anything of the invocation is.
                return ReportEnd(RuntimeSemanticsEvaluationResult.InternalError(), session, output, token);
            }

            // letting go of the temporaries runs a Terminate, which can end the program as code does: the halt is reported as the run's end. An error that one
            // left as the invocation let go of what it made ended nothing, and doesn't keep these from running.
            session.Errors.ClearUntrappable();
            ObjectReferences.ReleaseTemporaries(session, temporaries);
            return refusal is not null && session.Halt.Pending is null
                ? Refusal(refusal, output)
                : ReportEnd(calls.Last ?? RuntimeSemanticsEvaluationResult.InternalError(), session, output, token, wipes: !keepsSession);
        }
        finally
        {
            Finished(session);
        }
    }

    // a run-time error met at the edge of an invocation, as MS-VBA raises one at a call (a named argument no parameter has, a value of no parameter's
    // type), or raised by the code that making the arguments or taking the value runs (a Class_Initialize or a Property Let of an argument, a Property
    // Get of the object returned): nothing of the program ends.
    private static ExecuteResult Refusal(IVBRaisableError error, RuntimeOutputBuffer output) => new()
    {
        Outcome = ExecutionOutcome.RuntimeError,
        Output = output.Lines,
        ErrorNumber = error.ErrorId,
        ErrorMessage = error.Description,
        ErrorVerbose = VerboseOf(error.AsErrorInfo),
        ErrorCode = error.ToDiagnosticCode(),
        ErrorTitle = error.AsErrorInfo.ToDiagnosticTitle(),
    };

    // ---- a run under a debugger ----

    private async Task<ExecuteResult> RunUnderDebuggerAsync(
        IRuntimeSession session, RuntimeExecutionPipeline pipeline, VBTypeMemberSymbol entryPoint, CancellationToken end, CancellationToken token)
    {
        SuspendableExecution execution;
        lock (_sync)
        {
            execution = _execution = new SuspendableExecution(session);
            _output = NewSegmentOutput();
            provider.Output.Target = _output;
            if (_stopWhenStarted)
            {
                _stopWhenStarted = false;
                session.Halt.RequestStep(StepKind.Into, callDepth: 0);
            }
        }

        try
        {
            using var registration = token.Register(() => Pause());
            var arguments = RuntimeProcedureInvoker.ProgramArguments(entryPoint);
            var stop = await execution.StartAsync(() =>
            {
                RunProgramHere(session);
                return pipeline.RunProgram(entryPoint, session.Symbols.Resolver, arguments, end, endsCalls: true);
            });
            return Segment(session, stop);
        }
        catch
        {
            Finished(session);
            throw;
        }
    }

    // where the program is, as the request that ran it up to here answers - and how many lines it has been said, so that the receiver knows when it has them all.
    private ExecuteResult Segment(IRuntimeSession session, ExecutionStop stop)
        => SegmentCore(session, stop) with { StreamedLines = Interlocked.Read(ref _streamed) };

    private ExecuteResult SegmentCore(IRuntimeSession session, ExecutionStop stop)
    {
        var output = _output;
        if (!stop.IsSuspended)
        {
            RunProgramHere(session);
            bool ended, wipe, endedItsHandlers;
            lock (_sync)
            {
                (ended, wipe, endedItsHandlers) = (_terminating, _wipeOnTerminate, _pipeline is { Ended.IsCancellationRequested: true });
            }

            // a program the debugger's End was asked of, or that ended the calls of its handlers as it ended, lets go of its objects without waiting: another
            // session's call may be in progress in the external host, which lets go of them after it.
            using var lettingGo = ended || endedItsHandlers ? RunCalls.LettingGo() : RunCalls.OnThisThread(null);
            try
            {
                // a program the debugger's End was asked of that did not come to its end is ended as the End ends it, saying no error, as MS-VBA's Reset ends
                // one: the error it ends with is what a call it was in answered once the run's cancellation was cancelled (a library's query, cancelled), and
                // what stopped it is the end of a call or of a handler. The debugger said what becomes of the variables, whatever that was.
                if (ended && (!stop.Result!.Value.IsSuccess || session.Halt.Pending is not null))
                {
                    session.Halt.Clear();
                    if (wipe)
                    {
                        SessionWipe.End(session);
                    }

                    return new ExecuteResult { Outcome = ExecutionOutcome.Halted, Output = output.Lines };
                }

                return ReportEnd(stop.Result!.Value, session, output, CancellationToken.None);
            }
            finally
            {
                Finished(session);
            }
        }

        bool terminating;
        lock (_sync)
        {
            terminating = _terminating;
            if (!terminating)
            {
                Become(ProgramState.Suspended);
                _suspendedWith = ProgramEdits.Of(session, provider.Image);
                provider.Output.Target = NullRuntimeOutput.Instance;
            }
        }

        if (terminating)
        {
            EndSuspended(session);
            return new ExecuteResult { Outcome = ExecutionOutcome.Halted, Output = output.Lines };
        }

        // a program that waits where an error was raised says which: the program is asked why it waits by what it has of the error.
        var error = session.Halt.StoppedOnError;
        return new ExecuteResult
        {
            Outcome = ExecutionOutcome.Suspended,
            Output = output.Lines,
            ErrorLine = stop.Location?.Range.Start.Line ?? -1,
            ErrorCharacter = stop.Location?.Range.Start.Character ?? -1,
            ErrorModule = session.CallStack.Current is CallStackFrame waitsIn ? ProgramInspector.ModuleNameOf(waitsIn) : string.Empty,
            ErrorNumber = error?.ErrorId ?? 0,
            ErrorMessage = error?.Description ?? string.Empty,
            ErrorVerbose = error is null ? null : VerboseOf(error.AsErrorInfo),
            ErrorCode = error?.ToDiagnosticCode() ?? string.Empty,
            ErrorTitle = error is null ? string.Empty : error.AsErrorInfo.ToDiagnosticTitle(),
            ConditionError = session.Halt.StoppedOnCondition is { } failure
                ? failure.Error?.Description
                    ?? AddressRefused(session, failure.Scope, context => SessionAddressSites.FirstIn(failure.Condition, context))
                    ?? UnevaluableBecause(session, failure.Condition, failure.Scope)
                : string.Empty,
        };
    }

    /// <summary>
    /// Says which run-time errors a program that runs under a debugger waits at, where they are raised.
    /// </summary>
    /// <param name="mode">Which. The session's, and it is still so when the program is started again.</param>
    public void SetErrorBreak(ErrorBreakMode mode) => provider.Session.Halt.BreakOnErrors = mode;

    // the end was asked of the program: once a wipe was, it is wiped. Called with the lock held.
    private void EndIsAsked(bool wipe) => (_terminating, _wipeOnTerminate) = (true, wipe || _terminating && _wipeOnTerminate);

    // the program that waits is being ended: it runs, to its end, and nothing else resumes it, starts another or ends this one meanwhile. Called with the lock
    // held, by what calls EndSuspended next.
    private void ClaimTheOneThatWaits(bool wipe)
    {
        EndIsAsked(wipe);
        Become(ProgramState.Running);
    }

    private Task EndSuspendedAsync(IRuntimeSession session) => OffTheConnectionAsync(() =>
    {
        EndSuspended(session);
        return true;
    });

    // ends the program that waits, which was claimed, or is ended as it comes to its stop. Waits for what the program and the handlers of its events are in, so
    // nothing is locked. The objects the session lets go of (a wipe, an edit applied) are let go of without waiting: another session's call may never return.
    private void EndSuspended(IRuntimeSession session)
    {
        using var lettingGo = RunCalls.LettingGo();
        SuspendableExecution? execution;
        CancellationTokenSource? ending;
        lock (_sync)
        {
            // the run's own cancellation is nothing to a handler of the session's, which stopped with no program running.
            (execution, ending) = (_execution, ReferenceEquals(_execution, _sessionEvents) ? null : _ending);
        }

        try
        {
            // a program that waits in the handler of an event is in the call that raised it, which may never return once the handler has.
            if (ending is not null)
            {
                _ = ending.CancelAsync();
            }

            execution?.Abandon();
            RunProgramHere(session);
            bool wipe;
            lock (_sync)
            {
                wipe = _wipeOnTerminate;
            }

            if (wipe)
            {
                SessionWipe.End(session);
            }
        }
        finally
        {
            Finished(session);
        }
    }

    // the one end of every run, however it ended. Whatever was asked of the program and not done - a step, the end of its calls - is over with it: a handler of an
    // object it left in the session is not what that was asked of.
    private void Finished(IRuntimeSession session)
    {
        RunProgramHere(session);
        provider.Output.Target = NullRuntimeOutput.Instance;

        // what the program held for as long as it ran is released, and was freed in the order it was allocated in: the free memory at the end of
        // the space is unused again, and what is free afterwards is fragmentation - a hole with something allocated after it.
        session.Memory.Reclaim();

        // what an edit made while the program ran was held from it is applied now that it is over.
        _ = HeldDefinitions.Release(session);

        lock (_sync)
        {
            _execution = null;
            session.Halt.Clear();
            _pipeline?.Executor.LeaveTheCancellation();
            Become(ProgramState.Idle);
            _inspector.Forget();
            LeaveTurn(session);
            OpenToSessionStops();
            _idle.TrySetResult();
        }
    }

    // what was edited since the program was suspended that is not applied to it, each with why, in the user's words. What is
    // applied - the code of a procedure the program is not in, a declaration added, a value read afresh where it is next used - is of no matter here: the
    // analysis pass already loaded it, and the program reads it as it goes on.
    private string[] ChangedCode()
        => _suspendedWith is null
            ? []
            : [.. ProgramEdits.Since(_suspendedWith, provider.Session, provider.Image)
                .Select(edit => $"{edit.Name} ({edit.Reason})")];

    // the procedures the program is in go on in their code as it was edited, from where they are; what was edited is then what the program waits with.
    private void GoOnInTheEditedCode()
    {
        if (_suspendedWith is null)
        {
            return;
        }

        ProgramEdits.Rebase(provider.Session, provider.Image);
        _suspendedWith = ProgramEdits.Of(provider.Session, provider.Image);
    }

    private static ExecuteResult Refused(string reason) => new() { Outcome = ExecutionOutcome.Refused, ErrorMessage = reason };

    private static TaskCompletionSource Settled()
    {
        var settled = new TaskCompletionSource();
        settled.SetResult();
        return settled;
    }

    // what the invoker answered of a program that is over: one that ended on an error nothing handled, or on an internal error, ends as an End ends it - the
    // session is wiped, once the error is reported with where it was raised and its stack trace - unless the caller handles the error (wipes: false).
    private ExecuteResult ReportEnd(
        RuntimeSemanticsEvaluationResult invocation, IRuntimeSession session, RuntimeOutputBuffer output, CancellationToken token, bool wipes = true)
    {
        var result = Report(invocation, session, output, token);
        if (wipes && result.Outcome is ExecutionOutcome.RuntimeError or ExecutionOutcome.NotImplemented)
        {
            SessionWipe.End(session);
        }

        return result;
    }

    // What the invoker answered, as the caller sees it. An internal error means the interpreter met
    // something it has no implementation for - unless the run was cancelled, in which case that is
    // exactly what an interrupted run looks like from here, and so is one that ends with an error.
    private ExecuteResult Report(
        RuntimeSemanticsEvaluationResult invocation, IRuntimeSession session, RuntimeOutputBuffer output, CancellationToken token)
    {
        // a program that was stopped is not one that failed: an End is over and leaves nothing of it, and a Stop - or a break asked for from outside, which is what
        // cancelling the request is - leaves the session as the program made it, with the place it stopped at.
        if (session.Halt.Pending is { } halt)
        {
            var location = session.Halt.Location;
            var exitCode = session.Halt.ExitCode;
            session.Halt.Clear();

            if (halt is RuntimeHaltKind.End)
            {
                SessionWipe.End(session);
                return new ExecuteResult { Outcome = ExecutionOutcome.Halted, ExitCode = exitCode, Output = output.Lines };
            }

            return new ExecuteResult
            {
                Outcome = ExecutionOutcome.Interrupted,
                Output = output.Lines,
                ErrorMessage = Resources.Host_TheProgramWasInterrupted,
                ErrorLine = location?.Range.Start.Line ?? -1,
                ErrorCharacter = location?.Range.Start.Character ?? -1,
            };
        }

        if (invocation.IsSuccess)
        {
            return new ExecuteResult { Outcome = ExecutionOutcome.Completed, Output = output.Lines };
        }

        if (invocation.IsInternalError)
        {
            return new ExecuteResult
            {
                Outcome = token.IsCancellationRequested ? ExecutionOutcome.Interrupted : ExecutionOutcome.NotImplemented,
                Output = output.Lines,
                ErrorMessage = token.IsCancellationRequested
                    ? Resources.Host_TheProgramWasInterrupted
                    : Resources.Host_CannotRunYet,
            };
        }

        var error = invocation.ErrorInfo!;

        // a run that was cancelled and ends with an error ended with what the call it was in answered once cancelled (a library's query, cancelled): it is
        // interrupted there, and the error is the cancellation's and not the program's, so Err keeps none of it.
        if (token.IsCancellationRequested)
        {
            _ = session.Errors.Clear();
            return new ExecuteResult
            {
                Outcome = ExecutionOutcome.Interrupted,
                Output = output.Lines,
                ErrorMessage = Resources.Host_TheProgramWasInterrupted,
                ErrorLine = error.Location.Range.Start.Line,
                ErrorCharacter = error.Location.Range.Start.Character,
            };
        }

        // the error itself says what and where; the session's own error state says the rest, because that is
        // where Err lives - its Source, and the stack trace captured when the error was raised.
        return new ExecuteResult
        {
            Outcome = ExecutionOutcome.RuntimeError,
            Output = output.Lines,
            ErrorNumber = error.ErrorId,
            ErrorMessage = error.Description,
            ErrorVerbose = VerboseOf(error.AsErrorInfo),
            ErrorCode = error.ToDiagnosticCode(),
            ErrorTitle = error.AsErrorInfo.ToDiagnosticTitle(),
            ErrorLineNumber = session.Errors.LineNumber,
            // MS-VBAL 6.1.3.2.2.6: unspecified, Source is the current project name - which the session
            // does not know and this does.
            ErrorSource = session.Errors.Source is { Length: > 0 } source ? source : provider.ProjectName,
            ErrorLine = error.Location.Range.Start.Line,
            ErrorCharacter = error.Location.Range.Start.Character,
            // the error was raised in the innermost activation of the trace, which was captured where it was raised.
            ErrorModule = session.Errors.StackTrace.Frames is [var raisedIn, ..] ? raisedIn.Module : string.Empty,
            StackTrace =
            [
                .. session.Errors.StackTrace.Frames.Select(frame => new ExecuteStackFrame(
                    frame.ProcedureName,
                    frame.Location?.Range.Start.Line ?? -1,
                    frame.Location?.Range.Start.Character ?? -1,
                    frame.GoSubs.IsDefaultOrEmpty ? null : [.. frame.GoSubs.Select(gosub => gosub.Range.Start.Line)])
                {
                    Module = frame.Module,
                }),
            ],
            ErrorDetails = error.AsErrorInfo.Details,
        };
    }
}
