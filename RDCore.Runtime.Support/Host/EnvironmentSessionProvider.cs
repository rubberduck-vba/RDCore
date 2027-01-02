using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host.Symbols;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Application;
using RDCore.External;
using RDCore.External.Native;
using RDCore.External.Settings;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using System.IO.Abstractions;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Runtime;

namespace RDCore.Runtime.Support.Host;

/// <summary>
/// What a session was composed from (<see cref="IEnvironmentSessionProvider.Composed"/>).
/// </summary>
/// <param name="Project">The <c>.rdproj</c> project structure.</param>
/// <param name="WorkspaceRoot">The root the project's modules are relative to, and addressed under.</param>
/// <param name="Environment">The environment the session runs in, in the language it was composed in.</param>
public sealed record class ComposedProject(RDCoreProject Project, Uri WorkspaceRoot, RuntimeEnvironmentProfile Environment)
{
    /// <summary>
    /// The projects of the workspace the project references, whose libraries the session holds for their code.
    /// </summary>
    public IReadOnlyList<ReferencedProject> ReferencedProjects { get; init; } = [];

    /// <summary>
    /// The libraries the session holds: the ones the project references, then the ones only a referenced project references.
    /// </summary>
    public IReadOnlyList<LibraryDescription> Libraries { get; init; } = [];
}

/// <summary>
/// Owns the environment host's single <see cref="IRuntimeSession"/>. The session is composed once,
/// when the language server sends the LSP <c>initialize</c> carrying the workspace root, from the
/// <c>.rdproj</c> project structure and its precompiler constants. Member symbols are added
/// afterwards, as the language server sends their descriptors over <c>rdcore/host/symbols/define</c>.
/// </summary>
/// <remarks>
/// Registered as a singleton in the outer host container so the app can compose it on
/// <c>initialize</c>, and bridged into the language-server handler container so the
/// <c>rdcore/host/symbols/define</c> handler resolves the same instance.
/// </remarks>
public interface IEnvironmentSessionProvider
{
    /// <summary>
    /// Whether <see cref="Compose"/> has run and <see cref="Session"/> is available.
    /// </summary>
    bool IsComposed { get; }

    /// <summary>
    /// The name of the project the session was composed from; an empty string before <see cref="Compose"/>
    /// has run, or when the project declares no name.
    /// </summary>
    string ProjectName { get; }

    /// <summary>
    /// The root the session was composed under, which its modules are addressed under; <see langword="null"/> before <see cref="Compose"/> has run.
    /// </summary>
    Uri? WorkspaceRoot { get; }

    /// <summary>
    /// The project the session was composed from, the root it was composed under, and the environment it was composed for; <see langword="null"/> before
    /// <see cref="Compose"/> has run. What a run session is composed from (<see cref="RunSessions"/>).
    /// </summary>
    ComposedProject? Composed { get; }

    /// <summary>
    /// The current directory the composed session started in: its workspace root, or the environment host's directory when the session does not start
    /// in its workspace; <see langword="null"/> before <see cref="Compose"/> has run, or when the directory could not be read.
    /// </summary>
    string? StartingDirectory { get; }

    /// <summary>
    /// The number of modules the project the session was composed from declares; <c>0</c> before
    /// <see cref="Compose"/> has run.
    /// </summary>
    int ModuleCount { get; }

    /// <summary>
    /// The session's output channel, routed: each run points it at its own buffer for the duration,
    /// so the output of one run never reaches the caller of another.
    /// </summary>
    RuntimeOutputRouter Output { get; }

    /// <summary>
    /// Where the lines of a program run with streamed output are said as they are printed: the lines, and how many lines have been said in all. Whoever owns the
    /// connection to the language server sets it; a program that asks for its output to be streamed when there is nowhere to say it has it in the answers, as any other.
    /// </summary>
    Action<IReadOnlyList<string>, long>? OutputStreamed { get; set; }

    /// <summary>
    /// Where the dialogs a program opens are asked to be answered: the language server, which asks its client. Whoever owns the connection to the language server
    /// sets it; while it is <see langword="null"/>, a program's dialogs are those of the platform the host runs on.
    /// </summary>
    IHostInteractionChannel? Interaction { get; set; }

