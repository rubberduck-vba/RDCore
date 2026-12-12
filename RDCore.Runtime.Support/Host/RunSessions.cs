using System.Globalization;
using System.IO.Abstractions;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.JsonRpc;
using RDCore.External;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Extensions;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Semantics;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Runtime;

namespace RDCore.Runtime.Support.Host;

/// <summary>
/// The run sessions of the project the environment host runs (<c>rdcore/host/runSession/*</c>): each is a runtime session of its own, apart from the shell's
/// (<see cref="IEnvironmentSessionProvider.Session"/>), composed from the project as the shell's was and given the code the language server defined in the
/// shell's, in the order it came in.
/// </summary>
/// <remarks>
/// A run session belongs to the shell's session it was opened from: once the shell's is composed again (a project reload), every run session is closed. One
/// program runs on the host at a time, in the shell's session or in a run session.
/// </remarks>
/// <param name="shell">The shell's session, which run sessions are composed like.</param>
/// <param name="environment">The environment the host runs in, which the analysis sessions of the projects it does not run are composed in.</param>
/// <param name="fileSystem">The file system the modules are read from.</param>
/// <param name="loggers">Where what a run session does is said.</param>
/// <param name="errorDetails">Where the details of a run's errors are recorded.</param>
/// <param name="librarySource">Where the referenced libraries are found; the platform's library folder when <see langword="null"/>.</param>
/// <param name="outside">What a program reaches outside the platform; the machine's when <see langword="null"/>.</param>
/// <param name="options">The workspace's settings; the defaults when <see langword="null"/>.</param>
public sealed class RunSessions(
    IEnvironmentSessionProvider shell,
    RuntimeEnvironmentProfile environment,
    IFileSystem fileSystem,
    ILoggerFactory loggers,
    IErrorDetailsRecorder errorDetails,
    ILibrarySource? librarySource = null,
    ExternalWorld? outside = null,
    IOptions<SdkAppOptions>? options = null) : IAsyncDisposable
{
    // what the language server defined in each shell's session, kept with it: a session composed again starts with none.
    private readonly ConditionalWeakTable<IRuntimeSession, DefinitionLog> _definitions = [];

    private readonly ILogger _logger = loggers.CreateLogger<RunSessions>();
    private readonly Dictionary<string, RunSession> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private int _running;

    /// <summary>
    /// Records a definition the shell's session was given, which every run session opened after it is given too: the latest of each key, in the place the
    /// first of that key came in.
    /// </summary>
    /// <param name="session">The shell's session.</param>
    /// <param name="key">What the definition is the latest of: its module, its library and its phase.</param>
    /// <param name="request">The definition.</param>
    public void Defined(IRuntimeSession session, string key, DefineSymbolsParams request) => _definitions.GetOrCreateValue(session).Defined(key, request);

    /// <summary>
    /// Records that the shell's session let go of a module of its project: a run session opened after it has none of it.
    /// </summary>
    /// <param name="session">The shell's session.</param>
    /// <param name="moduleName">The module's name.</param>
    public void Discarded(IRuntimeSession session, string moduleName)
    {
        if (_definitions.TryGetValue(session, out var log))
        {
            log.Discarded(moduleName);
        }
    }

    /// <summary>
    /// Opens a run session of the project the host runs.
    /// </summary>
    /// <param name="projectUri">The project, as a client names it.</param>
    /// <param name="token">The cancellation of the request.</param>
    /// <returns>The run session's identifier.</returns>
    /// <exception cref="RpcErrorException"><see cref="RDCoreComponentErrors.ProjectNotLoaded"/>: the host runs no project, or another.</exception>
    public async Task<string> OpenAsync(Uri projectUri, CancellationToken token)
    {
        await CloseStaleAsync();
        if (!shell.IsComposed || shell.Composed is not { } composed
            || !SymbolUri.SameRoot(RootOf(projectUri), composed.WorkspaceRoot))
        {
            throw Refused(RDCoreComponentErrors.ProjectNotLoaded, Verbose(Resources.Host_ProjectNotLoaded, projectUri));
        }

        var from = shell.Session;
        var provider = new EnvironmentSessionProvider(
            composed.Environment, fileSystem, loggers.CreateLogger<EnvironmentSessionProvider>(), librarySource, outside, options: options);
        try
        {
            provider.Compose(composed.Project, composed.WorkspaceRoot, composed.ReferencedProjects);

            // the code is defined as the language server defined it in the shell's session, by the handler that defined it there.
            var define = new DefineSymbolsHandler(
                provider,
                new ProjectAnalysisSessions(environment, fileSystem, loggers.CreateLogger<ProjectAnalysisSessions>(), librarySource, options),
                errorDetails,
                loggers.CreateLogger<DefineSymbolsHandler>());
            foreach (var request in _definitions.GetOrCreateValue(from).InOrder())
            {
                _ = await define.Handle(request, token);
            }

            _ = SessionRunReports.Collect(provider.Session);
        }
        catch
        {
            _ = await provider.DisposeAsync(errorDetails);
            throw;
        }

        var id = Guid.NewGuid().ToString("N");
        lock (_lock)
        {
            _sessions[id] = new RunSession(from, provider);
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("🧪 Run session {id} opened for {project}.", id, composed.Project.Name);
        }

        return id;
    }

    /// <summary>
    /// Runs a procedure of a run session's project in the run session, unattended.
    /// </summary>
    /// <param name="request">The run session, the procedure and its arguments.</param>
    /// <param name="token">The cancellation of the request, which ends the run and resets the session.</param>
    /// <returns>How the run ended, what the libraries of extensions reported during it, and whether the session was reset.</returns>
    /// <exception cref="RpcErrorException">
    /// <see cref="RDCoreComponentErrors.UnknownSession"/>: the session is closed or was never opened. <see cref="RDCoreComponentErrors.HostBusy"/>: a
    /// program runs in the shell's session or in another run session.
    /// </exception>
    public async Task<HostRunSessionExecuteResult> ExecuteAsync(HostRunSessionExecuteParams request, CancellationToken token)
    {
        await CloseStaleAsync();
        RunSession? run;
        lock (_lock)
        {
            _ = _sessions.TryGetValue(request.SessionId, out run);
        }

        if (run is null)
        {
            throw Refused(RDCoreComponentErrors.UnknownSession, Verbose(Resources.Host_RunSessionNotOpen, request.SessionId));
        }

        if ((shell.IsComposed && shell.Execution.State is ProgramState.Running) || Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            throw Refused(RDCoreComponentErrors.HostBusy, Resources.Host_AProgramIsRunning);
        }

        try
        {
            return await run.ExecuteAsync(request, errorDetails, token);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>
    /// Closes a run session, and releases what it holds: the objects its module variables hold run their <c>Terminate</c>.
    /// </summary>
    /// <param name="id">The run session's identifier.</param>
    /// <returns>Whether the session was open.</returns>
    /// <remarks>
    /// What a <c>Terminate</c> prints is logged: the close protocol has no place for it. A session closed while a program runs in it runs no
    /// <c>Terminate</c>, as a reset during a run runs none, and is let go of all the same.
    /// </remarks>
    public async Task<bool> CloseAsync(string id)
    {
        await CloseStaleAsync();
        RunSession? run;
        lock (_lock)
        {
            if (!_sessions.Remove(id, out run))
            {
                return false;
            }
        }

        await LetGoOfAsync(run);
        return true;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        RunSession[] all;
        lock (_lock)
        {
            all = [.. _sessions.Values];
            _sessions.Clear();
        }

        foreach (var run in all)
        {
            await LetGoOfAsync(run);
        }
    }

    // a run session is let go of as a machine is (EnvironmentSessionProvider.DisposeAsync): its objects are terminated while it can still run code.
    private async Task LetGoOfAsync(RunSession run)
    {
        if (await run.Provider.DisposeAsync(errorDetails) is { Output.Count: > 0 } released && _logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("🧪 A run session was closed; its objects printed: {output}", string.Join(" | ", released.Output));
        }
    }

    // the run sessions of a shell's session that a reload replaced.
    private async Task CloseStaleAsync()
    {
        var current = shell.IsComposed ? shell.Session : null;
        var stale = new List<RunSession>();
        lock (_lock)
        {
            foreach (var (id, run) in _sessions.Where(pair => !ReferenceEquals(pair.Value.From, current)).ToArray())
            {
                _ = _sessions.Remove(id);
                stale.Add(run);
            }
        }

        foreach (var run in stale)
        {
            await LetGoOfAsync(run);
        }
    }

    // the root of the project a client names by its project file: the folder that holds the .rdproj, as the host composes it under (SymbolUri.Root of the
    // folder's path). A folder names the project it holds.
    private static Uri RootOf(Uri projectUri)
        => SymbolUri.Root(projectUri.IsAbsoluteUri && projectUri.IsFile
            && projectUri.AbsolutePath.EndsWith(".rdproj", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(projectUri.LocalPath) is { Length: > 0 } folder
                ? folder
                : SymbolUri.FolderOf(projectUri));

    private static RpcErrorException Refused(int code, string message) => new(code, error: null!, message);

    private static string Verbose(string format, params object[] arguments) => string.Format(CultureInfo.CurrentCulture, format, arguments);

    // the definitions of a shell's session, in the order they came in: a definition made again replaces the one of its key where that one was, so that the
    // types, the symbols and the code of every module are still defined phase after phase.
    private sealed class DefinitionLog
    {
        private readonly List<(string Key, DefineSymbolsParams Request)> _entries = [];
        private readonly Lock _lock = new();

        public void Defined(string key, DefineSymbolsParams request)
        {
            lock (_lock)
            {
                var index = _entries.FindIndex(entry => entry.Key == key);
                if (index < 0)
                {
                    _entries.Add((key, request));
                }
                else
                {
                    _entries[index] = (key, request);
                }
            }
        }

        public void Discarded(string moduleName)
        {
            lock (_lock)
            {
                _ = _entries.RemoveAll(entry => entry.Request.Library is null
                    && string.Equals(entry.Request.ModuleName, moduleName, StringComparison.OrdinalIgnoreCase));
            }
        }

        public IReadOnlyList<DefineSymbolsParams> InOrder()
        {
            lock (_lock)
            {
                return [.. _entries.Select(entry => entry.Request)];
            }
        }
    }

    private sealed class RunSession(IRuntimeSession from, EnvironmentSessionProvider provider)
    {
        public IRuntimeSession From { get; } = from;

        public EnvironmentSessionProvider Provider { get; } = provider;

        // a procedure of a standard module, run unattended with the arguments Let-coerced to its parameters (MS-VBAL §5.5.1.2). An error nothing handles
        // ends only the procedure, and the session is kept: the runner is its caller. An End, or a cancellation of the request, resets the session.
        public async Task<HostRunSessionExecuteResult> ExecuteAsync(
            HostRunSessionExecuteParams request, IErrorDetailsRecorder errorDetails, CancellationToken token)
        {
            var session = Provider.Session;
            var reports = SessionRunReports.Collect(session);
            _ = reports.Take();
            if (request.Fakes is { Rows.Count: > 0 })
            {
                return Answer(new ExecuteResult { Outcome = ExecutionOutcome.Refused, ErrorMessage = Resources.Host_FakesNotApplied }, reports, reset: false);
            }

            if (!session.Symbols.TryGetModule(request.ModuleName, out var module) || module is not VBStandardModuleSymbol)
            {
                return Answer(NotFound(Verbose(Resources.Host_NoSuchModule, request.ModuleName)), reports, reset: false);
            }

            // a name the module's scope resolves to another module's procedure is not a procedure of the module.
            if (!session.Symbols.TryResolveValue(request.EntryPoint, module, out var entry) || entry is not VBTypeMemberSymbol procedure
                || !string.Equals(SymbolUri.ModuleNameOf(procedure.Uri), module.Name, StringComparison.OrdinalIgnoreCase))
            {
                return Answer(NotFound(Verbose(Resources.Host_NoSuchProcedure, module.Name, request.EntryPoint)), reports, reset: false);
            }

            // MS-VBAL §5.3.1.1: a Private procedure is accessible only within its module, and the runner calls from outside it (a procedure without a scope
            // is public).
            if (procedure.AccessModifier is AccessModifier.Private)
            {
                return Answer(new ExecuteResult
                {
                    Outcome = ExecutionOutcome.Refused,
                    ErrorMessage = Verbose(Resources.Host_ProcedureNotPublic, module.Name, procedure.Name),
                }, reports, reset: false);
            }

            // a module that failed to load has none of its code: the run is refused, as a run in the shell's session is.
            if (HeldDefinitions.FailedToLoad(session) is { Count: > 0 } failed)
            {
                return Answer(new ExecuteResult { Outcome = ExecutionOutcome.SyntaxError, Diagnostics = [.. failed] }, reports, reset: false);
            }

            var pipeline = RuntimeExecutionPipeline.Create(session, Provider.Image, errorDetails, token, outside: Provider.Outside);
            var result = await Provider.Execution.InvokeAsync(pipeline, procedure, (running, calls) =>
            {
                var (bound, refusal) = Bind(running, pipeline, procedure, request.Arguments);
                if (refusal is not null)
                {
                    return refusal;
                }

                _ = calls.TryCall(running, procedure, bound!, out _);
                return null;
            }, token, keepsSession: true);

            // a cancelled run is ended as an End ends one: what it left half done is not the next procedure's to start from.
            if (result.Outcome is ExecutionOutcome.Interrupted)
            {
                SessionWipe.End(session);
                result = result with { Outcome = ExecutionOutcome.Halted };
            }

            return Answer(result, reports, reset: result.Outcome is ExecutionOutcome.Halted);
        }

        // the arguments in the order of the parameters, each Let-coerced to its parameter's declared type; an omitted Optional parameter is given what an
        // omitted argument is, and a ParamArray none.
        private static (IRuntimeValue[]? Bound, IVBRaisableError? Refusal) Bind(
            IRuntimeSession session, RuntimeExecutionPipeline pipeline, VBTypeMemberSymbol procedure, IReadOnlyList<RunValue> arguments)
        {
            var parameters = MemberParameters.Of(procedure);
            var takes = parameters.Count(parameter => parameter is not ParamArrayParameterSymbol);
            if (arguments.Count > takes)
            {
                return (null, Refused(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment,
                    Verbose(Resources.Host_TooManyArguments_Verbose, procedure.Name, takes, arguments.Count)));
            }

            var at = new SourceLocation(procedure.Uri, SourceRange.Empty);
            var bound = new IRuntimeValue[parameters.Length];
            for (var index = 0; index < parameters.Length; index++)
            {
                var parameter = parameters[index];
                if (parameter is ParamArrayParameterSymbol)
                {
                    bound[index] = RuntimeProcedureInvoker.EmptyParamArray();
                }
                else if (index < arguments.Count)
                {
                    if (ValueOf(arguments[index]) is not { } value)
                    {
                        return (null, Refused(VBRuntimeErrorId.TypeMismatch,
                            Verbose(Resources.Host_ArgumentNotAValue_Verbose, parameter.Name, arguments[index].TypeName)));
                    }

                    var coerced = ValueLetCoercion.Coerce(pipeline.LetCoercion, session, value, parameter.ResolvedType, at);
                    if (coerced is not { IsSuccess: true, Result: { } result })
                    {
                        return (null, coerced.ErrorInfo ?? Refused(VBRuntimeErrorId.TypeMismatch,
                            Verbose(Resources.Host_ArgumentNotAValue_Verbose, parameter.Name, arguments[index].TypeName)));
                    }

                    bound[index] = result.RuntimeValue;
                }
                else if (parameter.IsOptional && pipeline.Expressions.OmittedArgument(session, parameter) is { IsSuccess: true, Result: { } omitted })
                {
                    bound[index] = omitted.RuntimeValue;
                }
                else
                {
                    return (null, Refused(VBRuntimeErrorId.ArgumentNotOptional,
                        Verbose(Resources.Host_ArgumentNotOptional_Verbose, parameter.Name, procedure.Name)));
                }
            }

            return (bound, null);
        }

        // a value as it travels (RunValues.ToTypedValue); null for one that does not, or whose text is not of its type.
        private static VBTypedValue? ValueOf(RunValue argument)
        {
            try
            {
                return argument.ToTypedValue();
            }
            catch (Exception exception) when (exception is FormatException or OverflowException)
            {
                return null;
            }
        }

        // the run's answer as the wire carries it, with what the libraries reported during it.
        private static HostRunSessionExecuteResult Answer(ExecuteResult result, SessionRunReports reports, bool reset)
            => PlatformJson.Deserialize<HostRunSessionExecuteResult>(PlatformJson.Serialize(result))! with
            {
                Reports = reports.Take(),
                SessionReset = reset,
            };

        private static ExecuteResult NotFound(string reason) => new() { Outcome = ExecutionOutcome.NotFound, ErrorMessage = reason };

        private static VBRuntimeErrorInfo Refused(VBRuntimeErrorId id, string verbose) => VBRuntimeErrorInfo.For(id, default, verbose);
    }
}
