using System.Globalization;
using System.IO.Abstractions;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.JsonRpc;
using RDCore.External;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Application;
using RDCore.Runtime.Execution.External.Extensions;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host.Handlers;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Runtime;
using RDCore.SDK.Workspace;
using RDCore.Symbols;

namespace RDCore.Runtime.Support.Host;

/// <summary>
/// The run sessions of the projects of the workspace (<c>rdcore/host/runSession/*</c>): each is a runtime session of its own, apart from the shell's
/// (<see cref="IEnvironmentSessionProvider.Session"/>), composed from its project as the shell's was from the project the host runs.
/// </summary>
/// <remarks>
/// <para>
/// A run session is given the code the language server defined in the session the host has of its project: the shell's for the project the host runs, the
/// analysis session (<see cref="IProjectAnalysisSessions"/>) for any other. Nothing runs in an analysis session: the code of a project it references comes
/// from the session the host has of that project (RD-VBAL §2.2.3.2).
/// </para>
/// <para>
/// A run session belongs to the session it was opened from: once the host composes that one again (a project reload), or lets go of it, the run session is
/// closed. One program runs on the host at a time, in the shell's session or in a run session.
/// </para>
/// </remarks>
/// <param name="shell">The shell's session, which run sessions are composed like.</param>
/// <param name="fileSystem">The file system the modules are read from.</param>
/// <param name="loggers">Where what a run session does is said.</param>
/// <param name="errorDetails">Where the details of a run's errors are recorded.</param>
/// <param name="librarySource">Where the referenced libraries are found; the platform's library folder when <see langword="null"/>.</param>
/// <param name="outside">What a program reaches outside the platform; the machine's when <see langword="null"/>.</param>
/// <param name="options">The workspace's settings; the defaults when <see langword="null"/>.</param>
/// <param name="analyses">The sessions of the projects the host does not run; when <see langword="null"/>, only the project it runs has run sessions.</param>
/// <param name="projects">Reads the files of the projects that a project the host does not run references.</param>
/// <param name="clock">What the runs are timed with; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
public sealed class RunSessions(
    IEnvironmentSessionProvider shell,
    IFileSystem fileSystem,
    ILoggerFactory loggers,
    IErrorDetailsRecorder errorDetails,
    ILibrarySource? librarySource = null,
    ExternalWorld? outside = null,
    IOptions<SdkAppOptions>? options = null,
    IProjectAnalysisSessions? analyses = null,
    IProjectFileLoader? projects = null,
    TimeProvider? clock = null) : IAsyncDisposable
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    // what the language server defined in each session, the shell's or an analysis one, kept with it: a session composed again starts with none.
    private readonly ConditionalWeakTable<IRuntimeSession, DefinitionLog> _definitions = [];

    private readonly ILogger _logger = loggers.CreateLogger<RunSessions>();
    private readonly Dictionary<string, RunSession> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private int _running;

    /// <summary>
    /// Records a definition the session of a project was given, which every run session that runs the project's code and is opened after it is given too: the
    /// latest of each key, in the place the first of that key came in.
    /// </summary>
    /// <param name="session">The shell's session, or the analysis session of a project the host does not run.</param>
    /// <param name="key">What the definition is the latest of: its module, its library and its phase.</param>
    /// <param name="request">The definition.</param>
    public void Defined(IRuntimeSession session, string key, DefineSymbolsParams request) => _definitions.GetOrCreateValue(session).Defined(key, request);

    /// <summary>
    /// Records that the session of a project let go of a module of it: a run session opened after it has none of it.
    /// </summary>
    /// <param name="session">The shell's session, or the analysis session of a project the host does not run.</param>
    /// <param name="moduleName">The module's name.</param>
    public void Discarded(IRuntimeSession session, string moduleName)
    {
        if (_definitions.TryGetValue(session, out var log))
        {
            log.Discarded(moduleName);
        }
    }

    /// <summary>
    /// Opens a run session of a project of the workspace: the one the host runs, or one it analyzes.
    /// </summary>
    /// <remarks>
    /// A project the host does not run whose references do not name one project of the workspace each is opened all the same: every procedure asked of its
    /// session is refused, with the reason, and the other projects of a run are not kept from running.
    /// </remarks>
    /// <param name="projectUri">The project, as a client names it.</param>
    /// <param name="token">The cancellation of the request.</param>
    /// <returns>The run session's identifier.</returns>
    /// <exception cref="RpcErrorException"><see cref="RDCoreComponentErrors.ProjectNotLoaded"/>: the host has no session of the project.</exception>
    public async Task<string> OpenAsync(Uri projectUri, CancellationToken token)
    {
        await CloseStaleAsync();
        if (shell.Composed is not { } composed || LoadedAt(RootOf(projectUri)) is not { } project)
        {
            throw Refused(RDCoreComponentErrors.ProjectNotLoaded, Verbose(Resources.Host_ProjectNotLoaded, projectUri));
        }

        var provider = new EnvironmentSessionProvider(
            composed.Environment, fileSystem, loggers.CreateLogger<EnvironmentSessionProvider>(), librarySource, outside, options: options);
        string? refusal = null;
        try
        {
            IReadOnlyList<ReferencedCode> referenced = [];
            if (!project.IsShells)
            {
                (referenced, refusal) = await ReferencedByAsync(project, composed.Environment.Language, token);
            }

            provider.Compose(project.Project, project.Root,
                project.IsShells ? composed.ReferencedProjects : [.. referenced.Select(each => new ReferencedProject(each.Name, each.Project))]);
            if (!project.IsShells)
            {
                // the session is composed in the language of the project the host runs. This one's screen is in its own unit, as when rdc run runs it: the
                // language its file says, or the workspace's where the other project's file does not say one.
                var language = SupportedLanguages.OfProject(project.Project)
                    ?? (SupportedLanguages.OfProject(composed.Project) is null ? composed.Environment.Language : SupportedLanguages.RDVBA);
                SessionScreen.Measures(provider.Session, project.Project.ScreenUnitIn(language));
            }

            // the code is defined as the language server defined it in the session of its project, by the handler that defined it there.
            var define = new DefineSymbolsHandler(
                provider,
                new ProjectAnalysisSessions(composed.Environment, fileSystem, loggers.CreateLogger<ProjectAnalysisSessions>(), librarySource, options),
                errorDetails,
                loggers.CreateLogger<DefineSymbolsHandler>());
            var own = _definitions.GetOrCreateValue(project.Session).InOrder();
            foreach (var request in project.IsShells ? own : refusal is not null ? [] : WithReferenced(project.Root, own, referenced))
            {
                _ = await define.Handle(request, token);
            }

            _ = SessionRunReports.Collect(provider.Session);
        }
        catch
        {
            await provider.DisposeAsync(errorDetails);
            throw;
        }

        var id = Guid.NewGuid().ToString("N");
        lock (_lock)
        {
            _sessions[id] = new RunSession(project.Root, project.Session, provider, refusal, _clock);
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("🧪 Run session {id} opened for {project}.", id, project.Project.Name);
        }

        return id;
    }

    // a project the host has a session of: its root, that session, and what the session was composed from.
    private sealed record class LoadedProject(Uri Root, IRuntimeSession Session, RDCoreProject Project, bool IsShells);

    // the project at a root, as the host has it now; none when the host has no session of it, or only the one of a document no project lists.
    private LoadedProject? LoadedAt(Uri root)
        => shell.Composed is { } composed && SymbolUri.SameRoot(root, composed.WorkspaceRoot)
                ? new LoadedProject(composed.WorkspaceRoot, shell.Session, composed.Project, IsShells: true)
            : analyses is not null && analyses.TryGet(root, out var analysis) && analysis.Project is { } project
                ? new LoadedProject(analysis.Root, analysis.Session, project, IsShells: false)
            : null;

    // a project that a project references, at any depth: its name and its precedence, as the reference gives them, and what was defined of it.
    private sealed record class ReferencedCode(string Name, int Priority, RDCoreProject Project, IReadOnlyList<DefineSymbolsParams> Definitions);

    // RD-VBAL §2.2.3.2: the projects a project the host does not run references, at any depth, or why its references are refused, as rdc run refuses them.
    private async Task<(IReadOnlyList<ReferencedCode> Referenced, string? Refusal)> ReferencedByAsync(
        LoadedProject project, SupportedLanguage language, CancellationToken token)
    {
        if (projects is null)
        {
            return ([], null);
        }

        IReadOnlyList<ReferencedNode> nodes;
        try
        {
            nodes = ReferencedNode.AtAnyDepth(await ProjectReferenceTree.ReferencedTreeAsync(
                fileSystem, projects, SymbolUri.FolderOf(project.Root), project.Project, token));
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "⚠️ The projects that {project} references could not be read; its procedures are refused.", project.Project.Name);
            return ([], exception.Message);
        }

        // the precedence of a project is that of the first reference that names it: the project's own, then those of each project it references.
        var referencing = nodes.Select(node => node.Project).Prepend(project.Project).ToArray();
        var referenced = new List<ReferencedCode>();
        foreach (var node in nodes)
        {
            var loaded = LoadedAt(SymbolUri.Root(node.Root));
            if (loaded is null)
            {
                _logger.LogWarning("⚠️ {project} references {referenced}, which the host has no code of.", project.Project.Name, node.Name);
            }

            var by = referencing.First(each => each.ProjectReferences.Any(
                reference => string.Equals(reference.Name, node.Name, StringComparison.OrdinalIgnoreCase)));
            var priority = LibrarySymbolProvider.ReferencePriorities(by, language)
                .First(reference => string.Equals(reference.Name, node.Name, StringComparison.OrdinalIgnoreCase)).Priority;
            referenced.Add(new ReferencedCode(node.Name, priority, loaded?.Project ?? node.Project,
                loaded is null ? [] : _definitions.GetOrCreateValue(loaded.Session).OfProject()));
        }

        return (referenced, null);
    }

    // the definitions of a project and of the projects it references, in the order SessionDefinitions.Of sends a session: every type, then every
    // declaration, then all the code. Those of a referenced project are what the language server defined in that project's own session, named as the
    // project's at the precedence of the reference, as SessionDefinition.ToRequest makes them: its types are sent with every module, as a class is a type
    // itself, and its directives are not, as its own constants chose its branches.
    private static IEnumerable<DefineSymbolsParams> WithReferenced(
        Uri root, IReadOnlyList<DefineSymbolsParams> own, IReadOnlyList<ReferencedCode> referenced)
    {
        var theirs = referenced.SelectMany(project => project.Definitions.Where(request => !request.DeclareTypesOnly).Select(request => request with
        {
            WorkspaceRoot = root,
            Library = project.Name,
            LibraryPriority = project.Priority,
            PrecompilerTriviaJson = string.Empty,
        })).ToArray();
        var declarations = theirs.Where(request => !request.CodeOnly).ToArray();
        return
        [
            .. declarations.Select(request => request with { DeclareTypesOnly = true }),
            .. own.Where(request => request.DeclareTypesOnly),
            .. declarations,
            .. own.Where(request => !request.DeclareTypesOnly && !request.CodeOnly),
            .. own.Where(request => request.CodeOnly),
            .. theirs.Where(request => request.CodeOnly),
        ];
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
    public Task<HostRunSessionExecuteResult> ExecuteAsync(HostRunSessionExecuteParams request, CancellationToken token)
        => InSessionAsync(request.SessionId, run => run.ExecuteAsync(request, errorDetails, token));

    /// <summary>
    /// Evaluates constant expressions in a run session, as if they were written in the declarations section of a module of its project
    /// (<strong>MS-VBAL §5.6.16.1</strong>).
    /// </summary>
    /// <param name="request">The run session, the module, the expressions and the type their values are Let-coerced to.</param>
    /// <param name="token">The cancellation of the request.</param>
    /// <returns>One answer for each expression, in their order; none when the project does not run or has no such module.</returns>
    /// <exception cref="RpcErrorException">The request is refused as a run is (<see cref="ExecuteAsync"/>).</exception>
    public Task<HostRunSessionConstantValuesResult> ConstantValuesAsync(HostRunSessionConstantValuesParams request, CancellationToken token)
        => InSessionAsync(request.SessionId, run => Task.FromResult(run.ConstantValues(request, errorDetails, _logger, token)));

    // what is asked of a run session, while nothing else runs on the host.
    private async Task<T> InSessionAsync<T>(string id, Func<RunSession, Task<T>> ask)
    {
        await CloseStaleAsync();
        RunSession? run;
        lock (_lock)
        {
            _ = _sessions.TryGetValue(id, out run);
        }

        if (run is null)
        {
            throw Refused(RDCoreComponentErrors.UnknownSession, Verbose(Resources.Host_RunSessionNotOpen, id));
        }

        if ((shell.IsComposed && shell.Execution.State is ProgramState.Running) || Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            throw Refused(RDCoreComponentErrors.HostBusy, Resources.Host_AProgramIsRunning);
        }

        try
        {
            return await ask(run);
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
    /// The close protocol has no place for what a <c>Terminate</c> prints: only how many lines there were is logged. A session closed while a program runs
    /// in it runs no <c>Terminate</c>, as a reset during a run runs none, and is let go of all the same.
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
    private async Task LetGoOfAsync(RunSession run) => await run.Provider.DisposeAsync(errorDetails);

    // the run sessions opened from a session that the host has replaced or let go of.
    private async Task CloseStaleAsync()
    {
        var stale = new List<RunSession>();
        lock (_lock)
        {
            foreach (var (id, run) in _sessions.Where(pair => !ReferenceEquals(pair.Value.From, LoadedAt(pair.Value.Root)?.Session)).ToArray())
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
    // folder's path). A folder names the project it holds. The path is read as every root's is, however the client escapes it.
    private static Uri RootOf(Uri projectUri)
    {
        var path = SymbolUri.FolderOf(projectUri);
        return SymbolUri.Root(path.EndsWith(".rdproj", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(path) is { Length: > 0 } folder
            ? folder
            : path);
    }

    private static RpcErrorException Refused(int code, string message) => new(code, error: null!, message);

    private static string Verbose(string format, params object[] arguments) => string.Format(CultureInfo.CurrentCulture, format, arguments);

    // the definitions of a session, in the order they came in: a definition made again replaces the one of its key where that one was, so that the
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

        // the definitions of the session's own project: neither those of the projects it references, nor those of a module a client supplied itself.
        public IReadOnlyList<DefineSymbolsParams> OfProject()
        {
            var own = InOrder().Where(request => request.Library is null).ToArray();
            var supplied = own.Where(request => request.SessionModule).Select(request => request.ModuleName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return [.. own.Where(request => !supplied.Contains(request.ModuleName))];
        }
    }

    // refusal: why no procedure of the session runs, when the project's references are refused.
    private sealed class RunSession(Uri root, IRuntimeSession from, EnvironmentSessionProvider provider, string? refusal, TimeProvider clock)
    {
        public Uri Root { get; } = root;

        public IRuntimeSession From { get; } = from;

        public EnvironmentSessionProvider Provider { get; } = provider;

        // a procedure of a standard module, run unattended with the arguments coerced to its parameters as a call's are (MS-VBAL §5.3.1.11: an object is
        // Set-coerced). An error nothing handles ends only the procedure, and the session is kept: the runner is its caller. An End, or a cancellation of the
        // request, resets the session.
        public async Task<HostRunSessionExecuteResult> ExecuteAsync(
            HostRunSessionExecuteParams request, IErrorDetailsRecorder errorDetails, CancellationToken token)
        {
            var session = Provider.Session;
            var reports = SessionRunReports.Collect(session);
            _ = reports.Take();
            if (refusal is not null)
            {
                return Answer(new ExecuteResult { Outcome = ExecutionOutcome.SyntaxError, Diagnostics = [refusal] }, reports, reset: false);
            }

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
            var started = clock.GetTimestamp();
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
            var duration = (long)clock.GetElapsedTime(started).TotalMilliseconds;

            // a cancelled run is ended as an End ends one: what it left half done is not the next procedure's to start from.
            if (result.Outcome is ExecutionOutcome.Interrupted)
            {
                SessionWipe.End(session);
                result = result with { Outcome = ExecutionOutcome.Halted };
            }

            return Answer(result, reports, reset: result.Outcome is ExecutionOutcome.Halted) with { DurationMilliseconds = duration };
        }

        // none when no procedure of the project runs, for the reasons ExecuteAsync gives: the answer to a run says which.
        public HostRunSessionConstantValuesResult ConstantValues(
            HostRunSessionConstantValuesParams request, IErrorDetailsRecorder errorDetails, ILogger logger, CancellationToken token)
        {
            var session = Provider.Session;
            if (refusal is not null || !session.Symbols.TryGetModule(request.ModuleName, out var module) || HeldDefinitions.FailedToLoad(session).Count > 0)
            {
                return new();
            }

            VBType? type = null;
            if (request.DeclaredType is { } name && !IntrinsicVBTypes.TryResolve(name, session.Environment.Is64Bit, out type))
            {
                throw new ArgumentException($"'{name}' is not the name of an intrinsic type.");
            }

            var expressions = RuntimeExecutionPipeline.Create(session, Provider.Image, errorDetails, token, outside: Provider.Outside).Expressions;
            return new()
            {
                Values = [.. request.Expressions.Unwrap<IReadOnlyList<ExpressionNode>>().Select(
                    expression => AnswerOf(expressions.EvaluateConstant(session, module, expression, type), module, logger))],
            };
        }

        // what a constant expression came to; with neither a value nor an error, it is not one. An evaluation that ends in neither is a gap of the platform.
        private static RunConstantValue AnswerOf(RuntimeSemanticsEvaluationResult? result, VBModuleSymbol module, ILogger logger)
        {
            var answer = new RunConstantValue
            {
                Value = result is { IsSuccess: true, Result: { } value } ? value.ToRunValue() : null,
                ErrorNumber = result?.ErrorInfo?.ErrorId,
            };
            if (result is not null && answer is { Value: null, ErrorNumber: null })
            {
                logger.LogWarning("⚠️ A constant expression of {module} has no value.", module.Name);
            }

            return answer;
        }

        // the arguments in the order of the parameters, each coerced to its parameter's declared type (MS-VBAL §5.3.1.11): Set-coerced to a class or Object,
        // and to a Variant when it is an object, else Let-coerced. An omitted Optional parameter is given what an omitted argument is, and a ParamArray none.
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

                    var coerced = pipeline.Expressions.CoerceGiven(session, value, parameter.ResolvedType, at);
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
