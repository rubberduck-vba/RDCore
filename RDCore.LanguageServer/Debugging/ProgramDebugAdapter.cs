using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.DebugAdapter.Protocol.Events;
using OmniSharp.Extensions.DebugAdapter.Protocol.Models;
using OmniSharp.Extensions.DebugAdapter.Protocol.Requests;
using OmniSharp.Extensions.DebugAdapter.Protocol.Server;
using OmniSharp.Extensions.JsonRpc;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using DapThread = OmniSharp.Extensions.DebugAdapter.Protocol.Models.Thread;

namespace RDCore.LanguageServer.Debugging;

/// <summary>
/// What a client says to start a program under the debug adapter, beyond what every <strong>DAP</strong> <c>launch</c> request says.
/// </summary>
public record class ProgramLaunchRequestArguments : LaunchRequestArguments
{
    /// <summary>
    /// The programmatic name of the module that has the entry point. When the client does not say, it is the one standard module of the program that declares the
    /// entry point (<see cref="ProgramEntryPoint"/>), and a launch is refused when none does, or more than one does.
    /// </summary>
    public string? Module { get; init; }

    /// <summary>
    /// The name of the procedure to run, which takes no argument, or takes the program's as one <c>ParamArray</c>, which is run empty. <c>Main</c> when the
    /// client does not say.
    /// </summary>
    public string? EntryPoint { get; init; }

    /// <summary>
    /// The path of the file whose modules the program starts in, as a <strong>DAP</strong> launch names a program. A file of the workspace is the modules it is
    /// the source of; an adapter started on no folder runs a file outside any as a project of its own, and an adapter started on a folder refuses one.
    /// The whole workspace when the client does not say.
    /// </summary>
    public string? Program { get; init; }
}

