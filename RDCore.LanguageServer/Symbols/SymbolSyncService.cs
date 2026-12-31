using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Progress;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Workspace;
using RDCore.Symbols;
using RDCore.SDK.Platform.Components;

namespace RDCore.LanguageServer.Symbols;

/// <summary>
/// Extracts the member symbols of every parsed workspace module and defines them in the environment
/// host over <c>rdcore/host/symbols/define</c>. Runs once after the workspace parse round-trip; a
/// failure is logged, not thrown.
/// </summary>
internal interface ISymbolSyncService
{
    /// <summary>
    /// Sends the symbols of every workspace module with a cached parse result to the environment host.
    /// </summary>
    /// <param name="token">A token that cancels the sync.</param>
    /// <param name="progress">Where each module is reported as it is defined, and then as its code is loaded.</param>
    /// <param name="replace">Whether a module the host has already been sent is defined again, which a workspace that was loaded again asks for: a module it
    /// gained can declare the type another one names. The first sync of a workspace defines each module once.</param>
    /// <param name="onlyAffected">Whether the code of a module is loaded again only when what changed since it was loaded can change what it means, which an
    /// edit of a module asks for; every module is defined again all the same. Every module's code is loaded when what the host holds is not known to be of
    /// this workspace: after a sync that asked for every module and did not finish, a module taken out or supplied by the client, a
    /// session composed again, a host started again.
    /// It is loaded too, each time, in a project that references another one.</param>
    /// <returns>Whether the sync ran to its end: <c>false</c> when it was cancelled or failed as a whole. A module that failed by itself does not make it
    /// <c>false</c>: it is in <see cref="Unsynced"/>.</returns>
    Task<bool> SyncWorkspaceAsync(
        CancellationToken token, IProgress<WorkProgressStep>? progress = null, bool replace = false, bool onlyAffected = false);

    /// <summary>
    /// Says that the host's session was composed again - the workspace was loaded into it again - and holds nothing it was sent: what each module's code load
    /// fails with is reported again by the next sync, as it is by the first sync of a session.
    /// </summary>
    void SessionComposedAnew();

    /// <summary>
    /// The modules the last <see cref="SyncWorkspaceAsync"/> did not define or load, by name, and why: none when it defined and loaded each one. A sync that was
    /// cancelled did not load the modules it had not reached.
    /// </summary>
    /// <remarks>
    /// A sync goes on with the other modules when one fails, and the host has the failed one as it was: the code of a program that waits on it is not the code
    /// of its document.
    /// </remarks>
    IReadOnlyDictionary<string, string> Unsynced { get; }

    /// <summary>
    /// Sends the symbols of one parsed module to the environment host.
    /// </summary>
    /// <remarks>
    /// For a module the client supplied rather than the workspace: it has no document, no cached
    /// parse, and no sibling modules to resolve declared type names against beyond the intrinsics.
    /// </remarks>
    /// <param name="moduleName">The module's programmatic name.</param>
    /// <param name="parseResult">The parsed module.</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <param name="sessionModule">Whether the module is the client's own, of the session and not of the project (<see cref="DefineSymbolsParams.SessionModule"/>).</param>
    /// <returns>
    /// The module URI the symbols were defined under — derived here, from the workspace's own root, so
    /// that a caller cannot address the same module differently than the workspace sync does.
    /// </returns>
    Task<Uri> SyncModuleAsync(string moduleName, ModuleParseResult parseResult, CancellationToken token, bool sessionModule = false);

    /// <summary>
    /// Has the environment host load the code of a module whose symbols it has been sent (<see cref="SyncModuleAsync"/>), so that the semantic analysis pass runs
    /// over it and the host has a model to answer for it.
    /// </summary>
    /// <remarks>
    /// Loading is not running: nothing is executed, which is what a client that wants a module analyzed asks for. The errors that stop a module from loading are the
    /// host's to report through its model.
    /// </remarks>
    /// <param name="moduleName">The module's programmatic name.</param>
    /// <param name="parseResult">The parsed module.</param>
    /// <param name="token">A token that cancels the request.</param>
    Task LoadModuleCodeAsync(string moduleName, ModuleParseResult parseResult, CancellationToken token);

    /// <summary>
    /// Brings the environment host up to date with a workspace document that changed: its symbols are defined again, in the workspace as it is now, and its code is
    /// loaded again, so that the host's model of the module is the one of the text the document has.
    /// </summary>
    /// <remarks>
    /// Does nothing when the server has no parse of the version of the text the document has now: what is derived from other text is not an improvement.
    /// The modules that refer to what changed are not loaded again: they are as they were until they are touched, or the workspace is synced.
    /// </remarks>
    /// <param name="documentUri">The address of the document.</param>
    /// <param name="token">A token that cancels the request.</param>
    Task SyncDocumentAsync(Uri documentUri, CancellationToken token);

    /// <summary>
    /// Says that the environment host is to be told of a document before it runs something, and not at once: a form whose controls moved, or whose properties
    /// changed, is shown differently, and declares the same to every module's code.
    /// </summary>
    /// <param name="documentUri">The address of the document.</param>
    void Defer(Uri documentUri);

    /// <summary>
    /// Brings the environment host up to date with the documents it was not told of (<see cref="Defer"/>). Whoever has it run something waits for this first.
    /// </summary>
    /// <param name="token">A token that cancels the request.</param>
    Task SyncDeferredAsync(CancellationToken token);

    /// <summary>
    /// Takes a module out of the environment host: what it declared, what it held, and the code and the model that were made of it.
    /// </summary>
    /// <remarks>
    /// For a module that is gone: a document the client closed that the workspace has no claim on, or a program the client cleared. The module is addressed
    /// the way it was when it was defined, which is the point of deriving the address here and nowhere else.
    /// </remarks>
    /// <param name="moduleName">The module's programmatic name.</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <returns>What the host took out; nothing when the host cannot be told.</returns>
    /// <param name="endProgram">Whether the program that is running or waits is ended too, and the session wiped: what clearing a program asks (<c>NEW</c>, <c>LOAD</c>).</param>
    Task<DiscardResult> DiscardModuleAsync(string moduleName, CancellationToken token, bool endProgram = false);