    /// <summary>
    /// What a session composed after it is set calls the native libraries its execution policy trusts through
    /// (<see cref="ExternalWorld.InProcessLibraries"/>): set by a host that runs one program, as the client that started it allows (an environment host
    /// started for one debug launch);
    /// <see langword="null"/>, the libraries of <see cref="Outside"/>, for any other.
    /// </summary>
    INativeLibraryHost? InProcessLibraries { get; set; }

    /// <summary>
    /// Where a handler of an event of the session that stops while no program runs is told, as the request that runs a program answers where it waits: whoever
    /// owns the connection to the language server sets it, and it answers whether somebody takes the stop. While it is <see langword="null"/>, such a handler is
    /// stopped by a <c>Stop</c> and a breakpoint, as a program that is not under a debugger is.
    /// </summary>
    /// <remarks>
    /// Called while the handler waits for the answer; once it is taken, the handler is the program that <see cref="Execution"/> resumes, steps and ends.
    /// </remarks>
    Func<ExecuteResult, Task<bool>>? SessionStopped { get; set; }

    /// <summary>
    /// The composed runtime session.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The session has not been composed yet — it is composed on the LSP <c>initialize</c> handshake.
    /// </exception>
    IRuntimeSession Session { get; }

    /// <summary>
    /// The code of the composed session: the lowered procedures of every module loaded into it. Replaced, empty, each
    /// time the session is composed.
    /// </summary>
    ProgramImage Image { get; }

    /// <summary>
    /// The owner of the program that runs in the composed session. Replaced each time the session is composed.
    /// </summary>
    ProgramExecution Execution { get; }

    /// <summary>
    /// Lets go of what the program holds, as a reset does: the objects of its module variables run their <c>Terminate</c>, while the session can still run
    /// code, and the session is wiped. A session in which a program runs is refused, and kept.
    /// </summary>
    /// <param name="errorDetails">What the <c>Terminate</c> handlers record the details of their errors in.</param>
    /// <param name="token">Cuts the release short: the session is wiped all the same, and runs no more <c>Terminate</c>.</param>
    /// <param name="first">What the host holds of the program, let go of before the module variables; nothing when omitted.</param>
    /// <returns>What the <c>Terminate</c> handlers printed, and the error one left unhandled; a refusal while a program is running.</returns>
    Task<ExecuteResult> ReleaseAsync(IErrorDetailsRecorder errorDetails, CancellationToken token, Action<IRuntimeSession>? first = null);

    /// <summary>
    /// What a program reaches outside the platform - the automation servers that the objects of a referenced library are held by, the native libraries
    /// <c>Declare</c> statements name, the dialogs, the desktop and the settings: those of the machine this host runs on, unless it was given others.
    /// </summary>
    /// <remarks>
    /// Of the host and not of a run, because the objects a program made outlive it in the session and have to be let go of by what made them. Once a session is
    /// composed, it is the session's: its settings are those of the workspace it was composed from, its dialogs are answered by the client when the client shows
    /// dialogs, and their title is the name of its project.
    /// </remarks>
    ExternalWorld Outside { get; }

    /// <summary>
    /// Composes the session from a loaded project's module structure and precompiler constants.
    /// Replaces any previously composed session.
    /// </summary>
    /// <remarks>
    /// The current directory of the session is then the workspace root (RD-VBAL §6.1.2.5), at start-up and after a reload alike; a root that is the shell's
    /// scratch workspace (<see cref="ScratchWorkspace.Is"/>), that is not a full path on this platform, or that is not there, leaves it the process's
    /// directory, which no session moves.
    /// </remarks>
    /// <param name="project">The <c>.rdproj</c> project structure.</param>
    /// <param name="workspaceRoot">The workspace root the project's modules are relative to.</param>
    /// <param name="referencedProjects">
    /// The projects of the workspace the project references (MS-VBAL §4.1): the session holds the libraries each of them references, which their code
    /// binds against, and which the code of no other project sees. None when omitted.
    /// </param>
    IRuntimeSession Compose(RDCoreProject project, Uri workspaceRoot, IReadOnlyList<ReferencedProject>? referencedProjects = null);