/// <summary>
/// Speaks the <strong>Debug Adapter Protocol</strong> for a program that runs on the platform: each request of a debugger client is a request to the component that owns the
/// runtime session, and each place the program waits is an event.
/// </summary>
/// <remarks>
/// The client numbers lines (and columns) from <c>1</c> or from <c>0</c> as it says when it initializes; the platform numbers them from <c>0</c>, and this is where they
/// are converted. A client names files and the platform names modules, and <see cref="IDebugWorkspace"/> knows which is which.
/// <para>
/// A program runs under the request that started it, and that request answers when the program next waits or is over. The adapter answers the client at once instead
/// (<c>continue</c>, <c>next</c>, <c>stepIn</c>, <c>stepOut</c>, and the start of the program on <c>configurationDone</c>), and says where the program is by an event when
/// the request that runs it has answered.
/// </para>
/// <para>
/// 👉 What the program printed is said when the program next waits or is over, and not as it prints: the host answers all of it at once. A line printed by an
/// expression that was evaluated is said when it is evaluated.
/// </para>
/// </remarks>
internal sealed class ProgramDebugAdapter(
    IDebugWorkspace workspace,
    IProgramDebugService debugging,
    HostOutputRelay output,
    IEditStatusMonitor editStatus,
    ISessionStopRelay stops,
    ILogger<ProgramDebugAdapter> logger) :
    ILaunchHandler<ProgramLaunchRequestArguments>,
    IAttachHandler<AttachRequestArguments>,
    IConfigurationDoneHandler,
    ISetBreakpointsHandler,
    IContinueHandler,
    INextHandler,
    IStepInHandler,
    IStepOutHandler,
    IPauseHandler,
    IThreadsHandler,
    IStackTraceHandler,
    IScopesHandler,
    IVariablesHandler,
    IEvaluateHandler,
    IGotoTargetsHandler,
    IGotoHandler,
    ITerminateHandler,
    IDisconnectHandler,
    ISetExceptionBreakpointsHandler,
    IExceptionInfoHandler
{
    /// <summary>The filter of <c>setExceptionBreakpoints</c> that waits at the errors nothing would catch.</summary>
    internal const string UnhandledErrors = "unhandled";

    /// <summary>The filter of <c>setExceptionBreakpoints</c> that waits at every error where it is raised.</summary>
    internal const string AllErrors = "all";

    /// <summary>The one thread of the program, which is the only one there is.</summary>
    internal const int ThreadId = 1;

    // JSON-RPC 2.0's range for errors the server defines. "Invalid Request" would be taken for a malformed message, and a client would lose the reason.
    private const int RefusedCode = -32000;

    private readonly object _sync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<int, VariableScope> _references = [];
    private readonly Dictionary<string, HashSet<int>> _breakpointLines = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _clientPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, int> _gosubFrames = [];

    // the platform numbers its activations from 0; the frames that stand for GoSubs are numbered above any it could have.
    private const int FirstGoSubFrameId = 1_000_000;

    // the places between the frames of an event's handlers and the frame in the call the event was raised by, which are no code of the program's: numbered above any
    // GoSub, and never an activation.
    private const int FirstNonBasicFrameId = 2_000_000;
    private readonly HashSet<int> _nonBasicFrames = [];
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // the library says the adapter is ready to be configured as soon as it is initialized, which is before the workspace is brought up: a client that sets breakpoints
    // then is answered when there is a workspace to set them in.
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IDebugAdapterServer? _server;
    private bool _linesStartAt1 = true;
    private bool _columnsStartAt1 = true;
    private string? _module;
    private string _entryPoint = "Main";
    private int _nextReference;
    private bool _stepped;
    private bool _paused;
    private bool _launching;
    private bool _started;
    private int _terminated;
    private ExecuteResult? _stoppedError;
    private ErrorBreakMode _errorBreak;

    // a session the client attached to runs no program of its own: what waits in it is a handler of an event, or a statement of the debug console, and its end is
    // not the end of the session. Whether one waits.
    private bool _attached;
    private bool _waiting;
    private IDisposable? _takesStops;

    // whether a request that answers when the program next waits or is over is being made: with none, nothing else says that the program is over.
    private bool _asked;

    // an edit was loaded while the program waited, which it goes on with, and its next stop is told as invalidating what the client showed; and whether the client
    // takes that. One request at a time has the program go on.
    private bool _editedWhileWaiting;
    private bool _invalidateOnStop;
    private bool _invalidatedSupported;
    private readonly SemaphoreSlim _going = new(1, 1);

    private sealed record VariableScope(int Frame, DebugVariableScope Scope, int Reference);

    // the targets a client was given to go on from, by the id it goes to one with: a line of a module, as the host said the program would go on from it. They
    // are the targets of one stop: the program going on, or stopping again, forgets them, and an id given before is refused.
    private readonly Dictionary<long, GotoPoint> _gotoTargets = [];
    private long _nextGotoTarget;

    private sealed record GotoPoint(string Module, int Line);

    /// <summary>Completes when the client has disconnected, or the adapter has nothing left to debug.</summary>
    public Task Closed => _closed.Task;

    /// <summary>
    /// Connects the adapter to the client it speaks to, which exists once the transport is open.
    /// </summary>
    /// <param name="server">The server side of the connection with the client.</param>
    public void Attach(IDebugAdapterServer server)
    {
        _server = server;

        // a handler of an event that stops while no program runs stops here, in a session attached to or launched.
        _takesStops = stops.Take(TakeSessionStop);

        // what the program prints is said as it prints.
        output.Printed += lines =>
        {
            foreach (var line in lines)
            {
                Say(line, OutputEventCategory.StandardOutput);
            }
        };

        // an edit the program that waits does not have is said as soon as there is one, which is as close to the edit as the client can be told: once, until the
        // program has every edit again.
        editStatus.Changed += (previous, current) =>
        {
            if (previous.Edits.Length == 0 && current.Edits.Length > 0)
            {
                Say(Told(DebuggerMessages.EditsNotApplied, current.Edits), OutputEventCategory.Console);
            }
        };
        editStatus.LoadedWhileSuspended += () =>
        {
            lock (_sync)
            {
                _editedWhileWaiting = true;
            }
        };
    }

    /// <summary>
    /// Takes note of how the client numbers lines and columns.
    /// </summary>
    /// <param name="request">What the client said when it initialized.</param>
    public void Initialize(InitializeRequestArguments request)
    {
        _linesStartAt1 = request.LinesStartAt1;
        _columnsStartAt1 = request.ColumnsStartAt1;
        _invalidatedSupported = request.SupportsInvalidatedEvent;
    }

    /// <summary>
    /// The platform lost a component it cannot go on without: the program is over.
    /// </summary>
    /// <param name="component">What was lost.</param>
    public Task LostAsync(string component)
    {
        Say(string.Format(DebuggerMessages.ComponentLost, component), OutputEventCategory.StandardError);
        return TerminateAsync(exitCode: 1);
    }

    // ---- lines, columns, files ----

    private int ToClientLine(int line) => _linesStartAt1 ? line + 1 : line;

    private int ToClientColumn(int column) => _columnsStartAt1 ? column + 1 : column;

    private int ToLine(long clientLine) => (int)(_linesStartAt1 ? clientLine - 1 : clientLine);

    // the module a line of a file is in: the block that holds it, or the file's own.
    private static string ModuleAt(RDCoreDocument file, int line) => file.NameOf(file.ModuleAt(new SourcePosition(line, 0)))!;

    // a file is named as the client named it when it has: the same file, written as the workspace has it, may not be one the client recognizes.
    private Source? SourceOf(string module)
    {
        lock (_sync)
        {
            if (_clientPaths.TryGetValue(module, out var named))
            {
                return new Source { Name = Path.GetFileName(named), Path = named };
            }
        }

        return workspace.TryGetPath(module, out var path) ? new Source { Name = Path.GetFileName(path), Path = path } : null;
    }

    private static RpcErrorException Refusal(string message) => new(RefusedCode, error: null!, message);

    // ---- start ----

    public async Task<LaunchResponse> Handle(ProgramLaunchRequestArguments request, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_attached)
            {
                throw Refusal(DebuggerMessages.ProgramStartedAlready);
            }

            _launching = true;
        }

        var named = string.IsNullOrWhiteSpace(request.EntryPoint) ? null : request.EntryPoint;
        _entryPoint = named ?? ProgramEntryPoint.Name;
        _module = string.IsNullOrWhiteSpace(request.Module) ? null : request.Module;
        var program = string.IsNullOrWhiteSpace(request.Program) ? null : request.Program;
        await BringUpAsync(async token =>
        {
            await workspace.OpenAsync(token);

            // a launch that names a file starts the program in its modules: a file outside the workspace is a project of its own.
            if (program is not null && await workspace.OpenProgramFileAsync(program, token) is { } refused)
            {
                throw Refusal(refused);
            }

            // a launch that names no module runs the program from where a run of it starts (rdc run): the procedure its build section names, a script's code, or
            // its Sub Main, which only the workspace's symbols tell, once it is open.
            if (_module is null)
            {
                var found = await workspace.EntryPointAsync(named, token);
                if (found is not { Module: { } module, EntryPoint: { } entryPoint })
                {
                    throw Refusal(found.Refusal switch
                    {
                        ProgramEntryPointRefusal.Ambiguous => string.Format(DebuggerMessages.ModulesDeclaringTheEntryPoint, string.Join(", ", found.Candidates)),
                        ProgramEntryPointRefusal.Library => DebuggerMessages.LibraryIsNotRun,
                        _ when named is not null => string.Format(DebuggerMessages.NoModuleDeclaresTheEntryPoint, named),
                        _ => DebuggerMessages.NoEntryPoint,
                    });
                }

                (_module, _entryPoint) = (module, entryPoint);
            }

            if (!workspace.TryGetPath(_module, out _))
            {
                throw Refusal(string.Format(DebuggerMessages.NotAModuleOfTheWorkspace, _module));
            }
        }, cancellationToken);

        return new LaunchResponse();
    }

    // a session that is attached to runs nothing until it is asked to: a statement of the debug console, and the handlers of the events that statement's objects
    // raise. It is the session of the workspace, brought up as a launch brings it up.
    public async Task<AttachResponse> Handle(AttachRequestArguments request, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_launching || _attached)
            {
                throw Refusal(DebuggerMessages.ProgramStartedAlready);
            }

            _attached = true;
        }

        await BringUpAsync(workspace.OpenAsync, cancellationToken);
        return new AttachResponse();
    }

    // the session of the workspace, brought up for a launch or an attach with what else the request needs of it. A workspace that cannot be loaded, a platform
    // whose components cannot be brought up (no manifest), or a program that cannot be found refuses the request with what went wrong: the requests a client
    // sends beside it, which wait for it, are answered with that too, and are cancelled with it.
    private async Task BringUpAsync(Func<CancellationToken, Task> bringUp, CancellationToken token)
    {
        try
        {
            await bringUp(token);
        }
        catch (OperationCanceledException)
        {
            _ = _opened.TrySetCanceled(CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            var refusal = exception as RpcErrorException ?? Refusal(exception.Message);
            _ = _opened.TrySetException(refusal);
            throw refusal;
        }

        _ = _opened.TrySetResult();
    }

    // the stop of a handler of an event that runs while no program runs: the client of a session it attached to is told of it as of a program that waits, once the
    // session is up, and until it is over. A launched program's session ends with the program, and runs no handler with no program running.
    private bool TakeSessionStop(ExecuteResult stop)
    {
        if (!_attached || Volatile.Read(ref _terminated) != 0 || !_opened.Task.IsCompletedSuccessfully)
        {
            return false;
        }

        Run(_ => Task.FromResult(stop));
        return true;
    }

    public async Task<ConfigurationDoneResponse> Handle(ConfigurationDoneArguments request, CancellationToken cancellationToken)
    {
        // a session attached to has nothing to start.
        if (_attached)
        {
            await _opened.Task.WaitAsync(cancellationToken);
            return new ConfigurationDoneResponse();
        }

        // configuration follows a launch, which may still be bringing the workspace up; without one there is nothing to wait for.
        if (!_launching)
        {
            throw Refusal(DebuggerMessages.NoProgramToStart);
        }

        await _opened.Task.WaitAsync(cancellationToken);
        lock (_sync)
        {
            if (_started)
            {
                throw Refusal(DebuggerMessages.ProgramStartedAlready);
            }

            _started = true;
        }

        Run(token => workspace.StartAsync(_module!, _entryPoint, token), starting: true);
        return new ConfigurationDoneResponse();
    }

    // ---- breakpoints ----

    public async Task<SetBreakpointsResponse> Handle(SetBreakpointsArguments request, CancellationToken cancellationToken)
    {
        var requested = request.Breakpoints?.Select(breakpoint => new SessionBreakpointLine { Line = ToLine(breakpoint.Line), Condition = breakpoint.Condition }).ToArray() ?? [];
        await _opened.Task.WaitAsync(cancellationToken);

        if (request.Source?.Path is not { } path || !workspace.TryGetFile(path, out var file))
        {
            return new SetBreakpointsResponse
            {
                Breakpoints = new Container<Breakpoint>(requested.Select(dto => new Breakpoint
                {
                    Verified = false,
                    Line = ToClientLine(dto.Line),
                    Message = DebuggerMessages.FileNotInWorkspace,
                })),
            };
        }

        // a client sets the breakpoints of a file, and the host those of a module in a file: each module of the file is given the ones on its lines, and one
        // given none has its breakpoints in the file cleared; those a module of parts has in its other files stay. Each answers for its own, which are put
        // back in the order they were asked for.
        var set = new DebugBreakpoint[requested.Length];
        var modules = requested.Select(breakpoint => ModuleAt(file, breakpoint.Line)).ToArray();
        foreach (var module in file.ModuleUris.Select(address => file.NameOf(address)!))
        {
            var at = Enumerable.Range(0, requested.Length).Where(index => string.Equals(modules[index], module, StringComparison.Ordinal)).ToArray();
            var result = await debugging.SetBreakpointsAsync(module, file.File, [.. at.Select(index => requested[index])], cancellationToken);
            foreach (var (index, breakpoint) in at.Zip(result.Breakpoints))
            {
                set[index] = breakpoint;
            }

            lock (_sync)
            {
                _breakpointLines[module] = [.. result.Breakpoints.Where(IsWaitedAt).Select(breakpoint => breakpoint.Line)];
                _clientPaths[module] = path;
            }
        }

        // a breakpoint whose condition is refused is never waited at, which is what a client shows a breakpoint that is not verified as.
        static bool IsWaitedAt(DebugBreakpoint breakpoint) => breakpoint.Verified && breakpoint.ConditionError is null;

        return new SetBreakpointsResponse
        {
            Breakpoints = new Container<Breakpoint>(set.Select(breakpoint => new Breakpoint
            {
                Verified = IsWaitedAt(breakpoint),
                Line = ToClientLine(breakpoint.Line),
                Source = request.Source,
                Message = breakpoint.ConditionError ?? breakpoint.Message ?? (breakpoint.Verified ? null : DebuggerMessages.NoStatementOnLine),
            })),
        };
    }

    // ---- errors ----

    public async Task<SetExceptionBreakpointsResponse> Handle(SetExceptionBreakpointsArguments request, CancellationToken cancellationToken)
    {
        await _opened.Task.WaitAsync(cancellationToken);

        var filters = request.Filters?.ToArray() ?? [];
        var mode = filters.Contains(AllErrors) ? ErrorBreakMode.All
            : filters.Contains(UnhandledErrors) ? ErrorBreakMode.Unhandled
            : ErrorBreakMode.None;

        lock (_sync)
        {
            _errorBreak = mode;
        }

        await debugging.SetErrorBreakAsync(mode, cancellationToken);
        return new SetExceptionBreakpointsResponse();
    }

    public Task<ExceptionInfoResponse> Handle(ExceptionInfoArguments request, CancellationToken cancellationToken)
    {
        ExecuteResult? error;
        ErrorBreakMode mode;
        lock (_sync)
        {
            (error, mode) = (_stoppedError, _errorBreak);
        }

        if (error is null)
        {
            throw Refusal(DebuggerMessages.NoErrorToExplain);
        }

        return Task.FromResult(new ExceptionInfoResponse
        {
            ExceptionId = error.ErrorCode,
            Description = error.ErrorMessage,
            BreakMode = mode is ErrorBreakMode.All ? ExceptionBreakMode.Always : ExceptionBreakMode.Unhandled,
            Details = new ExceptionDetails { Message = Describe(error), TypeName = error.ErrorTitle },
        });
    }

    // ---- running ----

    public async Task<ContinueResponse> Handle(ContinueArguments request, CancellationToken cancellationToken)
    {
        await ResumeAsync(step: null, cancellationToken);
        return new ContinueResponse { AllThreadsContinued = true };
    }

    public async Task<NextResponse> Handle(NextArguments request, CancellationToken cancellationToken)
    {
        await ResumeAsync(StepKind.Over, cancellationToken);
        return new NextResponse();
    }

    public async Task<StepInResponse> Handle(StepInArguments request, CancellationToken cancellationToken)
    {
        await ResumeAsync(StepKind.Into, cancellationToken);
        return new StepInResponse();
    }

    public async Task<StepOutResponse> Handle(StepOutArguments request, CancellationToken cancellationToken)
    {
        await ResumeAsync(StepKind.Out, cancellationToken);
        return new StepOutResponse();
    }

    // the edits saved while the program waits are loaded first, and checked against: no editor tells the adapter of them. A program that waits with edits it does
    // not have is not asked to go on: the client is refused, and told which, and the program waits still. One that has every edit made goes on with them, and
    // what the client shows of where it was - its frames, its variables - may not be what it is: it is told so.
    private async Task ResumeAsync(StepKind? step, CancellationToken token)
    {
        // one request at a time loads, checks and has the program go on: a second one does not check the edits while the first is loading them.
        await _going.WaitAsync(token);
        try
        {
            await LoadSavedAsync(token);
            await editStatus.CheckAsync(token);
            if (editStatus.Current.Edits is { Length: > 0 } edits)
            {
                Refuse(Told(DebuggerMessages.ResumeRefusedForEdits, edits));
            }

            // where the program next waits is told as not what the client showed of it before, when the code it goes on with is not the code it waited in.
            lock (_sync)
            {
                (_invalidateOnStop, _editedWhileWaiting) = (_editedWhileWaiting, false);
            }

            Resume(step);
        }
        finally
        {
            _going.Release();
        }
    }

    // the edits saved while the program waits, loaded: a program that can't go on with what is saved - or whose saved code could not be loaded at all - is refused,
    // and waits on the code it had.
    private async Task LoadSavedAsync(CancellationToken token)
    {
        string? refused;
        try
        {
            refused = await workspace.ReloadChangedAsync(token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "❌ The saved code could not be loaded.");
            refused = string.Format(DebuggerMessages.ResumeRefusedForReload, exception.Message);
        }

        if (refused is not null)
        {
            Refuse(refused);
        }
    }

    // the client is answered the refusal, and told it.
    private void Refuse(string refused)
    {
        Say(refused, OutputEventCategory.StandardError);
        throw Refusal(refused);
    }

    // the edits the program does not have, then what the user does about them: code that does not compile is corrected, and the program goes on; any other edit is
    // picked up when the program is run again.
    private static string Told(string format, IReadOnlyCollection<DebugEdit> edits)
    {
        var uncompiled = edits.Count(edit => edit.Kind == DebugEditKind.DoesNotCompile);
        var advice = uncompiled == 0
            ? DebuggerMessages.EditsAdviceRunAgain
            : uncompiled == edits.Count
                ? DebuggerMessages.EditsAdviceCorrect
                : DebuggerMessages.EditsAdviceCorrectOrRunAgain;
        return string.Format(format, Listed(edits), advice);
    }

    // each edit on a line of its own, as the user names it, and why.
    private static string Listed(IEnumerable<DebugEdit> edits) => Listed(edits.Select(edit => (edit.Name, edit.Reason)));

    private static string Listed(IEnumerable<(string Name, string Reason)> items)
        => string.Join("\n", items.Select(item => "  " + string.Format(DebuggerMessages.EditNamed, item.Name, item.Reason)));

    public async Task<PauseResponse> Handle(PauseArguments request, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            _paused = true;
        }

        _ = await debugging.PauseAsync(cancellationToken);
        return new PauseResponse();
    }

    private void Resume(StepKind? step)
    {
        lock (_sync)
        {
            _stepped = step is not null;
            _references.Clear();
            _gotoTargets.Clear();
            _stoppedError = null;
        }

        Run(token => debugging.ResumeAsync(step, token));
    }

    // runs a request that answers when the program next waits or is over, on its own: the client has been answered already.
    private void Run(Func<CancellationToken, Task<ExecuteResult>> request, bool starting = false)
    {
        lock (_sync)
        {
            _asked = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await request(_lifetime.Token);
                lock (_sync)
                {
                    _asked = false;
                }

                await ReportAsync(result, starting);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "❌ The program could not be run.");
                Say(exception.Message, OutputEventCategory.StandardError);
                await TerminateAsync(exitCode: 1);
            }
        });
    }

    private async Task ReportAsync(ExecuteResult result, bool starting)
    {
        // in a session attached to, a handler of an event or a statement of the debug console that is over is not the end of the session: it goes on as it was
        // before, with nothing waiting.
        bool beside;
        lock (_sync)
        {
            beside = _attached;
            if (result.Outcome is not ExecutionOutcome.Refused)
            {
                _waiting = result.Outcome is ExecutionOutcome.Suspended;
            }
        }

        // the lines the program printed came apart from the answer, and are said before what the answer says of the program.
        await output.WaitForAsync(result.StreamedLines, TimeSpan.FromSeconds(2), _lifetime.Token);

        // what is left in the answer is the line the program left open.
        foreach (var line in result.Output)
        {
            Say(line, OutputEventCategory.StandardOutput);
        }

        switch (result.Outcome)
        {
            case ExecutionOutcome.Suspended:
                await StoppedAsync(result);
                break;
            case ExecutionOutcome.Completed or ExecutionOutcome.Halted when beside:
                break;
            case ExecutionOutcome.Completed:
            case ExecutionOutcome.Halted:
                await TerminateAsync(exitCode: 0);
                break;
            case ExecutionOutcome.Refused when !starting:
                // the program is as it was: a request was made that it cannot be asked. A start that is refused leaves no program: it ends below, as a failed one.
                Say(result.ErrorMessage, OutputEventCategory.StandardError);
                break;
            case var _ when beside:
                // an error a handler or a statement of the debug console left unhandled is said, and ends that, and not the session.
                Say(Describe(result), OutputEventCategory.StandardError, result);
                break;
            default:
                Say(Describe(result), OutputEventCategory.StandardError, result);
                await TerminateAsync(exitCode: 1);
                break;
        }

        // the program waits elsewhere, or is over: what it does not have of the edits is not what it was.
        await editStatus.CheckAsync(_lifetime.Token);
    }

    // what the error says beyond its description is said under it: the debug console's line, and the details of the error the program waits at.
    private static string Describe(ExecuteResult result)
        => result.ErrorVerbose is { } verbose ? $"{DescribeOutcome(result)}\n{verbose}" : DescribeOutcome(result);

    private static string DescribeOutcome(ExecuteResult result) => result.Outcome switch
    {
        ExecutionOutcome.SyntaxError => string.Join("\n", result.Diagnostics),
        ExecutionOutcome.RuntimeError => string.Format(DebuggerMessages.RuntimeErrorMessage,
            result.ErrorTitle.Length > 0 ? result.ErrorTitle : DebuggerMessages.RuntimeErrorTitle, result.ErrorNumber, result.ErrorMessage),
        _ => result.ErrorMessage.Length > 0 ? result.ErrorMessage : result.Outcome.ToString(),
    };

    private async Task StoppedAsync(ExecuteResult result)
    {
        bool stepped;
        bool paused;
        bool invalidate;
        lock (_sync)
        {
            (stepped, paused, invalidate) = (_stepped, _paused, _invalidateOnStop);
            (_stepped, _paused, _invalidateOnStop) = (false, false, false);
            _stoppedError = result.ErrorNumber != 0 ? result : null;
            _gotoTargets.Clear();
        }

        // the program went on with code that is not the code it waited in: the frames and the variables the client showed of it are not where they were.
        if (invalidate && _invalidatedSupported)
        {
            _server!.SendInvalidated(new InvalidatedEvent
            {
                Areas = new Container<InvalidatedAreas>(InvalidatedAreas.Stacks, InvalidatedAreas.Variables),
                ThreadId = ThreadId,
            });
        }

        // a program that waits where an error was raised says so, whatever it was doing.
        if (result.ErrorNumber != 0)
        {
            var text = Describe(result);
            _server!.SendStopped(new StoppedEvent
            {
                Reason = StoppedEventReason.Exception,
                Description = text,
                Text = text,
                ThreadId = ThreadId,
                AllThreadsStopped = true,
            });
            return;
        }

        // a breakpoint whose condition could not be evaluated is waited at, and says what the condition raised: it is a breakpoint, and not an error of the program's.
        if (result.ConditionError.Length > 0)
        {
            var text = string.Format(DebuggerMessages.StopAtBreakpointConditionFailed, result.ConditionError);
            _server!.SendStopped(new StoppedEvent
            {
                Reason = StoppedEventReason.Breakpoint,
                Description = text,
                Text = text,
                ThreadId = ThreadId,
                AllThreadsStopped = true,
            });
            return;
        }

        var (reason, description) = stepped ? (StoppedEventReason.Step, DebuggerMessages.StopStep)
            : paused ? (StoppedEventReason.Pause, DebuggerMessages.StopPaused)
            : await WhyStoppedAsync();

        _server!.SendStopped(new StoppedEvent
        {
            Reason = reason,
            Description = description,
            ThreadId = ThreadId,
            AllThreadsStopped = true,
        });
    }

    // a program that waits without having been asked to is at a breakpoint, or at a Stop statement: the statement it waits before says which.
    private async Task<(StoppedEventReason, string)> WhyStoppedAsync()
    {
        var stack = await debugging.StackAsync(_lifetime.Token);
        if (stack.Frames is [var innermost, ..])
        {
            lock (_sync)
            {
                if (_breakpointLines.TryGetValue(innermost.Module, out var lines) && lines.Contains(innermost.Line))
                {
                    return (StoppedEventReason.Breakpoint, DebuggerMessages.StopAtBreakpoint);
                }
            }
        }

        return (StoppedEventReason.Breakpoint, DebuggerMessages.StopAtStopStatement);
    }

    private Task TerminateAsync(int exitCode)
    {
        // the program is over once, however many ways there are to learn it.
        if (Interlocked.Exchange(ref _terminated, 1) == 0)
        {
            _takesStops?.Dispose();
            _server!.SendExited(new ExitedEvent { ExitCode = exitCode });
            _server!.SendTerminated(new TerminatedEvent());
        }

        return Task.CompletedTask;
    }

    // ---- where the program is ----

    public Task<ThreadsResponse> Handle(ThreadsArguments request, CancellationToken cancellationToken)
        => Task.FromResult(new ThreadsResponse { Threads = new Container<DapThread>(new DapThread { Id = ThreadId, Name = DebuggerMessages.ThreadMain }) });

    public async Task<StackTraceResponse> Handle(StackTraceArguments request, CancellationToken cancellationToken)
    {
        var stack = await debugging.StackAsync(cancellationToken);
        var all = new List<StackFrame>();
        lock (_sync)
        {
            _gosubFrames.Clear();
            _nonBasicFrames.Clear();
            foreach (var frame in stack.Frames)
            {
                all.Add(new StackFrame
                {
                    Id = frame.Id,
                    Name = frame.Handler is null ? frame.Procedure : string.Format(DebuggerMessages.FrameInHandler, frame.Procedure, frame.Handler),
                    Source = SourceOf(frame.Module),
                    Line = ToClientLine(frame.Line),
                    Column = ToClientColumn(frame.Character),
                });

                // a GoSub that was not returned from is a place the activation came to where it is from: a frame of its own, as a call is, which has the activation's variables.
                foreach (var returnLine in frame.ReturnLines)
                {
                    var id = FirstGoSubFrameId + _gosubFrames.Count;
                    _gosubFrames[id] = frame.Id;
                    all.Add(new StackFrame
                    {
                        Id = id,
                        Name = string.Format(DebuggerMessages.FrameGoSub, frame.Procedure),
                        Source = SourceOf(frame.Module),
                        Line = ToClientLine(returnLine),
                        Column = ToClientColumn(0),
                    });
                }

                // the handler of an event a server's object raised is called by no code of the program's: MS-VBA's Call Stack shows the place below it as <Non-Basic Code>.
                if (frame.BeginsAnEvent)
                {
                    var id = FirstNonBasicFrameId + _nonBasicFrames.Count;
                    _ = _nonBasicFrames.Add(id);
                    all.Add(new StackFrame
                    {
                        Id = id,
                        Name = DebuggerMessages.FrameNonBasicCode,
                        PresentationHint = StackFramePresentationHint.Label,
                    });
                }
            }
        }

        IEnumerable<StackFrame> frames = all.Skip((int)(request.StartFrame ?? 0));
        if (request.Levels is > 0)
        {
            frames = frames.Take((int)request.Levels.Value);
        }

        return new StackTraceResponse { StackFrames = new Container<StackFrame>(frames), TotalFrames = all.Count };
    }

    private bool IsNonBasic(long frameId)
    {
        lock (_sync)
        {
            return _nonBasicFrames.Contains((int)frameId);
        }
    }

    // a frame of the client is an activation of the platform, or a GoSub of one: the variables are those of the activation.
    private int ActivationOf(long frameId)
    {
        lock (_sync)
        {
            return _gosubFrames.TryGetValue((int)frameId, out var activation) ? activation : (int)frameId;
        }
    }

    public Task<ScopesResponse> Handle(ScopesArguments request, CancellationToken cancellationToken)
    {
        // the place of code that is not the program's has no variables.
        if (IsNonBasic(request.FrameId))
        {
            return Task.FromResult(new ScopesResponse { Scopes = new Container<Scope>() });
        }

        var frame = ActivationOf(request.FrameId);
        lock (_sync)
        {
            return Task.FromResult(new ScopesResponse
            {
                Scopes = new Container<Scope>(
                    new Scope { Name = DebuggerMessages.ScopeLocals, PresentationHint = "locals", VariablesReference = Reference(new VariableScope(frame, DebugVariableScope.Locals, 0)) },
                    new Scope { Name = DebuggerMessages.ScopeModule, VariablesReference = Reference(new VariableScope(frame, DebugVariableScope.Module, 0)) }),
            });
        }
    }

    // called with the lock held.
    private int Reference(VariableScope scope)
    {
        _references[++_nextReference] = scope;
        return _nextReference;
    }

    public async Task<VariablesResponse> Handle(VariablesArguments request, CancellationToken cancellationToken)
    {
        VariableScope? scope;
        lock (_sync)
        {
            _ = _references.TryGetValue((int)request.VariablesReference, out scope);
        }

        if (scope is null)
        {
            return new VariablesResponse { Variables = new Container<Variable>() };
        }

        var result = await debugging.VariablesAsync(scope.Frame, scope.Scope, scope.Reference, cancellationToken);
        IEnumerable<DebugVariable> variables = result.Variables;
        if (request.Start is > 0)
        {
            variables = variables.Skip((int)request.Start.Value);
        }

        if (request.Count is > 0)
        {
            variables = variables.Take((int)request.Count.Value);
        }

        lock (_sync)
        {
            return new VariablesResponse
            {
                Variables = new Container<Variable>(variables.Select(variable => new Variable
                {
                    Name = variable.Name,
                    Value = variable.Value,
                    Type = variable.Type,
                    VariablesReference = variable.Reference == 0 ? 0 : Reference(scope with { Reference = variable.Reference }),
                }).ToArray()),
            };
        }
    }

    public async Task<EvaluateResponse> Handle(EvaluateArguments request, CancellationToken cancellationToken)
    {
        if (request.FrameId is { } asked && IsNonBasic(asked))
        {
            throw Refusal(DebuggerMessages.FrameIsNotCode);
        }

        // in a session attached to, with nothing waiting, the debug console is a prompt: the statement is run, and what it shows - a form - raises the events
        // whose handlers stop here.
        bool atAPrompt;
        lock (_sync)
        {
            atAPrompt = _attached && !_waiting && request.Context == EvaluateArgumentsContext.Repl;
        }

        if (atAPrompt)
        {
            return await RunStatementAsync(request.Expression, cancellationToken);
        }

        var frame = ActivationOf(request.FrameId ?? 0);

        // the debug console is the immediate window: what is typed there is a statement, run in the frame, and nothing is shown that it does not print (?x, for Debug.Print x).
        // A watch or a hover is asked for a value, and is never run as a statement.
        var result = request.Context == EvaluateArgumentsContext.Repl
            ? await debugging.ExecuteAsync(frame, request.Expression, cancellationToken)
            : await debugging.EvaluateAsync(frame, request.Expression, cancellationToken);

        // what the expression printed is the debug console's, whichever way the value is asked for.
        foreach (var line in result.Output)
        {
            Say(line, OutputEventCategory.Console);
        }

        if (!result.Success)
        {
            throw Refusal(result.Error ?? DebuggerMessages.ExpressionHasNoValue);
        }

        lock (_sync)
        {
            return new EvaluateResponse
            {
                Result = result.Value,
                Type = result.Type,
                VariablesReference = result.Reference == 0 ? 0 : Reference(new VariableScope(frame, DebugVariableScope.Locals, result.Reference)),
            };
        }
    }

    // a statement that stops waits as a handler that stops does, and is told of as one; one that fails is refused with its error. What it prints is said as it
    // prints.
    private async Task<EvaluateResponse> RunStatementAsync(string text, CancellationToken token)
    {
        var result = await workspace.RunStatementAsync(text, token);
        await output.WaitForAsync(result.StreamedLines, TimeSpan.FromSeconds(2), token);
        foreach (var line in result.Output)
        {
            Say(line, OutputEventCategory.Console);
        }

        switch (result.Outcome)
        {
            case ExecutionOutcome.Completed or ExecutionOutcome.Halted:
                return new EvaluateResponse { Result = string.Empty };

            case ExecutionOutcome.Suspended:
                lock (_sync)
                {
                    _waiting = true;
                }

                Run(_ => Task.FromResult(result with { Output = [] }));
                return new EvaluateResponse { Result = string.Empty };

            default:
                throw Refusal(Describe(result));
        }
    }

    // ---- the point the program goes on from ----

    // a line is a target when the program could go on from it: the line of the first statement that begins on it or after it, in the procedure the program waits in,
    // as the host says of the code as it is saved. A line of another procedure or source is none.
    public async Task<GotoTargetsResponse> Handle(GotoTargetsArguments request, CancellationToken cancellationToken)
    {
        await _opened.Task.WaitAsync(cancellationToken);
        if (request.Source?.Path is not { } path || !workspace.TryGetFile(path, out var file))
        {
            return new GotoTargetsResponse { Targets = new Container<GotoTarget>() };
        }

        // the line is of the file: the module it is a line of is the block that holds it, or the file's own.
        var module = ModuleAt(file, ToLine(request.Line));

        DebugGotoResult peeked;
        await _going.WaitAsync(cancellationToken);
        try
        {
            await LoadSavedAsync(cancellationToken);
            peeked = await debugging.GotoAsync(module, ToLine(request.Line), peek: true, cancellationToken);
            await editStatus.CheckAsync(cancellationToken);
        }
        finally
        {
            _going.Release();
        }

        if (!peeked.Moved)
        {
            return new GotoTargetsResponse { Targets = new Container<GotoTarget>() };
        }

        lock (_sync)
        {
            var id = ++_nextGotoTarget;
            _gotoTargets[id] = new GotoPoint(module, peeked.Line);
            var line = ToClientLine(peeked.Line);
            return new GotoTargetsResponse
            {
                Targets = new Container<GotoTarget>(new GotoTarget
                {
                    Id = id,
                    Label = string.Format(DebuggerMessages.GotoTargetLine, line),
                    Line = line,
                    Column = peeked.Character >= 0 ? ToClientColumn(peeked.Character) : null,
                }),
            };
        }
    }

    public async Task<GotoResponse> Handle(GotoArguments request, CancellationToken cancellationToken)
    {
        GotoPoint? target;
        lock (_sync)
        {
            _ = _gotoTargets.TryGetValue(request.TargetId, out target);
        }

        if (target is null)
        {
            throw Refusal(DebuggerMessages.CannotGoOnFromThere);
        }

        // a point moved to is in the code as it is saved, which the host checks the edits against as it does when the program goes on: one request at a time.
        await _going.WaitAsync(cancellationToken);
        try
        {
            await LoadSavedAsync(cancellationToken);
            var moved = await debugging.GotoAsync(target.Module, target.Line, peek: false, cancellationToken);
            await editStatus.CheckAsync(cancellationToken);
            if (!moved.Moved)
            {
                throw Refusal(moved.Reason ?? DebuggerMessages.CannotGoOnFromThere);
            }

            // moving the point is not running: the program waits still, and its client is told where - and that what it showed of it is not so, when it waits
            // in code it did not wait in.
            bool edited;
            lock (_sync)
            {
                _references.Clear();
                _gotoTargets.Clear();
                (edited, _editedWhileWaiting) = (_editedWhileWaiting, false);
            }

            if (edited && _invalidatedSupported)
            {
                _server!.SendInvalidated(new InvalidatedEvent
                {
                    Areas = new Container<InvalidatedAreas>(InvalidatedAreas.Stacks, InvalidatedAreas.Variables),
                    ThreadId = ThreadId,
                });
            }

            _server!.SendStopped(new StoppedEvent { Reason = StoppedEventReason.Goto, ThreadId = ThreadId, AllThreadsStopped = true });
            return new GotoResponse();
        }
        finally
        {
            _going.Release();
        }
    }

    // ---- over ----

    public async Task<TerminateResponse> Handle(TerminateArguments request, CancellationToken cancellationToken)
    {
        // a program in a call outside it ends when the call returns: the request that runs it answers then, and the end is told as the end of any run is. One
        // that waited has no such request: its end is waited for until it comes, and told.
        if ((await debugging.TerminateAsync(wipe: true, cancellationToken)).Stopping)
        {
            Say(DebuggerMessages.StillStopping, OutputEventCategory.Console);
            bool asked;
            lock (_sync)
            {
                asked = _asked;
            }

            if (!asked)
            {
                Run(async token =>
                {
                    while ((await debugging.TerminateAsync(wipe: true, token)).Stopping)
                    {
                    }

                    await TerminateAsync(exitCode: 0);
                    return new ExecuteResult { Outcome = ExecutionOutcome.Halted };
                });
            }

            return new TerminateResponse();
        }

        // a program that is over has no edits it does not have.
        await editStatus.CheckAsync(cancellationToken);
        await TerminateAsync(exitCode: 0);
        return new TerminateResponse();
    }

    public async Task<DisconnectResponse> Handle(DisconnectArguments request, CancellationToken cancellationToken)
    {
        // a program the client started is not left behind it, unless it said so.
        if (request.TerminateDebuggee || !request.Restart)
        {
            _ = await debugging.TerminateAsync(wipe: true, cancellationToken);
        }

        _takesStops?.Dispose();
        await _lifetime.CancelAsync();
        _ = _closed.TrySetResult();
        return new DisconnectResponse();
    }

    // ---- output ----

    // a line of the client's output, which is said with its line ending: two things said one after the other are two lines.
    private void Say(string text, OutputEventCategory category, ExecuteResult? located = null)
    {
        if (_server is not { } server)
        {
            return;
        }

        var output = new OutputEvent { Category = category, Output = text + "\n" };
        if (located is { ErrorLine: >= 0 } && _module is not null && SourceOf(_module) is { } source)
        {
            output = output with { Source = source, Line = ToClientLine(located.ErrorLine) };
        }

        server.SendOutput(output);
    }
}