    /// <summary>
    /// Keeps every other sync from the environment host until the hold is disposed, so that what the caller sends and then asks about is what the host holds
    /// when it answers.
    /// </summary>
    /// <remarks>
    /// The host holds one module by a name. A client's own text of a module (<see cref="SyncModuleAsync"/>, <see cref="LoadModuleCodeAsync"/>) and the workspace's
    /// text of the same module (<see cref="SyncWorkspaceAsync"/>, <see cref="SyncDocumentAsync"/>) are sent apart, step by step; without a hold, a step of one can
    /// land between the steps of the other, and the model the host answers with is of the other text. The syncs that send the workspace's text take the same hold
    /// themselves. A hold is not reentrant: what is done under one calls none of those that take it.
    /// </remarks>
    /// <param name="token">A token that cancels the wait for the hold.</param>
    /// <returns>The hold, which is released when it is disposed.</returns>
    Task<IAsyncDisposable> HoldAsync(CancellationToken token);

    /// <summary>
    /// Says that the workspace is being brought up: until the scope is disposed, what the client supplies - a module it runs or has analyzed
    /// (<see cref="SyncModuleAsync"/>), a document it opened or edited (<see cref="SyncDocumentAsync"/>), a hold (<see cref="HoldAsync"/>) - waits, and is sent
    /// once the workspace's own modules are defined in the host (<see cref="SyncWorkspaceAsync"/>).
    /// </summary>
    /// <remarks>
    /// A module the host is given before the modules of the workspace are has its names bound without them: a shell's program that calls <c>Module1.Helper</c>
    /// declares <c>Module1</c> a variable of its own, where implicit declarations are allowed, and the program fails with error 424 when it calls through it -
    /// however the workspace is synced afterwards, since the first sync of a workspace does not define again a module the host has.
    /// </remarks>
    /// <returns>The scope of the bring-up: disposed once the workspace is synced, or once the bring-up ends without it, which lets what waits go.</returns>
    IDisposable ExpectWorkspace();

    /// <summary>
    /// Waits for the workspace's modules to be defined in the host: until the scope of the bring-up (<see cref="ExpectWorkspace"/>) is disposed, or at once when
    /// no bring-up is under way.
    /// </summary>
    /// <param name="token">A token that cancels the wait.</param>
    /// <returns>A task that completes once the bring-up has ended, however it ended.</returns>
    Task WorkspaceDefinedAsync(CancellationToken token);

    /// <summary>
    /// Whether the workspace is being defined in the host (<see cref="SyncWorkspaceAsync"/>), or a sync of it waits for the host: a pull of every module is
    /// declined then, and the client is asked to pull again once no such sync is left, however the last one ended.
    /// </summary>
    /// <remarks>
    /// Each definition changes what the references of the whole project are counted from: a module asked about between two of them has them counted again, and
    /// has to be asked about again after the sync.
    /// </remarks>
    /// <returns><see langword="true"/> when the caller has to decline its pull.</returns>
    bool DeclinesPull();
}