    /// <summary>
    /// Composes the session as <see cref="Compose(RDCoreProject, Uri, IReadOnlyList{ReferencedProject})"/> does, in the environment given, which every
    /// session composed after it is in too: the host's settings as its workspace settled them, in the language the project is written in
    /// (<c>RuntimeEnvironmentProfile.Of</c>). Its libraries, the implicit references of the language among them, are that language's.
    /// </summary>
    /// <param name="project">The <c>.rdproj</c> project structure.</param>
    /// <param name="workspaceRoot">The workspace root the project's modules are relative to.</param>
    /// <param name="environment">The environment the session runs in.</param>
    /// <param name="referencedProjects">The projects of the workspace the project references; none when omitted.</param>
    /// <param name="known">
    /// The modules of each file whose source is not read, by its <c>RelativeUri</c> in the project
    /// (<see cref="RDCore.SDK.Platform.Components.HostProjectReloadParams.KnownModules"/>); every file is read when omitted.
    /// </param>
    IRuntimeSession Compose(RDCoreProject project, Uri workspaceRoot, RuntimeEnvironmentProfile environment,
        IReadOnlyList<ReferencedProject>? referencedProjects = null, IReadOnlyDictionary<string, IReadOnlyList<DeclaredModule>>? known = null);

    /// <summary>
    /// The module symbols a project lists, each a standard module or a class as <see cref="Compose"/> composes it, without composing anything: what a project
    /// gained while a program is in progress is.
    /// </summary>
    /// <param name="project">The <c>.rdproj</c> project structure.</param>
    /// <param name="workspaceRoot">The workspace root the project's modules are relative to.</param>
    /// <param name="known">The modules of each file whose source is not read, by its <c>RelativeUri</c> in the project; every file is read when omitted.</param>
    IReadOnlyList<VBModuleSymbol> ModulesOf(RDCoreProject project, Uri workspaceRoot, IReadOnlyDictionary<string, IReadOnlyList<DeclaredModule>>? known = null);
}