internal sealed class SymbolSyncService(
    IPlatformOrchestrationService orchestration,
    IParsingClientService parsing,
    IWorkspaceDocumentService documents,
    ISymbolResolver resolver,
    IOptions<SdkAppOptions> options,
    ILogger<SymbolSyncService> logger,
    IWorkspaceProjects projects,
    IReferencedProjectService referencedProjects,
    ModuleLiveBranches? liveBranches = null,
    WorkspaceCompositionCache? compositions = null,
    RefusedModules? refusedModules = null,
    IWorkspaceRefresh? refresh = null) : ISymbolSyncService
{
    // the other projects the host analyzes, by their root, as each was when its analysis session was composed: one that changed is composed again. Of the host
    // they were sent to: a host started again has none.
    private readonly Dictionary<Uri, ProjectFile> _analyzed = new(SymbolUri.RootComparer);
    private IRDCoreClientApp? _analysisHost;

    // the implicit projects the host analyzes, by their root: one for each document the client holds open that no project lists (WorkspaceDocument.IsLone), of
    // the host they were sent to as _analyzed is, each with the primary project it was composed against: it references the libraries that project does, so
    // one composed against another is composed again. Under the hold, as every use of _analyzedFrom is.
    private readonly Dictionary<Uri, ProjectFile?> _analyzedLone = new(SymbolUri.RootComparer);

    // of each of them, by its root, what _definedFrom is of the primary project: the modules this service defined in its analysis session, and the document
    // each is written in. A session composed again holds none of them.
    private readonly Dictionary<Uri, Dictionary<string, Uri>> _analyzedFrom = new(SymbolUri.RootComparer);

    // where the variable an undeclared name declares lives is the environment's to say, and every extraction pass
    // - the resolver's own two, and the one that defines the symbols - has to agree on it.
    private ImplicitDeclarationScope ImplicitScope => options.Value.Workspace.SupportedLanguage.ImplicitDeclarationScope;

    // one at a time: what goes to the host to change what it holds, and what is asked of it in the same breath.
    private readonly SemaphoreSlim _hold = new(1, 1);

    private IReadOnlyDictionary<string, string> _unsynced = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> Unsynced => Volatile.Read(ref _unsynced);

    // the workspace as it is brought up: what the client supplies waits for its modules to be defined, before it takes the hold - the sync of the workspace
    // takes the hold too, and a caller that held it while it waited would keep the workspace from being synced.
    private TaskCompletionSource _workspaceDefined = Defined();

    private static TaskCompletionSource Defined()
    {
        var defined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        defined.SetResult();
        return defined;
    }

    public IDisposable ExpectWorkspace()
    {
        var expected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _workspaceDefined, expected);
        return new Expectation(expected);
    }

    private sealed class Expectation(TaskCompletionSource expected) : IDisposable
    {
        public void Dispose() => expected.TrySetResult();
    }

    public Task WorkspaceDefinedAsync(CancellationToken token) => Volatile.Read(ref _workspaceDefined).Task.WaitAsync(token);

    public async Task<IAsyncDisposable> HoldAsync(CancellationToken token)
    {
        await WorkspaceDefinedAsync(token).ConfigureAwait(false);
        return await TakeHoldAsync(token).ConfigureAwait(false);
    }

    // the hold, whatever is being brought up: the sync that brings the workspace up takes it so.
    private async Task<IAsyncDisposable> TakeHoldAsync(CancellationToken token)
    {
        await _hold.WaitAsync(token).ConfigureAwait(false);
        return new Hold(_hold);
    }

    // the syncs of the workspace that are under way or wait for the hold, and whether a pull was declined since the first of them began.
    private readonly Lock _pullGate = new();
    private int _workspaceSyncs;
    private bool _pullDeclined;

    public bool DeclinesPull()
    {
        lock (_pullGate)
        {
            var declines = _workspaceSyncs > 0;
            _pullDeclined |= declines;
            return declines;
        }
    }

    private DeclinedPulls DeclinePulls()
    {
        lock (_pullGate)
        {
            _workspaceSyncs++;
        }

        return new DeclinedPulls(this);
    }

    private void SyncIsOver()
    {
        bool pullAgain;
        lock (_pullGate)
        {
            pullAgain = --_workspaceSyncs == 0 && _pullDeclined;
            _pullDeclined &= !pullAgain;
        }

        if (pullAgain)
        {
            refresh?.PullsDeclined();
        }
    }

    private readonly struct DeclinedPulls(SymbolSyncService syncs) : IDisposable
    {
        public void Dispose() => syncs.SyncIsOver();
    }

    private sealed class Hold(SemaphoreSlim held) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                held.Release();
            }

            return ValueTask.CompletedTask;
        }
    }

    public async Task<Uri> SyncModuleAsync(string moduleName, ModuleParseResult parseResult, CancellationToken token, bool sessionModule = false)
    {
        // what the client supplies is bound among the workspace's modules, which the host is given first. A caller that holds the hold waited for them already.
        await WorkspaceDefinedAsync(token);
        EveryModuleIsAffected();
        var host = orchestration.RuntimeEnvironment;
        await host.WaitForReadyAsync(token);

        var workspaceRoot = SymbolUri.Root(documents.WorkspaceRoot);
        var moduleUri = SymbolUri.Module(workspaceRoot, moduleName);

        // the module is one of the project's, and its names are bound among the others' as a module of the workspace binds its own: a shell's program calls a
        // Sub of a module of the workspace, qualified or not, and a name of one is no variable the program declares by naming it. What the project has of a
        // module of the same name is the module as it was: this is the one that is synchronized.
        var (_, others) = CollectModules(token);
        var module = new ParsedModule(moduleUri, moduleName, KindOf(parseResult), parseResult);
        var workspaceResolver = referencedProjects.Compose(
            workspaceRoot, documents.WorkspaceRoot,
            [
                .. others.Where(other => !string.Equals(other.Name, moduleName, StringComparison.OrdinalIgnoreCase))
                    .Select(other => other with { Uri = SymbolUri.Module(workspaceRoot, other.Name) }),
                module,
            ],
            // no cache: no request composes the client's module, so keeping this composition would only push out one that is asked for again.
            token: token).Resolver;

        // a module the client keeps editing is defined again every time it is run, so the newest
        // definition has to win rather than being skipped as a duplicate. Its parse result travels with the request to
        // run it, not with this one.
        var definition = new SessionDefinition(SessionDefinitionPhase.Declare, workspaceRoot, module, workspaceResolver, ImplicitScope, Replace: true);
        await DefineModuleSymbolsAsync(definition, token, sessionModule);
        return moduleUri;
    }

    public async Task<bool> SyncWorkspaceAsync(
        CancellationToken token, IProgress<WorkProgressStep>? progress = null, bool replace = false, bool onlyAffected = false)
    {
        // asked before anything can stop the sync: one that is stopped leaves it asked for.
        if (!onlyAffected)
        {
            EveryModuleIsAffected();
        }

        // what this sync did not define or load, and the modules whose code it loaded: those it did not reach, when it is cancelled, are not loaded either.
        var failed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> collected = [];
        try
        {
            var host = orchestration.RuntimeEnvironment;
            await host.WaitForReadyAsync(token);

            // every module is defined before the code of any is loaded: nothing else is sent to the host in between, or what it would send is overwritten. The
            // workspace's own sync is what the client's modules wait for: it does not wait for itself. A pull of every module is declined until the hold is
            // released.
            using var pulls = DeclinePulls();
            await using var hold = await TakeHoldAsync(token);

            // the first sync of a session - the workspace's load into it, or a host started again - reports again what each module's load fails with. A sync an
            // edit asks for sends the same modules to the same session once more, and a failure it was told of already is not news.
            if (!replace || !ReferenceEquals(host, _loadFailuresHost))
            {
                _loadFailures = new ModuleLoadFailures();
                _loadFailuresHost = host;
            }

            if (host.PlatformInfo?.Provides<DefineSymbols>() != true)
            {
                LogIfEnabled(LogLevel.Warning,
                    "Environment host does not provide the DefineSymbols capability; workspace symbols will not be defined.");
                return true;
            }

            var parsesBefore = ParsesNow();

            // collect every parsed module first: the resolver is composed over the whole workspace, so
            // one module's `As SomeType` can bind to a sibling module's Type / Enum declaration.
            var (workspaceRoot, modules) = CollectModules(token);
            collected = [.. modules.Select(module => module.Name)];

            // an invalid module, two modules of one name among them (MS-VBAL §4.2), is none of the program's: a run of it is refused, and says
            // why.
            var refused = refusedModules?.Of(documents.WorkspaceRoot, token) ?? ProjectModules.Refused(documents, parsing, documents.WorkspaceRoot, token);
            foreach (var (name, error) in refused.Values.SelectMany(errors => errors))
            {
                failed.TryAdd(name, $"{error.Description}: {error.Verbose}");
            }

            if (workspaceRoot is null)
            {
                LogIfEnabled(LogLevel.Information, "Symbol sync found no parsed workspace modules.");
                await SyncOtherProjectsAsync(host, token);
                return true;
            }

            // composed through the cache the requests compose through: a request that follows the sync asks for the composition made here.
            var workspaceResolver = referencedProjects.Compose(workspaceRoot, documents.WorkspaceRoot, modules, compositions, token, asItIs: true).Resolver;

            // a module the workspace no longer has - a block taken out of its file, a module renamed, while the file changed outside the editor - is taken out
            // of the host before the others are bound again.
            await DiscardGoneAsync(host, modules, document: null, token);
            Defined(modules);

            var everything = Volatile.Read(ref _everything);
            var referenced = ReferencedProjects(token);
            List<ModuleText> against = [.. modules.Select(TextOf)];
            var isAffected = everything == _everythingLoaded && ReferenceEquals(host.PlatformInfo, _loadedIncarnation) && referenced.Count == 0
                ? AffectedBy(against)
                : _ => true;

            // three phases, each for every module before the next (DefineSymbolsParams.DeclareTypesOnly): its types are declared, its declarations are bound,
            // and its code is loaded - a third of the work each.
            var totalDefined = 0;
            var step = 0;
            void Step(string message, string module) => progress?.Report(new WorkProgressStep(
                string.Format(ProgressMessages.ItemOf, string.Format(message, module), step % modules.Count + 1, modules.Count), 100 * step++ / (3 * modules.Count)));

            // the session is sent its definitions in the order every session is (SessionDefinitions): the projects the project references, and its own.
            foreach (var definition in SessionDefinitions.Of(workspaceRoot, modules, workspaceResolver, ImplicitScope, replace, referenced))
            {
                token.ThrowIfCancellationRequested();
                var module = definition.Module;
                if (definition.Referenced is null)
                {
                    Step(definition.Phase switch
                    {
                        SessionDefinitionPhase.DeclareTypes => ProgressMessages.Declaring,
                        SessionDefinitionPhase.Declare => ProgressMessages.Defining,
                        _ => ProgressMessages.Loading,
                    }, module.Name);
                }

                try
                {
                    if (definition.Phase is SessionDefinitionPhase.Code && definition.Referenced is null)
                    {
                        // one that was not defined as it reads now is not known to be as it was.
                        var isDefined = !failed.ContainsKey(module.Name);
                        if (!isDefined || isAffected(module))
                        {
                            _ = _loadedAgainst.Remove(module.Name);
                            await SendModuleCodeAsync(definition, token);
                        }

                        loaded.Add(module.Name);
                        if (isDefined)
                        {
                            _loadedAgainst[module.Name] = (module.Parse, against);
                        }
                    }
                    else if (definition.Phase is SessionDefinitionPhase.Code)
                    {
                        await SendModuleCodeAsync(definition, token);
                    }
                    else
                    {
                        totalDefined += await DefineModuleSymbolsAsync(definition, token);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // one module's failure (a malformed module, a projection bug) costs no other module its symbols or its code. What fails of a referenced
                    // project is said, and is not of Unsynced, which lists the modules of the primary project.
                    if (definition.Referenced is { } project)
                    {
                        logger.LogError(exception, "❌ {phase} of module {module} of the referenced project {project} failed; continuing.",
                            definition.Phase, module.Name, project.Name);
                    }
                    else
                    {
                        logger.LogError(exception, "❌ {phase} of module {module} failed; continuing with the remaining workspace modules.",
                            definition.Phase, module.Name);
                        failed.TryAdd(module.Name, exception.Message);
                    }
                }
            }

            (_everythingLoaded, _loadedIncarnation) = (everything, host.PlatformInfo);

            // a document each of whose modules was defined and loaded holds what a sync of it would send again.
            bool Held(ParsedModule module) => loaded.Contains(module.Name) && !failed.ContainsKey(module.Name);
            Given(host, parsesBefore, parsesBefore.Keys.Where(file =>
                modules.Any(module => module.Document == file) && modules.Where(module => module.Document == file).All(Held)));

            LogIfEnabled(LogLevel.Information, $"✅ Workspace symbols defined in the environment host ({totalDefined} total)");
            await SyncOtherProjectsAsync(host, token);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            LogIfEnabled(LogLevel.Information, "Symbol sync was cancelled.");
            Unfinished(failed, loaded, collected, WorkspaceMessages.SyncCancelled);
            return false;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "❌ Symbol sync failed.");
            Unfinished(failed, loaded, collected, exception.Message);
            return false;
        }
        finally
        {
            Volatile.Write(ref _unsynced, failed);
            parsing.Redefined();
        }
    }

    // the parse each module's code was last loaded from, and the modules of the project as they were when a sync last loaded that code or left it as it was:
    // what they declared is what the host's model of the module is of. A module that was not defined by the sync that loaded it, or whose load did not finish,
    // has none. Read and written under the hold.
    private readonly Dictionary<string, (ModuleParseResult Parse, IReadOnlyList<ModuleText> Against)> _loadedAgainst = new(StringComparer.OrdinalIgnoreCase);

    // how many times something asked for the code of every module, the time the last sync that finished answered to, and the host it was of.
    private int _everything;
    private int _everythingLoaded = -1;
    private PlatformInitializeResult? _loadedIncarnation;

    private void EveryModuleIsAffected() => Interlocked.Increment(ref _everything);

    private ModuleText TextOf(ParsedModule module)
        => new(module, module.Document is { } file && documents.TryGetDocument(file, out var document)
            && parsing.TryGetCached(file, document.Version, out var parse) && ReferenceEquals(parse, module.Parse) ? document.Text : null);

    // whether the code of a module has to be loaded again among the modules as they are now: each is compared with what it was loaded against, which is not one
    // state of the project for all of them after a sync that was stopped.
    private Func<ParsedModule, bool> AffectedBy(IReadOnlyList<ModuleText> now)
    {
        var affected = new Dictionary<IReadOnlyList<ModuleText>, IReadOnlySet<string>?>(ReferenceEqualityComparer.Instance);
        return module =>
        {
            if (!_loadedAgainst.TryGetValue(module.Name, out var loaded) || !ReferenceEquals(loaded.Parse, module.Parse))
            {
                return true;
            }

            if (!affected.TryGetValue(loaded.Against, out var names))
            {
                affected[loaded.Against] = names = AffectedModules.Of(loaded.Against, now);
            }

            return names is null || names.Contains(module.Name);
        };
    }

    // the other projects of the workspace are analyzed by the host, each in a session of its own that is never run (rdcore/host/project/analyze): a project is
    // its own namespace, and its modules are bound among its own and the libraries it references, as the host binds them in that session. A project that left
    // the workspace is let go of. Nothing of them is a module the program runs, so what fails is said and is not of Unsynced.
    private async Task SyncOtherProjectsAsync(IRDCoreClientApp host, CancellationToken token)
    {
        if (host.PlatformInfo?.Provides<ProjectAnalysis>() != true)
        {
            return;
        }

        AnalysisHostIs(host);

        var others = OtherProjects();
        foreach (var gone in _analyzed.Keys.Where(root => !others.Any(other => SymbolUri.SameRoot(SymbolUri.Root(other.Root), root))).ToList())
        {
            _analyzed.Remove(gone);
            _analyzedFrom.Remove(gone);
            await host.SendRequestAsync<HostProjectReleaseParams, HostProjectReleaseResult>(new HostProjectReleaseParams { WorkspaceRoot = gone }, token);
        }

        await SyncLoneProjectsAsync(host, token);

        foreach (var other in others)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await SyncOtherProjectAsync(host, other, token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "❌ The project at {root} could not be analyzed; continuing with the other projects.", other.Root);
            }
        }
    }

    // a host that is not the one the projects were sent to has none of them.
    private void AnalysisHostIs(IRDCoreClientApp host)
    {
        if (!ReferenceEquals(host, _analysisHost))
        {
            _analyzed.Clear();
            _analyzedFrom.Clear();
            _analyzedLone.Clear();
            _analysisHost = host;
        }
    }

    // the implicit project of each document the client holds open that no project lists is analyzed by the host, in a session of its own that is never run:
    // the document is the only module of it. The documents are the ones the document service says (GetOpenLoneDocuments), whichever sync is running; the
    // project of one that closed, or that a project lists, is let go of.
    private async Task SyncLoneProjectsAsync(IRDCoreClientApp host, CancellationToken token)
    {
        var lone = documents.GetOpenLoneDocuments().ToList();
        foreach (var gone in _analyzedLone.Keys.Where(root => !lone.Any(document => SymbolUri.SameRoot(document.ProjectRoot, root))).ToList())
        {
            _analyzedLone.Remove(gone);
            _analyzedFrom.Remove(gone);
            await host.SendRequestAsync<HostProjectReleaseParams, HostProjectReleaseResult>(new HostProjectReleaseParams { WorkspaceRoot = gone }, token);
        }

        foreach (var document in lone.Where(document => !IsLoneComposed(document.ProjectRoot)))
        {
            token.ThrowIfCancellationRequested();
            if (!parsing.TryGetCached(document.Id.Uri.ToUri(), document.Version, out var parse) || parse.SyntaxTree is null)
            {
                continue;
            }

            try
            {
                await SyncLoneDocumentAsync(host, document, parse, token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "❌ The document {uri} could not be analyzed; continuing with the other projects.", document.Id.Uri);
            }
        }
    }

    // the document's implicit project is composed in the host when it is not, and the document is defined in it, the newest definition winning. Under the
    // hold, and only while the document is open and is a module of no project: a sync that waited for the hold while the client closed it composes nothing.
    private async Task SyncLoneDocumentAsync(IRDCoreClientApp host, WorkspaceDocument document, ModuleParseResult parse, CancellationToken token)
    {
        var file = document.Id.Uri.ToUri();
        if (host.PlatformInfo?.Provides<ProjectAnalysis>() != true
            || !documents.TryGetDocument(file, out var current) || !current.IsLone || !documents.IsOpen(current.Id))
        {
            return;
        }

        AnalysisHostIs(host);
        var root = current.ProjectRoot;
        var composed = IsLoneComposed(root);
        if (!composed)
        {
            var result = await host.SendRequestAsync<HostProjectAnalyzeParams, HostProjectAnalyzeResult>(
                new HostProjectAnalyzeParams { WorkspaceRoot = root, Implicit = true }, token);
            if (!result.Composed)
            {
                return;
            }

            _analyzedFrom.Remove(root);
            _analyzedLone[root] = PrimaryProject();
        }

        var modules = ProjectModules.Of(current, parse);
        if (composed)
        {
            await DiscardGoneAsync(host, modules, file, token, root);
        }

        // the implicit project lists no module: each of the document's is the session's own (DefineSymbolsParams.SessionModule), which the host makes of the
        // kind it is sent as, and then loads and evaluates the code of.
        Defined(modules, root);
        var resolver = referencedProjects.Compose(root, string.Empty, modules, compositions, token, asItIs: true).Resolver;
        foreach (var definition in SessionDefinitions.Of(root, modules, resolver, ImplicitScope, replace: composed))
        {
            await (definition.Phase is SessionDefinitionPhase.Code
                ? SendModuleCodeAsync(definition, token)
                : DefineModuleSymbolsAsync(definition, token, sessionModule: true));
        }
    }

    // the implicit project of the root is composed in the host, against the current primary project.
    private bool IsLoneComposed(Uri root) => _analyzedLone.TryGetValue(root, out var against) && ReferenceEquals(against, PrimaryProject());

    private ProjectFile? PrimaryProject()
        => projects.Projects.FirstOrDefault(project => WorkspacePaths.Same(project.Root, documents.WorkspaceRoot))?.Project;

    // the projects of the workspace other than the primary one.
    private List<WorkspaceProject> OtherProjects()
        => [.. projects.Projects.Where(project => !WorkspacePaths.Same(project.Root, documents.WorkspaceRoot))];

    // the project's session is composed again when the project is not what it was, and holds none of what it held; otherwise its modules are defined again in
    // it, the newest definition winning, in the three phases a workspace is.
    private async Task SyncOtherProjectAsync(IRDCoreClientApp host, WorkspaceProject other, CancellationToken token)
    {
        var root = SymbolUri.Root(other.Root);
        var composed = !_analyzed.TryGetValue(root, out var analyzed) || !ReferenceEquals(analyzed, other.Project);
        if (composed)
        {
            _analyzed.Remove(root);
            _analyzedFrom.Remove(root);
            var result = await host.SendRequestAsync<HostProjectAnalyzeParams, HostProjectAnalyzeResult>(new HostProjectAnalyzeParams { WorkspaceRoot = root }, token);
            if (!result.Composed)
            {
                return;
            }

            _analyzed[root] = other.Project;
        }

        var (_, modules) = CollectModules(other.Root, root, token);
        // a module the project no longer has - a block taken out of its file - is taken out of a session that was not composed again, as it is of the
        // runtime session.
        if (!composed)
        {
            await DiscardGoneAsync(host, modules, document: null, token, root);
        }

        Defined(modules, root);
        foreach (var definition in SessionDefinitions.Of(root, modules, ResolverOf(root, other, modules, token), ImplicitScope, replace: !composed))
        {
            await (definition.Phase is SessionDefinitionPhase.Code ? SendModuleCodeAsync(definition, token) : DefineModuleSymbolsAsync(definition, token));
        }

        LogIfEnabled(LogLevel.Information, $"🔍 {other.Project.ProjectInfo.Name}: {modules.Count} module(s) defined in its analysis session.");
    }

    // what the names of another project's modules are bound against: its own modules, what it references, and its own name.
    private ISymbolResolver ResolverOf(Uri root, WorkspaceProject other, List<ParsedModule> modules, CancellationToken token)
        => referencedProjects.Compose(root, other.Root, modules, compositions, token, asItIs: true).Resolver;

    // the projects the primary project references, and those they reference in turn, each with its modules and what their names are bound against, as its
    // own analysis binds them: they are defined in its session as names of those projects (DefineSymbolsParams.Library), beside its own modules.
    private List<ReferencedProjectModules> ReferencedProjects(CancellationToken token)
    {
        var referenced = new List<ReferencedProjectModules>();
        foreach (var project in referencedProjects.ProjectsReferencedAtAnyDepth(documents.WorkspaceRoot))
        {
            var root = SymbolUri.Root(project.Project.Root);
            var (_, modules) = CollectModules(project.Project.Root, root, token);
            referenced.Add(new ReferencedProjectModules(project.Name, project.Priority, root, modules, ResolverOf(root, project.Project, modules, token)));
        }

        return referenced;
    }

    // a sync that did not finish loaded only some of what it collected, and may not have reached the collecting at all: what the last sync did not load is not
    // loaded either, unless this one loaded it.
    private void Unfinished(Dictionary<string, string> failed, HashSet<string> loaded, IReadOnlyList<string> collected, string reason)
    {
        foreach (var name in collected.Where(name => !loaded.Contains(name)))
        {
            failed.TryAdd(name, reason);
        }

        foreach (var (name, why) in Unsynced.Where(module => !loaded.Contains(module.Key)))
        {
            failed.TryAdd(name, why);
        }
    }

    // the module's symbols are defined, as the definition says them; a module that declares no type has nothing to declare in the first phase.
    private async Task<int> DefineModuleSymbolsAsync(SessionDefinition definition, CancellationToken token, bool sessionModule = false)
    {
        if (definition.ToRequest() is not { } request)
        {
            return 0;
        }

        Sent();
        var result = await orchestration.RuntimeEnvironment.SendRequestAsync<DefineSymbolsParams, DefineSymbolsResult>(
            request with { SessionModule = sessionModule }, token);

        // the branches the host evaluated as not live, of a module whose directives it was sent: what a refactoring checks an edit of the module against.
        if (request.PrecompilerTriviaJson.Length > 0)
        {
            liveBranches?.Record(definition.Module.Parse, result.DeadBranches);
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("📤 {module}: {defined} defined, {replaced} replaced, {skipped} skipped, {unresolved} unresolved type(s).",
                definition.Module.Name, result.Defined, result.Replaced, result.Skipped.Count, result.UnresolvedTypeNames.Count);
        }

        return result.Defined + result.Replaced;
    }

    // every module of the primary project that has a parse: the resolver is composed over the whole project, so one module's `As SomeType` can bind to a sibling
    // module's Type / Enum declaration. The environment host runs that project and no other: a module of another project is defined in that project's analysis
    // session, and a `Module1` of it is never defined under the primary project's.
    private (Uri? WorkspaceRoot, List<ParsedModule> Modules) CollectModules(CancellationToken token)
        => CollectModules(documents.WorkspaceRoot, null, token);

    private (Uri? WorkspaceRoot, List<ParsedModule> Modules) CollectModules(string projectRoot, Uri? workspaceRoot, CancellationToken token)
        => ProjectModules.Collect(documents, parsing, projectRoot, workspaceRoot, token);

    // the documents the host is told of before it runs something, each with what tells one deferral of it from a later one.
    private readonly ConcurrentDictionary<Uri, object> _deferred = new();

    public void Defer(Uri documentUri) => _deferred[documentUri] = new();

    public async Task SyncDeferredAsync(CancellationToken token)
    {
        foreach (var documentUri in _deferred.Keys)
        {
            try
            {
                // the parse has the controls of the form as it is now: it may not have been asked for since the form changed.
                if (documents.TryGetDocument(documentUri, out _))
                {
                    _ = await parsing.ParseDocumentAsync(documentUri, token);
                }

                await SyncDocumentAsync(documentUri, token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // the host has the form as it was, and is told of it again the next time.
                logger.LogWarning(exception, "❌ The environment host could not be brought up to date with {uri}.", documentUri);
            }
        }
    }

    public async Task SyncDocumentAsync(Uri documentUri, CancellationToken token)
    {
        try
        {
            var deferral = _deferred.GetValueOrDefault(documentUri);
            await SyncDocumentCoreAsync(documentUri, token);
            if (deferral is not null)
            {
                _ = _deferred.TryRemove(new KeyValuePair<Uri, object>(documentUri, deferral));
            }
        }
        finally
        {
            // the host has been told of the document as it can be: the pulls that waited for it go on, as they do for a document that is no split one.
            parsing.Redefined(documentUri);
        }
    }

    private async Task SyncDocumentCoreAsync(Uri documentUri, CancellationToken token)
    {
        var host = orchestration.RuntimeEnvironment;
        await host.WaitForReadyAsync(token);
        await using var hold = await HoldAsync(token);

        if (host.PlatformInfo?.Provides<DefineSymbols>() != true
            || !documents.TryGetDocument(documentUri, out var document)
            || !parsing.TryGetCached(documentUri, document.Version, out var parseResult) || parseResult.SyntaxTree is null)
        {
            // the host cannot be told, or what the server has of the document is not a parse of the text it has now: nothing is better than what is stale.
            return;
        }

        // a document that is a module of no project is the only module of a project of its own: it defines no module of the workspace.
        if (document.IsLone)
        {
            await SyncLoneDocumentAsync(host, document, parseResult, token);
            return;
        }

        var (workspaceRoot, modules) = CollectModules(token);
        var file = document.Id.Uri.ToUri();
        var changed = modules.Where(module => module.Document == file).ToList();

        // the host holds this parse of the document, bound against the workspace as it is now: the document opened once the workspace was brought up with it.
        if (workspaceRoot is not null && changed.Count > 0 && !IsGiven(host, file, parseResult))
        {
            // what the document no longer declares - a block the edit took out, a module it renamed - is taken out of the host, unless another document
            // declares it now.
            await DiscardGoneAsync(host, modules, file, token);
            Defined(changed);
            Moved(modules);

            // each of the document's modules is defined again with the newest definition winning, in the workspace as it is now (what the other modules
            // declare is what its names are bound against), a block the edit added among them; then the code of each is loaded, checked against the same.
            var workspaceResolver = referencedProjects.Compose(workspaceRoot, documents.WorkspaceRoot, modules, compositions, token, asItIs: true).Resolver;
            SessionDefinition Changed(ParsedModule module, SessionDefinitionPhase phase)
                => new(phase, workspaceRoot, module, workspaceResolver, ImplicitScope, Replace: true);

            // each is loaded before the others are bound to what it declares now, and so again when they have been.
            foreach (var module in changed)
            {
                _ = _loadedAgainst.Remove(module.Name);
            }

            await DefineAndLoadAsync(changed, Changed);
        }

        // and so it is in the analysis session of every other project that lists it: a file two projects list is a module of each.
        if (!ReferenceEquals(host, _analysisHost))
        {
            return;
        }

        // those the primary project references: its session has their modules too (ReferencedProjects).
        var referenced = referencedProjects.ProjectsReferencedAtAnyDepth(documents.WorkspaceRoot);
        foreach (var other in OtherProjects().Where(other => document.Projects.Any(root => WorkspacePaths.Same(root, other.Root))
            && _analyzed.ContainsKey(SymbolUri.Root(other.Root))))
        {
            var root = SymbolUri.Root(other.Root);
            var (_, theirs) = CollectModules(other.Root, root, token);
            var theirChanged = theirs.Where(module => module.Document == file).ToList();
            if (theirChanged.Count == 0)
            {
                continue;
            }

            await DiscardGoneAsync(host, theirs, file, token, root);
            Defined(theirChanged, root);
            Moved(theirs, root);

            var otherResolver = ResolverOf(root, other, theirs, token);
            SessionDefinition Theirs(ParsedModule module, SessionDefinitionPhase phase)
                => new(phase, root, module, otherResolver, ImplicitScope, Replace: true);
            await DefineAndLoadAsync(theirChanged, Theirs);

            // an edit of a referenced project's code reaches the session that runs it, whether or not anything it declares changed: nothing else sends it.
            // Only once the project has its analysis session: until then the workspace is still being defined, and that session gets every module at once.
            if (workspaceRoot is not null && referenced.FirstOrDefault(each => WorkspacePaths.Same(each.Project.Root, other.Root)) is { } reference)
            {
                var project = new ReferencedProjectModules(reference.Name, reference.Priority, root, theirs, otherResolver);
                await DefineAndLoadAsync(theirChanged,
                    (module, phase) => new(phase, workspaceRoot, module, otherResolver, ImplicitScope, Replace: true, project));
            }
        }

        // every module's declarations before the code of any of them.
        async Task DefineAndLoadAsync(IReadOnlyList<ParsedModule> defined, Func<ParsedModule, SessionDefinitionPhase, SessionDefinition> definitionOf)
        {
            foreach (var module in defined)
            {
                await DefineModuleSymbolsAsync(definitionOf(module, SessionDefinitionPhase.Declare), token);
            }

            foreach (var module in defined)
            {
                await SendModuleCodeAsync(definitionOf(module, SessionDefinitionPhase.Code), token);
            }
        }
    }

    // the modules of the primary project this service defined in the host, by name, and the document each is written in: what a sync finds no document
    // declares any more is what the host holds and the workspace does not.
    private readonly Dictionary<string, Uri> _definedFrom = new(StringComparer.OrdinalIgnoreCase);

    // what this service defined in the session of the project of a root, the runtime session's when it names none. Under the hold, as every use of
    // _analyzedFrom is.
    private Dictionary<string, Uri> DefinedFrom(Uri? root)
        => root is null ? _definedFrom
            : _analyzedFrom.TryGetValue(root, out var defined) ? defined
            : _analyzedFrom[root] = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);

    // what the host was last given of the primary project, as a whole: the parse of each of its documents then, the documents each of whose modules it
    // holds, and the host's incarnation (a host started again in place answers its initialize anew, PlatformInfo). A sync of a held document whose parse is
    // the one given, in a workspace whose every parse is the one given, would send the host what it holds, bound against what it is bound against.
    // Whatever else is sent to the host (a module defined, its code loaded, a module discarded, a session composed anew) ends the record.
    private readonly Lock _givenGate = new();
    private Dictionary<Uri, ModuleParseResult>? _givenParses;
    private HashSet<Uri> _held = [];
    private IRDCoreClientApp? _givenHost;
    private PlatformInitializeResult? _givenIncarnation;

    private void Sent()
    {
        lock (_givenGate)
        {
            _givenParses = null;
        }
    }

    private void Given(IRDCoreClientApp host, Dictionary<Uri, ModuleParseResult> parses, IEnumerable<Uri> held)
    {
        lock (_givenGate)
        {
            _givenParses = parses;
            _held = [.. held];
            _givenHost = host;
            _givenIncarnation = host.PlatformInfo;
        }
    }

    private bool IsGiven(IRDCoreClientApp host, Uri file, ModuleParseResult parse)
    {
        Dictionary<Uri, ModuleParseResult> given;
        lock (_givenGate)
        {
            if (_givenParses is null || !ReferenceEquals(host, _givenHost) || !ReferenceEquals(host.PlatformInfo, _givenIncarnation) || !_held.Contains(file))
            {
                return false;
            }

            given = _givenParses;
        }

        var now = ParsesNow();
        return given.TryGetValue(file, out var held) && ReferenceEquals(held, parse)
            && now.Count == given.Count && now.All(each => given.TryGetValue(each.Key, out var then) && ReferenceEquals(then, each.Value));
    }

    // the parse of each document of the primary project, as it is before its modules are collected: a parse that lands after it is not recorded as given.
    private Dictionary<Uri, ModuleParseResult> ParsesNow()
    {
        var parses = new Dictionary<Uri, ModuleParseResult>();
        foreach (var document in documents.GetProjectDocuments(documents.WorkspaceRoot))
        {
            var file = document.Id.Uri.ToUri();
            if (parsing.TryGetCached(file, out var parse))
            {
                parses[file] = parse;
            }
        }

        return parses;
    }

    private void Defined(IEnumerable<ParsedModule> modules, Uri? root = null)
    {
        var definedFrom = DefinedFrom(root);
        lock (definedFrom)
        {
            foreach (var module in modules.Where(module => module.Document is not null))
            {
                definedFrom[module.Name] = module.Document!;
            }
        }
    }

    // a module the host has that another document declares now - a block moved to another file - is that document's: its sync is what takes it out.
    private void Moved(IEnumerable<ParsedModule> modules, Uri? root = null)
    {
        var definedFrom = DefinedFrom(root);
        lock (definedFrom)
        {
            foreach (var module in modules.Where(module => module.Document is not null && definedFrom.ContainsKey(module.Name)))
            {
                definedFrom[module.Name] = module.Document!;
            }
        }
    }

    // takes out of the host each module it was given from a document - from the document, when one is said - whose parse now declares it no more, and that
    // no module of the workspace is now: out of the runtime session, or out of the analysis session of the project of the root. A document the server has no
    // parse of at the moment (one being parsed again) says nothing of what it declares, and a document that left the workspace is taken out by whoever
    // removed it.
    private async Task DiscardGoneAsync(IRDCoreClientApp host, IReadOnlyList<ParsedModule> modules, Uri? document, CancellationToken token, Uri? root = null)
    {
        if (host.PlatformInfo?.Provides<SessionDiscard>() != true)
        {
            return;
        }

        var parsed = modules.Select(module => module.Document).OfType<Uri>().ToHashSet();
        var definedFrom = DefinedFrom(root);
        string[] gone;
        lock (definedFrom)
        {
            gone = [.. definedFrom
                .Where(defined => (document is null || defined.Value == document) && parsed.Contains(defined.Value)
                    && !modules.Any(module => string.Equals(module.Name, defined.Key, StringComparison.OrdinalIgnoreCase)))
                .Select(defined => defined.Key)];
        }

        foreach (var name in gone)
        {
            await SendDiscardAsync(host, name, endProgram: false, token, root);
        }
    }

    public async Task<DiscardResult> DiscardModuleAsync(string moduleName, CancellationToken token, bool endProgram = false)
    {
        var host = orchestration.RuntimeEnvironment;
        if (host is null)
        {
            return new DiscardResult();
        }

        await host.WaitForReadyAsync(token);
        await using var hold = await HoldAsync(token);
        if (host.PlatformInfo?.Provides<SessionDiscard>() != true)
        {
            // the host cannot be told: what it holds stays, as it did before there was a way to say otherwise.
            return new DiscardResult();
        }

        return await SendDiscardAsync(host, moduleName, endProgram, token);
    }

    // under the hold: the module is addressed the way it was defined, in the session it was defined in, and is no longer one this service defined.
    private async Task<DiscardResult> SendDiscardAsync(IRDCoreClientApp host, string moduleName, bool endProgram, CancellationToken token, Uri? root = null)
    {
        var moduleUri = root is null ? SymbolUri.Module(documents.WorkspaceRoot, moduleName) : SymbolUri.Module(root, moduleName);
        Sent();
        if (root is null)
        {
            EveryModuleIsAffected();
        }

        var result = await host.SendRequestAsync<HostDiscardParams, DiscardResult>(
            new HostDiscardParams { WorkspaceRoot = root, ModuleUri = moduleUri, ModuleName = moduleName, EndProgram = endProgram }, token);
        var definedFrom = DefinedFrom(root);
        lock (definedFrom)
        {
            definedFrom.Remove(moduleName);
        }

        LogIfEnabled(LogLevel.Information, $"🗑️ {moduleName}: {result.Discarded} symbol(s) discarded.");
        return result;
    }

    // a module the client supplies is what its text says it is, as a module of the workspace is: a shell's program has no header, and is a standard module.
    private static ModuleType KindOf(ModuleParseResult parseResult)
        => ModuleKinds.Of(parseResult, parseResult.SyntaxTree?.SourceLocation.Uri.AbsolutePath);

    public Task LoadModuleCodeAsync(string moduleName, ModuleParseResult parseResult, CancellationToken token)
    {
        EveryModuleIsAffected();
        var workspaceRoot = SymbolUri.Root(documents.WorkspaceRoot);
        var module = new ParsedModule(SymbolUri.Module(workspaceRoot, moduleName), moduleName, KindOf(parseResult), parseResult);
        return SendModuleCodeAsync(new SessionDefinition(SessionDefinitionPhase.Code, workspaceRoot, module, resolver, ImplicitScope, Replace: false), token,
            fromShell: true);
    }

    // the module's symbols are defined: the host composes it and loads its code, and says what is wrong with the code if it is not loaded - once for as long as
    // it fails the same way, for the module is sent again at every edit of it (ModuleLoadFailures). A module is known by its address; a shell's program, which
    // can be named as a module of the workspace is, by its own. A module of a referenced project is sent as its symbols are (SessionDefinition.Referenced).
    private async Task SendModuleCodeAsync(SessionDefinition definition, CancellationToken token, bool fromShell = false)
    {
        var moduleName = definition.Module.Name;
        Sent();
        var result = await orchestration.RuntimeEnvironment.SendRequestAsync<DefineSymbolsParams, DefineSymbolsResult>(
            definition.ToRequest(ParserJson.Of)!, token);

        switch (_loadFailures.Record((fromShell ? "shell " : string.Empty) + definition.Module.Uri.AbsoluteUri, result.CodeErrors))
        {
            case ModuleLoadChange.Failed:
                foreach (var error in result.CodeErrors)
                {
                    logger.LogWarning("📤 {module} was not loaded: {error}", moduleName, error);
                }
                break;

            case ModuleLoadChange.Recovered:
                LogIfEnabled(LogLevel.Information, $"📤 {moduleName} loads again.");
                break;
        }
    }

    // what the loads of the workspace as it was last composed failed with.
    private volatile ModuleLoadFailures _loadFailures = new();

    // the host the failures were reported to: another one has been told of none of them.
    private IRDCoreClientApp? _loadFailuresHost;

    public void SessionComposedAnew()
    {
        _loadFailures = new ModuleLoadFailures();

        Sent();
        EveryModuleIsAffected();

        // a session composed anew holds none of the modules it was given, and has none to take out.
        lock (_definedFrom)
        {
            _definedFrom.Clear();
        }
    }

    private void LogIfEnabled(LogLevel level, string message)
    {
        if (logger.IsEnabled(level))
        {
            logger.Log(level, "{message}", message);
        }
    }
}