/// <inheritdoc cref="IEnvironmentSessionProvider"/>
public sealed class EnvironmentSessionProvider(
    RuntimeEnvironmentProfile environment,
    IFileSystem fileSystem,
    ILogger<EnvironmentSessionProvider> logger,
    ILibrarySource? librarySource = null,
    ExternalWorld? outside = null,
    // what the session's file statements act on, its current directory included; omitted, the file system the modules are read from.
    IFileSystem? sessionFileSystem = null,
    // the workspace's settings, which say the files that declare modules in blocks; omitted, the defaults.
    IOptions<SdkAppOptions>? options = null) : IEnvironmentSessionProvider, IDisposable, IAsyncDisposable
{
    private readonly SdkWorkspaceOptions _workspace = options?.Value.Workspace ?? new();
    private IRuntimeSession? _session;
    private ExternalWorld? _world;

    // a composed program's: its sources are not where it runs, so its workspace folder need not exist, and what is said about that folder is detail.
    internal bool ComposedElsewhere { get; init; }

    // the pictures the forms of a built or composed program name, as the build read them: none of its project's files is looked for where it runs. Null for a
    // program run from its source, whose pictures are the files of its project.
    internal IReadOnlyList<ProgramPicture>? Pictures { get; init; }

    private LogLevel WorkspaceFolderLogLevel => ComposedElsewhere ? LogLevel.Debug : LogLevel.Warning;

    // the environment the sessions are composed in: the one it was made with, until a composition says the settled one.
    private RuntimeEnvironmentProfile _environment = environment;

    /// <inheritdoc/>
    public ExternalWorld Outside => _world ?? outside ?? MachineExternal.World;

    /// <inheritdoc/>
    public IHostInteractionChannel? Interaction { get; set; }

    /// <inheritdoc/>
    public INativeLibraryHost? InProcessLibraries { get; set; }

    /// <inheritdoc/>
    public bool IsComposed => Composed is not null;

    /// <inheritdoc/>
    public string ProjectName { get; private set; } = string.Empty;

    /// <inheritdoc/>
    public Uri? WorkspaceRoot { get; private set; }

    /// <inheritdoc/>
    public ComposedProject? Composed { get; private set; }

    /// <inheritdoc/>
    public string? StartingDirectory { get; private set; }

    /// <inheritdoc/>
    public int ModuleCount { get; private set; }

    /// <inheritdoc/>
    public RuntimeOutputRouter Output { get; } = new();

    /// <inheritdoc/>
    public Action<IReadOnlyList<string>, long>? OutputStreamed { get; set; }

    /// <inheritdoc/>
    public Func<ExecuteResult, Task<bool>>? SessionStopped
    {
        get => _sessionStopped;
        set
        {
            _sessionStopped = value;
            if (_session is not null)
            {
                Execution.SessionStopsChanged();
            }
        }
    }

    private Func<ExecuteResult, Task<bool>>? _sessionStopped;

    private readonly Lock _eventLinesLock = new();
    private readonly List<string> _eventLines = [];
    private long _eventLinesSaid;

    /// <summary>
    /// What the handlers of events printed while no program was running, in order.
    /// </summary>
    /// <remarks>
    /// The events of a server's object are raised when the server pleases, and nothing is waiting for an answer to read what their handlers print. It is said as it is printed
    /// (<see cref="OutputStreamed"/>) to whoever listens, and kept here for whoever asks.
    /// </remarks>
    public IReadOnlyList<string> EventLines
    {
        get
        {
            lock (_eventLinesLock)
            {
                return [.. _eventLines];
            }
        }
    }

    private IDisposable BeginEvent()
    {
        // a handler runs between two programs, on objects whose classes may have been given fields since the last one.
        HeldDefinitions.ExtendLiveInstances(Session);

        var previous = Output.Target;
        Output.Target = new RuntimeOutputBuffer(line =>
        {
            lock (_eventLinesLock)
            {
                _eventLines.Add(line);
            }

            OutputStreamed?.Invoke([line], Interlocked.Increment(ref _eventLinesSaid));
        });

        return new Restore(() => Output.Target = previous);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <inheritdoc/>
    public IRuntimeSession Session => _session ?? throw new InvalidOperationException(
        "The runtime session has not been composed yet; it is composed on the LSP initialize handshake.");

    /// <inheritdoc/>
    public ProgramImage Image { get; private set; } = new();

    /// <inheritdoc/>
    public ProgramExecution Execution { get; private set; } = default!;

    public IReadOnlyList<VBModuleSymbol> ModulesOf(
        RDCoreProject project, Uri workspaceRoot, IReadOnlyDictionary<string, IReadOnlyList<DeclaredModule>>? known = null)
        => [.. new ProjectSymbolProvider(workspaceRoot, project, fileSystem, known, _environment.AnsiCodePage, _workspace)
            .ProvideSymbols().OfType<VBModuleSymbol>()];

    /// <inheritdoc/>
    public IRuntimeSession Compose(RDCoreProject project, Uri workspaceRoot, IReadOnlyList<ReferencedProject>? referencedProjects = null)
        => Compose(project, workspaceRoot, known: null, referencedProjects);

    /// <inheritdoc/>
    public IRuntimeSession Compose(
        RDCoreProject project, Uri workspaceRoot, RuntimeEnvironmentProfile environment, IReadOnlyList<ReferencedProject>? referencedProjects = null,
        IReadOnlyDictionary<string, IReadOnlyList<DeclaredModule>>? known = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        _environment = environment;
        return Compose(project, workspaceRoot, known, referencedProjects);
    }

    /// <summary>
    /// Composes the session as <see cref="Compose(RDCoreProject, Uri, IReadOnlyList{ReferencedProject})"/> does, the name and the kind of each module in
    /// <paramref name="known"/> given rather than read from its source: a built program's, whose sources are not where it runs.
    /// </summary>
    /// <param name="project">The <c>.rdproj</c> project structure.</param>
    /// <param name="workspaceRoot">The workspace root the project's modules are relative to.</param>
    /// <param name="known">
    /// The modules of each file whose source is not read (<see cref="ModuleKinds.ModulesOf(RDCoreModule, string?, SdkWorkspaceOptions)"/>), by its
    /// <c>RelativeUri</c> in the project.
    /// </param>
    /// <param name="referencedProjects">The projects of the workspace the project references; none when omitted.</param>
    public IRuntimeSession Compose(RDCoreProject project, Uri workspaceRoot, IReadOnlyDictionary<string, IReadOnlyList<DeclaredModule>>? known,
        IReadOnlyList<ReferencedProject>? referencedProjects = null)
    {
        // a reload starts where the host did, as at start-up, and not where the session it replaces left the process.
        LeaveSession();

        _world = ComposeWorld(project, workspaceRoot);
        var (session, referenced, constants, moduleCount) = ComposeSession(
            _environment, fileSystem, librarySource, logger, project, workspaceRoot, Output, known, sessionFileSystem ?? fileSystem, _workspace,
            referencedProjects);
        _session = session;
        // an event that something outside the workspace raises while no program runs prints where this host says: said as it is printed, and kept.
        _session.Turn.EventScope = BeginEvent;
        Image = NewImage(logger);
        Image.FormPictures = (module, form) => Pictures is { } pictures
            ? ProgramPictures.OfProgram(pictures, module)
            : ProgramPictures.OfProject(fileSystem, logger, module, form);
        Execution = new ProgramExecution(this, logger);
        Execution.SessionStopsChanged();
        ProjectName = project.Name;
        WorkspaceRoot = workspaceRoot;
        Composed = new ComposedProject(project, workspaceRoot, _environment)
        {
            ReferencedProjects = referencedProjects ?? [],
            Libraries = referenced.Libraries,
        };
        ModuleCount = moduleCount;
        // App says the program is the workspace project, run from its folder; a built program says otherwise once it is composed.
        SessionApplication.Of(_session).Runs(project.Name, SessionFolderOf(workspaceRoot) ?? string.Empty);
        // VB.Screen is in the unit of this project, which is the one that runs, whatever the projects it references say.
        SessionScreen.Measures(_session, project.ScreenUnitIn(_environment.Language));
        // its forms' windows are an application named as App.Title is, the project's name until the program assigns another.
        Outside.Forms.ApplicationName = SessionApplication.Of(_session).Title;
        // and its forms read and write numbers and dates as its own code does.
        Outside.Forms.RegionalSettings = _session.Environment.Regional;
        // and its forms are light until the program says otherwise. The form host outlives a session, so it is told again, before it makes the first one.
        Outside.Forms.KeepSystemTheme = SessionApplication.Of(_session).KeepSystemTheme;
        EnterWorkspaceRoot(workspaceRoot);
        // a reset between runs puts the session back where it starts.
        StartingDirectory = _session.Files.TryGetCurrentDirectory(null, out var starting) is null ? starting : null;

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "🧠 Runtime session composed: {modules} module(s), {references} reference(s), {constants} precompiler constant(s) (built-ins included); engine {engine}, {configuration} build.",
                moduleCount, _session.References.Count, constants, _environment.ExecutionEngine, _environment.Configuration);
        }

        return _session;
    }

    /// <summary>
    /// Composes a session of a project: its precompiler constants, the standard library, the libraries the project references and its modules, which is what
    /// the runtime session and an analysis session (<see cref="ProjectAnalysisSessions"/>) are composed of alike.
    /// </summary>
    /// <param name="environment">The environment the session runs in.</param>
    /// <param name="fileSystem">The file system the modules are read from.</param>
    /// <param name="librarySource">Where the referenced libraries are found; the platform's library folder when <see langword="null"/>.</param>
    /// <param name="logger">Where a library that cannot be loaded is said.</param>
    /// <param name="project">The <c>.rdproj</c> project structure.</param>
    /// <param name="workspaceRoot">The root the project's modules are relative to, and addressed under.</param>
    /// <param name="output">The session's output channel.</param>
    /// <param name="known">
    /// The modules of each file whose source is not read (<see cref="ModuleKinds.ModulesOf(RDCoreModule, string?, SdkWorkspaceOptions)"/>), by its
    /// <c>RelativeUri</c> in the project.
    /// </param>
    /// <param name="sessionFileSystem">What the session's file statements act on; omitted, the real file system.</param>
    /// <param name="workspace">The workspace's settings, which say the files that declare modules in blocks; omitted, the defaults.</param>
    /// <param name="referencedProjects">
    /// The projects of the workspace the project references: the session holds the libraries each references too, seen from its own code only
    /// (<see cref="ReferencedProjectLibraries"/>). None when omitted.
    /// </param>
    /// <returns>
    /// The session, the libraries it holds, how many precompiler constants it has (built-ins included), and how many modules the project's files
    /// declare (a block of a file is one).
    /// </returns>
    internal static (IRuntimeSession Session, ReferencedLibraries Referenced, int Constants, int Modules) ComposeSession(
        RuntimeEnvironmentProfile environment, IFileSystem fileSystem, ILibrarySource? librarySource, ILogger logger, RDCoreProject project, Uri workspaceRoot,
        RuntimeOutputRouter output, IReadOnlyDictionary<string, IReadOnlyList<DeclaredModule>>? known = null, IFileSystem? sessionFileSystem = null,
        SdkWorkspaceOptions? workspace = null, IReadOnlyList<ReferencedProject>? referencedProjects = null)
    {
        var configuration = new ConfigurationSymbolProvider(environment, project);
        var modules = new ProjectSymbolProvider(workspaceRoot, project, fileSystem, known, environment.AnsiCodePage, workspace);
        // the standard library and the environment's own globals resolve in the session too, so a name
        // the language server bound to one of them binds to the same symbol here.
        var stdLib = new StdLibSymbolProvider(workspaceRoot, environment.Is64Bit);

        // and the libraries the project references, by name: the same symbols the language server bound the workspace's names to.
        var source = librarySource ?? new DirectoryLibrarySource(fileSystem, string.Empty);
        var referenced = LibrarySymbolProvider.Load(source, project, environment.Language);
        foreach (var problem in referenced.Problems)
        {
            logger.LogWarning("📚 The library '{library}' could not be loaded ({kind}{related}); a type of it is not a type of the project.",
                problem.Name, problem.Kind, problem.Related.IsEmpty ? string.Empty : ": " + string.Join(problem.Kind == LibraryProblemKind.Cyclic ? " → " : ", ", problem.Related));
        }

        // a project that references projects of its workspace: their code binds against their own references, which the session holds too.
        ISymbolProvider libraries = new LibrarySymbolProvider(workspaceRoot, referenced, environment.Is64Bit);
        if (referencedProjects is { Count: > 0 })
        {
            (referenced, libraries) = ReferencedProjectLibraries.Of(
                source, project, referenced, referencedProjects, environment.Language, workspaceRoot, environment.Is64Bit);
        }

        // the descriptions of the libraries it does not reference are there for what tooling knows of an object created by name, and for nothing else. The
        // project's build section names the procedure a run of the project starts with.
        var session = RuntimeSessionComposer.Compose(environment, LibrarySymbolProvider.ReferencePriorities(project, environment.Language),
            [configuration, stdLib, libraries, modules], output, sessionFileSystem, libraries: source, build: project.Build);
        // a predefined constant the project defines has the project's value on every platform a #If is evaluated for, and not that platform's.
        RDCore.Runtime.Semantics.Precompiler.ProjectConditionalConstants.Set(session, project.PrecompilerConstants.Select(constant => constant.Key));
        // and each project the session's references has its own, which only its own modules read (MS-VBAL §3.4.1).
        foreach (var each in referencedProjects ?? [])
        {
            RDCore.Runtime.Semantics.Precompiler.ProjectConditionalConstants.SetReferenced(session, each.Name, each.Project.PrecompilerConstants);
        }

        // an error raised with no source is the project's (Err.Source).
        if (project.Name is { Length: > 0 } name)
        {
            session.Errors.ProjectName = name;
        }

        return (session, referenced, configuration.ProvideSymbols().Count(), modules.ModuleCount);
    }

    /// <summary>
    /// The code of a session, empty: a procedure the compiler refuses runs in the interpreter, and that is said.
    /// </summary>
    /// <param name="logger">Where a refused procedure is said.</param>
    internal static ProgramImage NewImage(ILogger logger)
    {
        var image = new ProgramImage();
        image.CompilationRefused += (procedure, exception)
            => logger.LogWarning(exception, "⚙️ {procedure} was not compiled: the compiler failed, and it runs in the interpreter.", procedure.Name);
        return image;
    }

    // the folder a file: root names, as the platform spells it. A root that is not a full path on this platform (file:///C:/... on Linux) names none here:
    // resolving it would read the current directory, which may be gone.
    private static string? SessionFolderOf(Uri workspaceRoot)
    {
        var folder = SymbolUri.FolderOf(workspaceRoot);
        if (!workspaceRoot.IsFile || !Path.IsPathFullyQualified(folder))
        {
            return null;
        }

        // a client's file: URI may spell the drive in lower case (file:///c:/...), which CurDir and App.Path would give back as it was set: a drive is its
        // upper-case letter.
        var root = WorkspacePaths.Normalized(folder);
        return OperatingSystem.IsWindows() && root.Length >= 2 && root[1] == ':' && char.IsAsciiLetterLower(root[0])
            ? char.ToUpperInvariant(root[0]) + root[1..]
            : root;
    }

    // a program starts in the folder of its workspace, as opening a project in VB6 makes its folder current: a relative path is a file of the workspace. The
    // directory is the session's, which ChDir moves too; End leaves it where the program put it. The shell's scratch workspace is no folder of the user's.
    // A project that a .rdworkspace lists is in that workspace, whose root is the file's folder (RD-VBAL §2.2.2); App.Path stays the project's own folder.
    private void EnterWorkspaceRoot(Uri workspaceRoot)
    {
        if (!workspaceRoot.IsFile)
        {
            return;
        }

        var root = workspaceRoot.LocalPath;
        RDCoreDiagnosticCode? error = VBRuntimeErrorId.PathNotFound.ToCode();
        if (SessionFolderOf(workspaceRoot) is { } folder)
        {
            root = folder;
            if (ScratchWorkspace.Is(fileSystem, root))
            {
                return;
            }

            root = WorkspaceRootOf(root);
            error = _session!.Files.TryChangeDirectory(root);
        }

        if (error is not null && logger.IsEnabled(WorkspaceFolderLogLevel))
        {
            logger.Log(WorkspaceFolderLogLevel, "📂 The workspace root {root} could not be made the current directory ({error}): it is left where it was.", root, error);
        }
    }

    // the folder of the .rdworkspace that lists the project's folder, or is in it; the project's folder when none does, or when the file cannot be read.
    private string WorkspaceRootOf(string projectFolder)
    {
        try
        {
            return WorkspaceFolderList.Read(fileSystem, projectFolder)?.Root ?? projectFolder;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (logger.IsEnabled(WorkspaceFolderLogLevel))
            {
                logger.Log(WorkspaceFolderLogLevel, "📂 The workspace file above {folder} could not be read ({error}): the program starts in the project's folder.",
                    projectFolder, exception.Message);
            }

            return projectFolder;
        }
    }

    // the current directory is the session's and goes with it; the process's does not move, so nothing is given back.
    private void LeaveSession()
    {
        // a program that waits at a stop holds a thread of its own, and the session it runs in, until it is ended: nothing resumes it once its session is left.
        Execution?.EndWaiting();

        // the files a program left open are the session's, and close with it: a session replaced or let go of holds none of them open, whichever way its
        // program ended (an internal error, which closes nothing, included).
        _ = _session?.Files.CloseAll();

        // and the evaluation of its code is the session's too: a session replaced or let go of has no use for what is still to be found out, which can
        // take seconds and gigabytes (an array of millions of elements).
        Image.Semantics.StopEvaluations();
    }

    /// <summary>
    /// Lets go of the session's own resources only: no <c>Terminate</c> runs for what the program holds (<see cref="DisposeAsync()"/> does that).
    /// </summary>
    public void Dispose() => LeaveSession();

    /// <summary>
    /// Disposes the session as the host's container does at shutdown: what the program holds is let go of first, as a recorder-less dispose of a machine
    /// is, and what a <c>Terminate</c> prints is dropped.
    /// </summary>
    public ValueTask DisposeAsync() => DisposeAsync(new ErrorDetailsRecorder());

    /// <summary>
    /// Lets go of what the program holds, as a reset does: the objects of its module variables run their <c>Terminate</c>, while the session can still run
    /// code. An error one leaves unhandled ends the release there, and the wipe lets go of the rest, as a reset's does.
    /// </summary>
    /// <param name="errorDetails">What the <c>Terminate</c> handlers record the details of their errors in.</param>
    /// <param name="token">Cuts the release short: the session is wiped all the same, and runs no more <c>Terminate</c>.</param>
    /// <param name="first">What the host holds of the program, let go of before the module variables; nothing when omitted.</param>
    /// <returns>What the <c>Terminate</c> handlers printed, and the error one left unhandled; a refusal while a program is running.</returns>
    public Task<ExecuteResult> ReleaseAsync(IErrorDetailsRecorder errorDetails, CancellationToken token, Action<IRuntimeSession>? first = null)
        => Execution.ResetAsync(RuntimeExecutionPipeline.Create(Session, Image, errorDetails, token, outside: Outside), token, first ?? (_ => { }));

    /// <summary>
    /// Lets go of what the program holds (<see cref="ReleaseAsync"/>), then disposes the session's own resources (<see cref="Dispose"/>), which a
    /// session that was composed and never ran a program does too.
    /// </summary>
    /// <param name="errorDetails">See <see cref="ReleaseAsync"/>.</param>
    /// <param name="first">See <see cref="ReleaseAsync"/>.</param>
    /// <remarks>
    /// Logged: how many lines the <c>Terminate</c> handlers printed, and the number, module and line of the error one left unhandled. A session in which a
    /// program runs is refused the release, runs no <c>Terminate</c>, and is disposed all the same.
    /// </remarks>
    public async ValueTask DisposeAsync(IErrorDetailsRecorder errorDetails, Action<IRuntimeSession>? first = null)
    {
        try
        {
            if (IsComposed && await ReleaseAsync(errorDetails, CancellationToken.None, first) is { } released)
            {
                if (released.Output.Count > 0 && logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation("🧹 A session was let go of; its objects printed {count} line(s).", released.Output.Count);
                }

                if (released.Outcome is ExecutionOutcome.RuntimeError && logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning("🧹 A Terminate left error {number} unhandled in {module}, line {line}, as a session was let go of.",
                        released.ErrorNumber, released.ErrorModule, released.ErrorLine + 1);
                }
            }
        }
        finally
        {
            Dispose();
        }
    }

    // the settings are the workspace's (RD-VBAL 2.1.1), and a dialog is the client's to answer when it shows dialogs, the platform's when it does not.
    private ExternalWorld ComposeWorld(RDCoreProject project, Uri workspaceRoot)
    {
        var host = outside ?? MachineExternal.World;
        var settings = new JsonWorkspaceSettings(fileSystem, SymbolUri.FolderOf(workspaceRoot));
        return host with
        {
            Interaction = new RelayedUserInteraction(this, host.Interaction, logger),
            DialogTitle = project.Name is { Length: > 0 } name ? name : host.DialogTitle,
            WorkspaceSettings = settings,
            ProgramSettings = MachinePlatform.ProgramSettings(_environment, settings),
            InProcessLibraries = InProcessLibraries ?? host.InProcessLibraries,
        };
    }
}

internal static class EnvironmentSessionProviderExtensions
{
    // whether what names a root is of another project than the runtime session's, whose modules are then not the session's own. A root that is not given names none.
    internal static bool IsOfAnotherRoot(this IEnvironmentSessionProvider provider, Uri? root)
        => root is { IsAbsoluteUri: true } && provider.WorkspaceRoot is { } running && !SymbolUri.SameRoot(root, running);
}
