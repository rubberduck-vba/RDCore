using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Progress;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Diagnostics;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.LanguageServer.Diagnostics;

/// <summary>
/// Answers the language server's <c>textDocument/diagnostic</c> pull: parses the document, fans it
/// out to every diagnostics-provider extension over <c>rdcore/diagnostics/document</c>, aggregates
/// the results, and drops any that raced a later edit.
/// </summary>
internal interface IDocumentDiagnosticsService
{
    /// <summary>
    /// Whether an extension of the platform analyzes the code: one that diagnoses a document, or the modules of a project. Without one, the findings are the
    /// server's own (the edits a waiting program does not have, the modules the host refused, the branches left out), and no analyzer's.
    /// </summary>
    bool IsServed { get; }

    /// <summary>
    /// Every finding there is for a document: all the phases, awaited.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="previousResultId">The result id of the findings the client has, which are not sent again when the document has not changed since.</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <param name="progress">Where the steps of the analysis are reported: the parse, the semantic model, and each provider as it answers.</param>
    /// <exception cref="OmniSharp.Extensions.JsonRpc.RpcErrorException">
    /// The document changed while its findings were being found: <c>ContentModified</c> (<see cref="IncomingDocumentChanges.ContentModified"/>). What was found
    /// is of text that is not there any more, and no report is made of it: a report would carry a result id the client could send again, and be answered
    /// <c>unchanged</c> for findings it never had.
    /// </exception>
    Task<DocumentDiagnosticsResult> GetAsync(Uri documentUri, string? previousResultId, CancellationToken token, IProgress<WorkProgressStep>? progress = null);

    /// <summary>
    /// The findings of one phase of the analysis of a document, and nothing of the others (<see cref="AnalysisPhase"/>).
    /// </summary>
    /// <remarks>
    /// The static phase is ready as soon as the host has the module and does not wait for the facts that come of evaluating its code, which the runtime phase
    /// does. A caller that can show findings as they come asks for the phases in turn and shows each as it arrives; the answer for a document that moved on while
    /// it was being found is empty, and is of the version the document is at.
    /// </remarks>
    /// <param name="documentUri">The document.</param>
    /// <param name="phase">The phase to ask for.</param>
    /// <param name="token">A token that cancels the request.</param>
    Task<DocumentDiagnosticsResult> GetPhaseAsync(Uri documentUri, AnalysisPhase phase, CancellationToken token);

    /// <summary>
    /// Analyzes source that is not a workspace document, through the same providers.
    /// </summary>
    /// <remarks>
    /// There is no document to version, so there is no staleness gate and no result id: the caller
    /// supplied the source, so the answer cannot have raced an edit to it.
    /// </remarks>
    /// <param name="documentUri">The URI the analysis is addressed under.</param>
    /// <param name="source">The source to analyze.</param>
    /// <param name="token">A token that cancels the fan-out.</param>
    /// <param name="progress">Where the steps of the analysis are reported: the parse, the semantic model, and each provider as it answers.</param>
    /// <returns>The diagnostics, and how many providers answered.</returns>
    Task<(IReadOnlyList<Diagnostic> Diagnostics, int Providers)> AnalyzeFragmentAsync(Uri documentUri, string source, CancellationToken token, IProgress<WorkProgressStep>? progress = null);

    /// <summary>
    /// What the environment host's static pass found out about a module of a document (<see cref="AnalysisPhase.Static"/>), which does not wait for its code
    /// to be evaluated: the document's own module, or the module of one of its blocks (RD-VBAL §5.1).
    /// </summary>
    /// <param name="module">The module's address: the document's URI, or a block's under it (<see cref="RDCoreDocument.BlockUri(Uri, string)"/>).</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <returns>The module's semantics; <see langword="null"/> when the host does not have the document as a module, the document has no such block, or the
    /// host could not answer.</returns>
    Task<ModuleSemanticsDto?> SemanticsAsync(Uri module, CancellationToken token);

    /// <summary>
    /// Lets go of the answers kept for a document, so that the next request asks the providers again.
    /// </summary>
    /// <param name="documentUri">The document that was closed; <see langword="null"/> for every document: the settings of the providers changed.</param>
    void Forget(Uri? documentUri = null);

    /// <summary>
    /// The modules of each project of the workspace, the primary one first, as a provider is sent them when the project is diagnosed.
    /// </summary>
    /// <param name="phase">The phase of the analysis whose facts each module carries.</param>
    /// <param name="token">A token that cancels the request.</param>
    Task<IReadOnlyList<DiagnoseProjectModulesPayload>> ProjectModulesAsync(AnalysisPhase phase, CancellationToken token);

    /// <summary>
    /// Has the analyzers that read every module of a project at once read each project of the workspace, once it is loaded, and publishes the findings of
    /// each module they find something in, open or not. Only for a client that is pushed to: one that pulls has a project
    /// analyzed by its first pull of one of its modules.
    /// </summary>
    /// <param name="token">A token that ends the analysis, and the publications under way: the server is stopping.</param>
    Task TellProjectFindingsAsync(CancellationToken token);
}

/// <summary>
/// The outcome of a diagnostics pull. <see cref="ResultId"/> is of the version of the document, and of the workspace it is in
/// (<see cref="IWorkspaceRefresh.Generation"/>): the findings of a document that did not change change with what another module declares. When it equals the
/// client's <c>previousResultId</c> the report is <see cref="Unchanged"/> and carries no items.
/// </summary>
internal readonly record struct DocumentDiagnosticsResult(string ResultId, bool Unchanged, IReadOnlyList<Diagnostic> Diagnostics)
{
    public static DocumentDiagnosticsResult Fresh(int version, IReadOnlyList<Diagnostic> diagnostics, long generation = 0)
        => new(ResultIdOf(version, generation), Unchanged: false, diagnostics);

    public static DocumentDiagnosticsResult NotChanged(int version, long generation = 0)
        => new(ResultIdOf(version, generation), Unchanged: true, []);

    /// <summary>The result id of the findings of a document at a version, in the workspace at a generation.</summary>
    public static string ResultIdOf(int version, long generation) => $"v{version}.{generation}";
}

internal sealed class DocumentDiagnosticsService(
    IWorkspaceDocumentService documents,
    IParsingClientService parsing,
    IPlatformOrchestrationService orchestration,
    ISymbolSyncService symbols,
    IWorkspaceRefresh refresh,
    ILogger<DocumentDiagnosticsService> logger,
    IEditStatusMonitor? editStatus = null,
    IDisabledDiagnostics? disabled = null,
    ModuleLiveBranches? liveBranches = null,
    IWorkspaceProjects? projects = null,
    IDiagnosticsPublisher? publisher = null,
    Workspace.Services.IProjectFileService? projectFile = null,
    PlatformAnnotations? annotations = null,
    Func<SupportedLanguage>? language = null,
    RDCore.SDK.Server.Configuration.ILiveSettings? live = null,
    OpenFormDocuments? openForms = null) : IDocumentDiagnosticsService
{
    // the codes disabled for the workspace's documents, which the providers are sent: none when nothing says.
    private IReadOnlySet<RDCoreDiagnosticCode> Disabled => disabled?.Codes ?? new HashSet<RDCoreDiagnosticCode>();

    // the annotations the platform declares, which '@Ignore is read against: none until an extension declares them, and then none suppresses anything.
    private AnnotationCatalogue Catalogue => annotations?.Catalogue ?? new AnnotationCatalogue([]);

    public bool IsServed => DiagnosticsProviders().Length > 0 || ProjectModulesProviders().Length > 0;

    // what the core extension found the last time it was asked about each module.
    private readonly KeptAnswers _kept = new();

    // the workspace's generation when what is held was last matched against its documents.
    private long _prunedAt = -1;

    // whether a setting of the core extension was said, by the client or, before it said its settings, by the user's file: nothing is kept from then on. The
    // extension takes a change some time after it is told of it, and nothing says when: an answer given in between would be of the old settings.
    private volatile bool _configured;
    private volatile bool _looked;

    public void Forget(Uri? documentUri = null)
    {
        if (documentUri is null)
        {
            Look();
            Interlocked.Increment(ref _settingsRead);
        }

        _kept.Forget(documentUri);
    }

    private bool MayKeep()
    {
        if (!_looked)
        {
            Look();
        }

        return !_configured;
    }

    // _configured is only ever set to true, so a look that ends late undoes nothing; _looked is set after it, so that who sees it sees what was found.
    private void Look()
    {
        if (live?.Current.Keys.Any(key => key.StartsWith(CoreExtensionSettings, StringComparison.OrdinalIgnoreCase)) == true)
        {
            _configured = true;
        }

        _looked = true;
    }

    // how many times the settings of the extensions were said to have changed: part of the result id of a form's document.
    private long _settingsRead;

    // the section of the core extension's settings (DiagnosticsOptions.Section, which this server does not reference).
    private const string CoreExtensionSettings = "Diagnostics:";

    // nothing tells of a document that was deleted or renamed: what is held of it goes at the first request after the workspace changed.
    private void PruneOncePerChange()
    {
        var generation = refresh.Generation;
        if (Interlocked.Exchange(ref _prunedAt, generation) == generation)
        {
            return;
        }

        foreach (var gone in _kept.Documents.Where(document => !documents.TryGetDocument(document, out _)))
        {
            _kept.Drop(gone);
        }
    }

    public async Task<(IReadOnlyList<Diagnostic> Diagnostics, int Providers)> AnalyzeFragmentAsync(Uri documentUri, string source, CancellationToken token, IProgress<WorkProgressStep>? progress = null)
    {
        var providers = DiagnosticsProviders();
        if (providers.Length == 0)
        {
            return ([], 0);
        }

        progress?.Report(new WorkProgressStep(ProgressMessages.Parsing, 0));
        var parseResult = await parsing.ParseFragmentLiveAsync(documentUri, source, token);

        // a module the client supplied has no code in the host until it is put there: defined, and loaded - which is not run - so that the host's pass
        // analyzes it and has the facts to answer for it, as it has for a module of the workspace.
        progress?.Report(new WorkProgressStep(ProgressMessages.SemanticModel, ParsedShare));
        var phase = PhaseNow(AnalysisPhase.All);
        var moduleName = SymbolUri.ModuleNameOf(documentUri);
        var semantics = await AnalyzeInHostAsync(moduleName, parseResult, phase, token);
        // a module no project lists is the kind its text and its file say, and is named as the host has it.
        var kind = ModuleKinds.Of((DocClassType?)null, source, documentUri.IsAbsoluteUri ? documentUri.LocalPath : documentUri.OriginalString);
        var payload = new DiagnoseDocumentPayload(documentUri, 0, parseResult, semantics, phase)
        {
            DisabledCodes = DisabledFor(semantics),
            ModuleKind = kind,
            ModuleName = moduleName,
            // the module the host was just given as the client's own (AnalyzeInHostAsync), of the session and of no project.
            BelongsToNoProject = true,
        };
        // text the client supplied is never closed or deleted: nothing of it is kept.
        var reports = await ProvidersAsync(providers, documentUri, [payload], references: null, token, progress);

        return (IgnoreAnnotations.Apply(documentUri, parseResult, Aggregate(reports), phase, Disabled, Catalogue), providers.Length);
    }

    // how much of an analysis is done once the module is parsed, and once the semantic model is there: the providers take the rest of it, each their share.
    private const int ParsedShare = 20;
    private const int ModelShare = 50;

    // every provider asked at once of each module of the document, and each that answers for all of them reported: how many of them have.
    private async Task<IReadOnlyList<Diagnostic>[]> ProvidersAsync(
        IRDCoreClientApp[] providers, Uri documentUri, IReadOnlyList<DiagnoseDocumentPayload> payloads, IReadOnlyList<RDCoreReference>? references,
        CancellationToken token, IProgress<WorkProgressStep>? progress)
    {
        progress?.Report(new WorkProgressStep(string.Format(ProgressMessages.Providers, 0, providers.Length), ModelShare));

        if (references is not null)
        {
            PruneOncePerChange();
            _kept.Declares(documentUri, payloads.Select(payload => payload.DocumentUri.AbsoluteUri).ToHashSet(StringComparer.Ordinal));
        }

        // each is written once, and hashed only if some provider's answer may be kept.
        var modules = payloads.Select(payload =>
        {
            var json = new Lazy<string>(() => PlatformJson.Serialize(payload));
            return new AskedModule(payload, json, references is null ? null : new Lazy<byte[]>(() => KeptAnswers.InputOf(json.Value, references)));
        }).ToList();

        var answered = 0;
        var reports = await Task.WhenAll(providers.Select(async provider =>
        {
            var ofEachModule = await Task.WhenAll(modules.Select(module => KeptOrAskedAsync(provider, documentUri, module, token)));
            var count = Interlocked.Increment(ref answered);
            progress?.Report(new WorkProgressStep(string.Format(ProgressMessages.Providers, count, providers.Length), ModelShare + (100 - ModelShare) * count / providers.Length));
            return ofEachModule;
        }));
        return [.. reports.SelectMany(ofEachModule => ofEachModule)];
    }

    private sealed record AskedModule(DiagnoseDocumentPayload Payload, Lazy<string> Json, Lazy<byte[]>? Input);

    // the core extension answers from what it is sent and its own settings (MayKeep), so an answer stands until what is sent changes or the extension is
    // restarted. An analyzer of it that throws is left out of an answer that is kept: asked the same, it would throw again (running out of memory aside).
    // Another publisher's extension may answer from what cannot be compared (a file, what it remembers or asks the platform for), so it is asked every time.
    private async Task<IReadOnlyList<Diagnostic>> KeptOrAskedAsync(
        IRDCoreClientApp provider, Uri documentUri, AskedModule module, CancellationToken token)
    {
        if (module.Input is null || provider.ExtensionInfo?.IsCoreExtension != true || !MayKeep())
        {
            return await AnalyzeAsync(provider, documentUri, module.Json.Value, token) ?? [];
        }

        var question = new KeptAnswers.Question(provider, documentUri, module.Payload.DocumentUri.AbsoluteUri, module.Payload.Phase);
        var epoch = _kept.Epoch;
        var incarnation = provider.PlatformInfo;
        if (incarnation is not null && _kept.Find(question, module.Input.Value, incarnation) is { } kept)
        {
            return kept;
        }

        var found = await AnalyzeAsync(provider, documentUri, module.Json.Value, token);
        // one kept of a run that has ended since is never found again (Find).
        if (found is not null && incarnation is not null)
        {
            _kept.Keep(question, epoch, module.Input.Value, incarnation, found);
        }

        return found ?? [];
    }

    // the references of the project the document is a module of; none for a document of no project.
    private IReadOnlyList<RDCoreReference> ReferencesOf(WorkspaceDocument document)
        => ProjectOf(document)?.Project.ProjectInfo.References.ToArray() ?? [];

    // the project whose diagnostics the document has: none for a document of no project, whose root is empty, and no path to compare with a folder.
    private WorkspaceProject? ProjectOf(WorkspaceDocument document)
        => document.WorkspaceRoot.Length > 0 ? projects?.Projects.FirstOrDefault(each => WorkspacePaths.Same(each.Root, document.WorkspaceRoot)) : null;

    public async Task<DocumentDiagnosticsResult> GetAsync(Uri documentUri, string? previousResultId, CancellationToken token, IProgress<WorkProgressStep>? progress = null)
    {
        if (OpenFormDocuments.Is(documentUri))
        {
            return await OfFormDocumentAsync(documentUri, previousResultId, token);
        }

        var document = Resolve(documentUri);
        var version = document?.Version ?? 0;
        var generation = refresh.Generation;
        if (document is null || previousResultId == DocumentDiagnosticsResult.ResultIdOf(version, generation))
        {
            return document is null
                ? DocumentDiagnosticsResult.Fresh(version, [], generation)
                : DocumentDiagnosticsResult.NotChanged(version, generation);
        }

        return await AnalyzePhaseAsync(document, AnalysisPhase.All, token, progress) ?? throw IncomingDocumentChanges.ContentModified();
    }

    // what the core extension finds in the document of an RDForms form, which is not a module: the form is all it is sent, with no code. The findings are of
    // that text and the settings alone, and so is their result id: a change of another document asks the extension nothing about this one.
    private async Task<DocumentDiagnosticsResult> OfFormDocumentAsync(Uri documentUri, string? previousResultId, CancellationToken token)
    {
        // with no result id, so that the next pull looks again: there is no form yet, or nobody answered.
        var nothing = new DocumentDiagnosticsResult(string.Empty, Unchanged: false, []);
        var path = DocumentUri.From(documentUri).GetFileSystemPath();
        if (documents.GetAllDocuments().FirstOrDefault(document => document.Id.Uri.GetFileSystemPath() is var module
                && ProjectModuleKinds.IsRDFormsModule(module) && WorkspacePaths.Same(FormDesigner.RDFormsDocumentOf(module), path)) is not { } form
            || TextOf() is not { IsEmpty: false } text)
        {
            return nothing;
        }

        var resultId = ResultIdOf(text);
        if (resultId == previousResultId)
        {
            return new(resultId, Unchanged: true, []);
        }

        if (DiagnosticsProviders().FirstOrDefault(provider => provider.ExtensionInfo?.IsCoreExtension == true) is not { } core
            || FormDesigner.Read(form.RelativePath, form.Text, text, out _) is not { } designer)
        {
            return nothing;
        }

        var payload = new DiagnoseDocumentPayload(documentUri, 0, new ModuleParseResult { Designer = designer }, null, AnalysisPhase.Static)
        {
            DisabledCodes = [.. Disabled],
            ModuleKind = ParsingClientService.ModuleTypeOf(form),
            ModuleName = form.Name,
        };
        var found = await AnalyzeAsync(core, documentUri, PlatformJson.Serialize(payload), token);
        return ResultIdOf(TextOf()) != resultId ? throw IncomingDocumentChanges.ContentModified()
            : found is null ? nothing
            : new(resultId, Unchanged: false, found);

        // as the client has it open, or as it was saved.
        ReadOnlyMemory<byte> TextOf() => openForms?.Of(path) is { } open ? System.Text.Encoding.UTF8.GetBytes(open.Text)
            : documents.TryGetDocument(form!.Id.Uri.ToUri(), out var current) ? current.Companion : default;

        string ResultIdOf(ReadOnlyMemory<byte> ofText) => "form:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            [.. ofText.Span, .. System.Text.Encoding.UTF8.GetBytes($"\n{Interlocked.Read(ref _settingsRead)} {string.Join(' ', Disabled.Select(code => code.ToString()).Order())}")]));
    }

    // MS-VBAL §3.4: a module read from its live lines is redefined in the host from that parse, and the host's facts are not joined to its tree before it is.
    private async Task<ModuleParseResult> ParseRedefinedAsync(Uri documentUri, CancellationToken token)
    {
        _ = await parsing.ParseDocumentAsync(documentUri, token);
        await parsing.WhenRedefinedAsync(documentUri, token);
        return await parsing.ParseDocumentAsync(documentUri, token);
    }

    public async Task<ModuleSemanticsDto?> SemanticsAsync(Uri module, CancellationToken token)
    {
        var documentUri = RDCoreDocument.FileOf(module);
        if (Resolve(documentUri) is not { } document || !IsHostModule(document))
        {
            return null;
        }

        // the host has a module under the name RD-VBA gives it: a block's is its header's.
        var parseResult = await ParseRedefinedAsync(documentUri, token);
        if (new RDCoreDocument(documentUri, parseResult).NameOf(module) is not { } moduleName)
        {
            return null;
        }

        return await SemanticsOfAsync(moduleName, SemanticsRootOf(document, isHostModule: true) is { } root ? SymbolUri.Module(root, moduleName) : null, AnalysisPhase.Static, token);
    }

    public async Task<DocumentDiagnosticsResult> GetPhaseAsync(Uri documentUri, AnalysisPhase phase, CancellationToken token)
    {
        var document = Resolve(documentUri);
        return document is null
            ? DocumentDiagnosticsResult.Fresh(0, [], refresh.Generation)
            : await AnalyzePhaseAsync(document, phase, token) ?? DocumentDiagnosticsResult.Fresh(Resolve(documentUri)?.Version ?? 0, [], refresh.Generation);
    }

    // what is found of the document; nothing, when it moved on while it was being found.
    private async Task<DocumentDiagnosticsResult?> AnalyzePhaseAsync(WorkspaceDocument document, AnalysisPhase phase, CancellationToken token, IProgress<WorkProgressStep>? progress = null)
    {
        var documentUri = document.Id.Uri.ToUri();
        var version = document.Version;

        // the findings are of the workspace as it is when they are looked for: one that changes while they are is another result.
        var generation = refresh.Generation;

        phase = PhaseNow(phase);
        if (phase == 0)
        {
            return DocumentDiagnosticsResult.Fresh(version, [], generation);
        }

        // the edits a program that waits does not have are the server's own finding, which no extension is needed for; they are told once, by the static phase,
        // which a client pushed to has published before the runtime phase adds to it.
        var isHostModule = IsHostModule(document);
        var tellsEdits = isHostModule && phase.HasFlag(AnalysisPhase.Static);

        var providers = DiagnosticsProviders();
        if (!IsServed)
        {
            var cached = parsing.TryGetCached(documentUri, out var parsed) ? parsed : null;
            IReadOnlyList<Diagnostic> own =
            [
                .. tellsEdits ? EditsNotApplied(document, cached) : [], .. RefusalsOf(RefusedOf(document, token), document, phase),
                .. LeftOutOf(document, phase), .. WithoutProjectOf(document, phase), .. FormLibraryOf(document, cached, phase),
            ];
            own = cached is not null ? IgnoreAnnotations.Apply(documentUri, cached, own, phase, Disabled, Catalogue) : own;
            return DocumentDiagnosticsResult.Fresh(version, own.Count == 0 ? [] : InTheTextOf(document, own), generation);
        }

        progress?.Report(new WorkProgressStep(ProgressMessages.Parsing, 0));
        var parseResult = await ParseRedefinedAsync(documentUri, token);
        // the module is named the way the workspace sync names it when it defines it in the host. The host answers a request for the static phase at once, and one
        // for the runtime phase when it has evaluated the code: the phases are asked for apart so that what is ready is not kept waiting for what is not. A document
        // that is no file is no module the host has - one of the workspace may have its name - and is analyzed for its syntax alone.
        progress?.Report(new WorkProgressStep(ProgressMessages.SemanticModel, ParsedShare));
        var refused = RefusedOf(document, token);
        var payloads = await ModulesOfAsync(document, parseResult, refused, phase, semantics: true, token);

        var reports = await ProvidersAsync(providers, documentUri, payloads, ReferencesOf(document), token, progress);

        // what the analyzers of the project's modules find in this one is among its findings, which are of the project as it is now.
        var ofProject = await ProjectModulesFindingsAsync(document, phase, token);

        // the document moved under us while providers were running — the report would be stale, so drop it.
        var currentVersion = Resolve(documentUri)?.Version ?? 0;
        if (currentVersion != version)
        {
            logger.LogInformation("🔎 {uri}: diagnostics for v{stale} dropped, document is at v{current}.",
                documentUri, version, currentVersion);
            return null;
        }

        // what the annotations suppress is dropped once every provider has answered: the analyzers ran, and their findings are not published.
        var found = IgnoreAnnotations.Apply(documentUri, parseResult,
            [.. Aggregate([.. reports, ofProject]), .. tellsEdits ? EditsNotApplied(document, parseResult) : [], .. RefusalsOf(refused, document, phase),
                .. LeftOutOf(document, phase), .. WithoutProjectOf(document, phase), .. FormLibraryOf(document, parseResult, phase)], phase, Disabled, Catalogue);
        return DocumentDiagnosticsResult.Fresh(version, InTheTextOf(document, found), generation);
    }

    // each module of the document as a provider is sent it, at the version the document is at; with what the host found out about it, when asked for.
    private async Task<IReadOnlyList<DiagnoseDocumentPayload>> ModulesOfAsync(WorkspaceDocument document, ModuleParseResult parseResult,
        IReadOnlyDictionary<string, IReadOnlyList<(string ModuleName, VBCompileErrorInfo Error)>> refused, AnalysisPhase phase, bool semantics,
        CancellationToken token)
    {
        // the module is named the way the workspace sync names it when it defines it in the host. The host answers a request for the static phase at once, and
        // one for the runtime phase when it has evaluated the code: the phases are asked for apart so that what is ready is not kept waiting for what is not. A
        // document that is no file is no module the host has - one of the workspace may have its name - and is analyzed for its syntax alone.
        // the host runs the primary project, and analyzes every other project in a session of its own: a module is asked for by its address, under the root of
        // the project that loaded it first, which is the primary project for a file the primary project lists. A document that is not a file is the client's
        // alone, and none of the host's.
        // A file of blocks is the text of several modules (RD-VBAL §5.1): each is analyzed on its own, from its own part of the parse and what the host found
        // out about it, addressed by its own URI. A syntax error is in one module, so each is told once.
        var documentUri = document.Id.Uri.ToUri();
        var file = new RDCoreDocument(documentUri, parseResult);
        // each is the kind the workspace has it: the file's own module what the project and its text say, a block's module its block's.
        IReadOnlyList<(Uri Uri, string Name, ModuleType Kind)> modules =
        [
            (documentUri, parseResult.SyntaxTree?.GetDeclaredName() ?? document.Name, ParsingClientService.ModuleTypeOf(document)),
            .. parseResult.BlockModules.Select(block => (block.Uri, block.Name, block.Kind)).DistinctBy(block => block.Uri),
        ];
        // a module its project refuses, one whose name another module of the project has, is none the host has: what it has
        // of that name, if anything, is another module. Only that module's semantics are left out.
        var isHostModule = IsHostModule(document);
        var root = SemanticsRootOf(document, isHostModule);
        // a program of the BASIC (a .rdc file) belongs to no project, which lists none (RD-VBAL §2.2.3), whoever opens it: the shell, whose program it
        // is, an editor, or a workspace that holds the file; and so does a document no project lists, which is a project of its own (WorkspaceDocument.IsLone).
        // What is about a module's place in a project (its name as the project's other modules see it, the folder it is filed under) is not about it, as it is
        // not about the shell's program that ANALYZE sends (AnalyzeFragmentAsync).
        var belongsToNoProject = document.IsLone || BasicProgramText.IsProgram(document.Id.Uri.GetFileSystemPath());
        return await Task.WhenAll(modules.Select(async module =>
        {
            var found = !semantics || refused.Values.Any(errors => errors.Any(each => string.Equals(each.ModuleName, module.Name, StringComparison.OrdinalIgnoreCase)))
                ? null
                : root is not null ? await SemanticsOfAsync(module.Name, SymbolUri.Module(root, module.Name), phase, token)
                : isHostModule ? await SemanticsOfAsync(module.Name, null, phase, token)
                : null;
            return new DiagnoseDocumentPayload(module.Uri, document.Version, file.ParseOf(module.Uri)!, found, phase)
            {
                DisabledCodes = DisabledFor(found),
                ModuleKind = module.Kind,
                ModuleName = module.Name,
                BelongsToNoProject = belongsToNoProject,
            };
        }));
    }

    // the codes whose analyzers state something of a module that its model decides: a name the handler of an event or the member of an interface is given
    // is not the code's to choose, and which members those are is the model's to say. Without one such an analyzer cannot tell, and says it of every one:
    // RDC00104, RDC00201, RDC01001, RDC01002 and RDC01017 (the ids of RDCoreDiagnosticId).
    private static readonly int[] WithoutAModelUnsaid = [104, 201, 1001, 1002, 1017];

    // the codes disabled for the workspace, and for a module the host has no model of (not synced yet, a module it does not have, a host that does not analyze)
    // those that need one.
    private RDCoreDiagnosticCode[] DisabledFor(ModuleSemanticsDto? semantics)
        => [.. Disabled, .. semantics is null ? WithoutAModelUnsaid.Select(id => new RDCoreDiagnosticCode(RDCoreDiagnosticCode.CorePrefix, id)) : []];

    // RDC01007, of a form whose designer's library the project does not reference, at the form's first line: the controls of a form and the members of its
    // class are names of that library, and are none of the code's without it. The static phase tells it, with the fix that references the library.
    private IEnumerable<Diagnostic> FormLibraryOf(WorkspaceDocument document, ModuleParseResult? parse, AnalysisPhase phase)
    {
        if (!phase.HasFlag(AnalysisPhase.Static) || Disabled.Contains(HostLibraryNotReferenced) || UnreferencedLibraryOfForm(document, parse) is not { } library)
        {
            yield break;
        }

        var start = new SourcePosition(0, 0);
        yield return Findings.FromAnalyzerFinding(new AnalyzerFinding(HostLibraryNotReferenced, new SourceRange(start, start), DiagnosticSeverity.Error,
            string.Format(WorkspaceMessages.FormLibraryNotReferenced, parse?.SyntaxTree?.GetDeclaredName() ?? document.Name, library))
        {
            Fixes = new DiagnosticFixes
            {
                Project = new ProjectFix
                {
                    Title = string.Format(WorkspaceMessages.FormLibraryNotReferenced_Fix, library),
                    Changes = [ProjectChange.AddReference(library)],
                },
            },
        });
    }

    // the library the designer of a form says its class is of, when the project the module is of does not reference it, and the language does not: the
    // form's controls and the members of its class are names of that library. Nothing for a module with no designer, and for the designers whose class is
    // not a library's the project references (an RDForms form is the platform's own).
    private string? UnreferencedLibraryOfForm(WorkspaceDocument document, ModuleParseResult? parse)
    {
        if (parse?.Designer is not { Kind: FormDesignerKind.MSForms or FormDesignerKind.VisualBasic6, Class.Library: { Length: > 0 } library }
            || ProjectOf(document) is not { } project)
        {
            return null;
        }

        var info = project.Project.ProjectInfo;
        var implicitly = language?.Invoke().ImplicitReferencesOf([.. (info.Modules ?? []).Select(module => module?.RelativeUri)]) ?? [];
        return info.References.Concat(implicitly.Select(name => new RDCoreReference { Name = name }))
            .Any(reference => string.Equals(reference.Name, library, StringComparison.OrdinalIgnoreCase))
                ? null
                : library;
    }

    private static readonly RDCoreDiagnosticCode HostLibraryNotReferenced = new(RDCoreDiagnosticCode.CorePrefix, 1007);

    // the errors of the modules the document's project refuses, by the document each is in (ProjectModules.Refused); none for a document of no project.
    private IReadOnlyDictionary<string, IReadOnlyList<(string ModuleName, VBCompileErrorInfo Error)>> RefusedOf(
        WorkspaceDocument document, CancellationToken token)
        => document.WorkspaceRoot.Length > 0
            ? ProjectModules.Refused(documents, parsing, document.WorkspaceRoot, token)
            : new Dictionary<string, IReadOnlyList<(string ModuleName, VBCompileErrorInfo Error)>>();

    // VBC09386 written in the document, which the language server reports itself: a refused module is not the host's, so no analysis
    // of it has them. The static phase says them.
    private static IEnumerable<Diagnostic> RefusalsOf(
        IReadOnlyDictionary<string, IReadOnlyList<(string ModuleName, VBCompileErrorInfo Error)>> refused, WorkspaceDocument document, AnalysisPhase phase)
        => phase.HasFlag(AnalysisPhase.Static) && refused.TryGetValue(document.Id.Uri.ToUri().AbsoluteUri, out var errors)
            ? errors.Select(each => Findings.FromVBCompileError(each.Error))
            : [];

    // the phases of the analysis that are of the code as it runs: none of what comes of evaluating it while a program waits in break mode - the host holds the
    // redefinitions that would free what the program holds, and applies them when it is run again, so the code the evaluation would be of is neither the code
    // that runs nor the code that will. A pull answers without them, and a client that was told them is told again once the program goes on, ends or is reset
    // (IEditStatusMonitor.Changed).
    // a module the host has: a file of the primary project, or any file of a workspace that has no root.
    private bool IsHostModule(WorkspaceDocument document)
        => !document.IsLone
            && (documents.WorkspaceRoot.Length == 0 || document.Projects.Any(root => WorkspacePaths.Same(root, documents.WorkspaceRoot)));

    private AnalysisPhase PhaseNow(AnalysisPhase phase) => editStatus?.Current.Suspended == true ? phase & ~AnalysisPhase.Runtime : phase;

    // RDC20001: each edit of a module of the document the program that waits does not have, where the edited declaration is now - an edit of the module as a
    // whole, or of a declaration that is gone, on the module's first line, which is a block's header. None when the code is disabled.
    private IEnumerable<Diagnostic> EditsNotApplied(WorkspaceDocument document, ModuleParseResult? parse)
    {
        if (editStatus is null || Disabled.Contains(EditNotApplied))
        {
            yield break;
        }

        IReadOnlyList<(string Name, int Line)> modules =
            [(parse?.SyntaxTree?.GetDeclaredName() ?? document.Name, 0), .. parse?.BlockModules.Select(block => (block.Name, block.Range.Start.Line)) ?? []];
        var lines = document.Text.Split('\n');
        foreach (var edit in editStatus.Current.Edits)
        {
            var named = edit.ModuleUri is { } uri ? SymbolUri.ModuleNameOf(uri) : null;
            if (modules.FirstOrDefault(module => string.Equals(module.Name, named, StringComparison.OrdinalIgnoreCase)) is not { Name: not null } module)
            {
                continue;
            }

            var firstLine = module.Line < lines.Length ? lines[module.Line].TrimEnd('\r').Length : 0;
            var range = edit.Range ?? new SourceRange(new SourcePosition(module.Line, 0), new SourcePosition(module.Line, firstLine));
            // the reason is the host's, in the language of the user interface.
            yield return Findings.FromAnalyzerFinding(new AnalyzerFinding(EditNotApplied, range, DiagnosticSeverity.Information,
                string.Format(DebuggerMessages.EditNamed, edit.Name, edit.Reason)));
        }
    }

    // a core diagnostic the language server reports itself: the core extension's registry of RDC codes names it EditNotApplied.
    private static readonly RDCoreDiagnosticCode EditNotApplied = new(RDCoreDiagnosticCode.CorePrefix, 20001);

    // RDC01026, MS-VBAL §3.4: each branch of the document's #If blocks that the host evaluated as not live when it last defined the module's symbols from
    // the text as it reads now, over its whole lines: from the start of the line after its directive to the end of the line before the next one. A block
    // written in a dead branch is in its lines; a branch of no line is none. The static phase tells them; none when the code is disabled, or what is dead is
    // not known.
    private IEnumerable<Diagnostic> LeftOutOf(WorkspaceDocument document, AnalysisPhase phase)
    {
        if (!phase.HasFlag(AnalysisPhase.Static) || Disabled.Contains(LeftOut)
            || liveBranches?.DeadBranchesOf(document.Id.Uri.ToUri()) is not { Count: > 0 } dead)
        {
            yield break;
        }

        // a branch's range runs to the start of the line of the directive after it, and is of the parse: a program of the BASIC has a header its text does
        // not.
        var lines = document.Text.Split('\n');
        var header = BasicProgramText.IsProgram(document.Id.Uri.GetFileSystemPath()) ? BasicProgramText.HeaderLines : 0;
        foreach (var branch in dead.Select(location => location.Range).Where(range => !range.IsEmpty))
        {
            var last = branch.End.Character == 0 ? branch.End.Line - 1 : branch.End.Line;
            var length = last - header is var line && line >= 0 && line < lines.Length ? lines[line].TrimEnd('\r').Length : 0;
            var range = new SourceRange(new SourcePosition(branch.Start.Line, 0), new SourcePosition(last, length));
            yield return Findings.FromAnalyzerFinding(new AnalyzerFinding(LeftOut, range, DiagnosticSeverity.Hint, DeadBranchMessages.LeftOut)
            {
                Tags = [DiagnosticTag.Unnecessary],
            });
        }
    }

    // a module of a workspace whose project file cannot be read is analyzed alone, and says so, with the reader's reason, at the start of its text: what it
    // finds of the types and members of other modules is not missing because there is nothing wrong with them.
    private IEnumerable<Diagnostic> WithoutProjectOf(WorkspaceDocument document, AnalysisPhase phase)
    {
        if (document.IsLone || !phase.HasFlag(AnalysisPhase.Static) || Disabled.Contains(ProjectFileDiagnostics.ProjectFileUnreadable)
            || projectFile?.Unreadable is not { } unreadable)
        {
            yield break;
        }

        yield return Findings.FromAnalyzerFinding(new AnalyzerFinding(
            ProjectFileDiagnostics.ProjectFileUnreadable, SourceRange.Empty, DiagnosticSeverity.Warning,
            string.Format(WorkspaceMessages.ModuleWithoutProject, unreadable.Reason)));
    }

    // a core diagnostic the language server reports itself: the core extension's registry of RDC codes names it CodeLeftOutByConditionalCompilation.
    private static readonly RDCoreDiagnosticCode LeftOut = new(RDCoreDiagnosticCode.CorePrefix, 1026);

    private static readonly DiagnosticFactory Findings = new();

    // puts a module the host does not have where the host can analyze it, and asks it for what it found out: nothing when the host does not run the pass,
    // and nothing when it could not be told of the module.
    private async Task<ModuleSemanticsDto?> AnalyzeInHostAsync(string moduleName, ModuleParseResult parseResult, AnalysisPhase phase, CancellationToken token)
    {
        if (orchestration.RuntimeEnvironment?.PlatformInfo?.Provides<SemanticAnalysis>() != true)
        {
            return null;
        }

        // the host holds one module by this name, which the workspace may be sending its own text of (the shell's scaffold of the program is one): what is asked
        // about is what was sent only if nothing else is sent until the answer is in, the evaluation of the code included.
        await using var hold = await symbols.HoldAsync(token);
        Uri moduleUri;
        try
        {
            // the module is the client's own, of the session, which the project of the workspace does not list: the host has no module of that name until
            // it is told (DefineSymbolsParams.SessionModule), and loads the code of none it has not.
            moduleUri = await symbols.SyncModuleAsync(moduleName, parseResult, token, sessionModule: true);
            await symbols.LoadModuleCodeAsync(moduleName, parseResult, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "🔎 The environment host could not be given {module} to analyze.", moduleName);
            return null;
        }

        return await SemanticsOfAsync(moduleName, moduleUri, phase, token);
    }

    // the root a document's module is addressed under in the host: the primary project's, for a module the host runs, and that of the project that loaded it
    // first, for one the host analyzes apart; none for a server with no workspace, whose modules are asked for by their name, and for a project the host does
    // not analyze.
    private Uri? SemanticsRootOf(WorkspaceDocument document, bool isHostModule)
    {
        // a document that is a module of no project is a project of its own, which the host analyzes in a session of its own, composed when the language
        // server synchronizes the document (SymbolSyncService.SyncDocumentAsync): this asks and composes nothing.
        if (document.IsLone)
        {
            return orchestration.RuntimeEnvironment?.PlatformInfo?.Provides<ProjectAnalysis>() == true ? document.ProjectRoot : null;
        }

        if (documents.WorkspaceRoot.Length == 0)
        {
            return null;
        }

        if (isHostModule)
        {
            return SymbolUri.Root(documents.WorkspaceRoot);
        }

        return orchestration.RuntimeEnvironment?.PlatformInfo?.Provides<ProjectAnalysis>() == true
            ? SymbolUri.Root(document.WorkspaceRoot)
            : null;
    }

    // what the environment host's semantic analysis pass found out about the module, which is what an analyzer decides what to say of; nothing when the host
    // does not run the pass, has not loaded the module, or could not answer: a diagnostics extension still has the syntax tree to go on.
    private async Task<ModuleSemanticsDto?> SemanticsOfAsync(string moduleName, Uri? moduleUri, AnalysisPhase phase, CancellationToken token)
    {
        var host = orchestration.RuntimeEnvironment;
        if (host?.PlatformInfo?.Provides<SemanticAnalysis>() != true)
        {
            return null;
        }

        try
        {
            var result = await host.SendRequestAsync<HostSemanticsParams, HostSemanticsResult>(
                new HostSemanticsParams { ModuleName = moduleName, ModuleUri = moduleUri, Phase = phase }, token);
            return PlatformJson.Deserialize<SemanticsPayload>(result.Json).Modules.FirstOrDefault();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "🔎 The environment host could not answer for the semantics of {module}.", moduleName);
            return null;
        }
    }

    // what the providers found is where it is in the module the document is, which for a program of the BASIC has a header the text does not: the client has the text.
    private static IReadOnlyList<Diagnostic> InTheTextOf(WorkspaceDocument document, IReadOnlyList<Diagnostic> found)
        => BasicProgramText.IsProgram(document.Id.Uri.GetFileSystemPath())
            ? [.. found.Select(diagnostic => diagnostic with { Range = BasicProgramText.ToTextRange(diagnostic.Range) })]
            : found;

    // registered capabilities decide who provides diagnostics; today that is only RDCore.Diagnostics.
    private IRDCoreClientApp[] DiagnosticsProviders() => [.. orchestration.Extensions
        .Where(extension => extension.ExtensionInfo?.Provides<DiagnoseDocument>() == true)];

    // the same finding from two providers is one finding.
    private static IReadOnlyList<Diagnostic> Aggregate(IEnumerable<IReadOnlyList<Diagnostic>> reports) => [.. reports
        .SelectMany(report => report)
        .GroupBy(diagnostic => (diagnostic.Range, diagnostic.Code, diagnostic.Source, diagnostic.Message))
        .Select(group => group.First())];

    // null when the provider did not answer: it has nothing to say this time, and nothing to keep.
    private async Task<IReadOnlyList<Diagnostic>?> AnalyzeAsync(
        IRDCoreClientApp provider, Uri documentUri, string payloadJson, CancellationToken token)
    {
        var name = provider.ExtensionInfo?.Title ?? "extension";
        try
        {
            await provider.WaitForReadyAsync(token);
            var response = await provider.SendRequestAsync<DiagnoseDocumentParams, DiagnoseDocumentResult>(
                new DiagnoseDocumentParams { Json = payloadJson }, token);

            return response?.Diagnostics is { } diagnostics ? ExtensionFindings.Admit(provider.ExtensionInfo, [.. diagnostics], logger) : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // one provider failing must not sink the others' diagnostics.
            logger.LogWarning(exception, "❌ {provider} diagnostics provider failed for {uri}.", name, documentUri);
            return null;
        }
    }

    // no DidChangeTextDocument handler yet, so the version only moves on reload/rename today; the gate
    // is in place so a future edit that bumps WorkspaceDocument.Version invalidates the next pull.
    private WorkspaceDocument? Resolve(Uri documentUri)
        => documents.TryGetDocument(documentUri, out var document) ? document : null;

    // what the analyzers that read every module of a project at once find (rdcore/diagnostics/projectModules, RD-VBAL §2.6.4) is a finding of one module that
    // comes of another, which an edit of either changes. What the providers answered of a project the last time they were asked, by the provider, and what that
    // makes of each document. A project has a run of the syntax trees alone, and one of the semantics for each phase.
    private sealed class ProjectRun
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public IReadOnlyDictionary<IRDCoreClientApp, ProviderAnswer> Answers { get; set; } = new Dictionary<IRDCoreClientApp, ProviderAnswer>();

        public IReadOnlyDictionary<Uri, IReadOnlyList<Diagnostic>> Found { get; set; } = new Dictionary<Uri, IReadOnlyList<Diagnostic>>();
    }

    // Stamp: of the workspace as it was when asked; null, in the run of the trees, for an extension that does not say which analyzers read semantics (such as
    // one built on an SDK before RDCore.SDK 0.6.2-alpha), which is not sent the trees again. Sent: the HasSemantics of the payload it answered. Failures: the
    // requests that failed since the last that did not. SemanticsFor: the phases it wants to be sent with semantics.
    private sealed record ProviderAnswer(string? Stamp, bool? Sent, int Failures, AnalysisPhase? SemanticsFor,
        IReadOnlyList<(Uri Document, int SourceVersion, IReadOnlyList<Diagnostic> Diagnostics)> Modules);

    // each project's runs, by its folder and the phase; All is the run of the syntax trees.
    private readonly Dictionary<AnalysisPhase, Dictionary<string, ProjectRun>> _projectRuns = [];

    // the extensions that have analyzers of every module of a project.
    private IRDCoreClientApp[] ProjectModulesProviders() => [.. orchestration.Extensions
        .Where(extension => extension.ExtensionInfo?.Provides<DiagnoseProjectModules>() == true)];

    // what the analyzers of every module of the document's project find in the document, in the phases asked for: none for a document of no project.
    private async Task<IReadOnlyList<Diagnostic>> ProjectModulesFindingsAsync(WorkspaceDocument document, AnalysisPhase phase, CancellationToken token)
    {
        var providers = ProjectModulesProviders();
        return providers.Length == 0 || document.WorkspaceRoot.Length == 0
            ? []
            : await ProjectFindingsAsync(document.WorkspaceRoot, phase, providers, document.Id.Uri.ToUri(), CancellationToken.None, token);
    }

    public async Task TellProjectFindingsAsync(CancellationToken token)
    {
        var providers = ProjectModulesProviders();
        if (publisher?.IsEnabled != true || providers.Length == 0)
        {
            return;
        }

        try
        {
            var roots = documents.GetAllDocuments().Select(document => document.WorkspaceRoot).Where(root => root.Length > 0).Distinct(WorkspacePaths.Comparer);
            foreach (var root in roots.ToList())
            {
                _ = await ProjectFindingsAsync(root, PhaseNow(AnalysisPhase.All), providers, asking: null, retelling: token, token);
            }
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(exception, "❌ The projects of the workspace could not be analyzed once it was loaded.");
        }
    }

    // what the providers find of a project in the phases asked for, in the document asked about. Every provider is sent the syntax trees, once for a change;
    // the semantics of a phase only to those whose answer asks for them, and to those that do not say (ProviderAnswer.SemanticsFor).
    private async Task<IReadOnlyList<Diagnostic>> ProjectFindingsAsync(
        string root, AnalysisPhase phase, IRDCoreClientApp[] providers, Uri? asking, CancellationToken retelling, CancellationToken token)
    {
        // the findings of the trees are the static phase's: without it they are not in this answer, so the document asked about is told of a change too.
        var isStatic = phase.HasFlag(AnalysisPhase.Static);
        var trees = await ProjectRunAsync(
            root, AnalysisPhase.All, [.. providers.Select(provider => (provider, (bool?)false))], isStatic ? asking : null, retelling, token);

        var found = new List<Diagnostic>();
        if (isStatic && asking is not null)
        {
            found.AddRange(trees.Found.GetValueOrDefault(asking) ?? []);
        }

        foreach (var each in new[] { AnalysisPhase.Static, AnalysisPhase.Runtime }.Where(each => phase.HasFlag(each)))
        {
            // asked even of nobody: what a check found before it stopped asking for the semantics goes then.
            var asked = providers
                .Select(provider => (provider, wants: trees.Answers[provider].SemanticsFor))
                .Where(one => one.wants is null || one.wants.Value.HasFlag(each))
                .Select(one => (one.provider, (bool?)(one.wants is null ? null : true)))
                .ToList();
            var ofPhase = await ProjectRunAsync(root, each, asked, asking, retelling, token);
            if (asking is not null)
            {
                found.AddRange(ofPhase.Found.GetValueOrDefault(asking) ?? []);
            }

            await SayingNowAsync(trees.Run, ofPhase.Answers, token);
        }

        return found;
    }

    // an extension that did not say what its analyzers read, and now answers a request that does not say either: it was rebuilt. Its answer to the trees is
    // taken as of that request's, so that nothing is asked again until something changes, and it is sent the trees then.
    private static async Task SayingNowAsync(ProjectRun trees, IReadOnlyDictionary<IRDCoreClientApp, ProviderAnswer> answers, CancellationToken token)
    {
        var saying = answers.Where(answer => answer.Value is { Sent: null, SemanticsFor: not null }).ToList();
        if (saying.Count == 0)
        {
            return;
        }

        await trees.Gate.WaitAsync(token);
        try
        {
            var updated = new Dictionary<IRDCoreClientApp, ProviderAnswer>(trees.Answers);
            foreach (var (provider, answer) in saying)
            {
                // only an answer that says nothing: the trees may have been sent again since, and that answer is of its own stamp.
                if (updated.TryGetValue(provider, out var older) && older.SemanticsFor is null)
                {
                    updated[provider] = older with { Stamp = answer.Stamp };
                }
            }

            trees.Answers = updated;
        }
        finally
        {
            trees.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<DiagnoseProjectModulesPayload>> ProjectModulesAsync(AnalysisPhase phase, CancellationToken token)
    {
        // the projects the workspace loaded, the primary one first; without a project list, the folders its documents are modules of.
        IEnumerable<string> roots = projects?.Projects.Select(project => project.Root)
            ?? documents.GetAllDocuments().Where(module => module.IsFile).SelectMany(module => module.Projects);
        var payloads = new List<DiagnoseProjectModulesPayload>();
        foreach (var root in roots.Distinct(WorkspacePaths.Comparer))
        {
            payloads.Add(await ProjectPayloadAsync(root, ModulesOfProject(root), phase, semantics: true, token));
        }

        return payloads;
    }

    // a module of the project is a file it lists; its findings are of the project that loaded it first, which is the one whose diagnostics it has.
    private List<WorkspaceDocument> ModulesOfProject(string root)
        => [.. documents.GetAllDocuments()
            .Where(module => module.IsFile && module.Projects.Any(project => WorkspacePaths.Same(project, root)))
            .OrderBy(module => module.Id.Uri.ToUri().AbsoluteUri, StringComparer.Ordinal)];

    // the project's modules as a provider is sent them, each at the version it is at.
    private async Task<DiagnoseProjectModulesPayload> ProjectPayloadAsync(string root, IReadOnlyList<WorkspaceDocument> modules, AnalysisPhase phase,
        bool semantics, CancellationToken token)
    {
        // every module is parsed before any is looked at for the modules its project refuses, which the parses there are decide.
        var parsed = new List<(WorkspaceDocument Module, ModuleParseResult Parse)>();
        foreach (var module in modules)
        {
            parsed.Add((module, await parsing.ParseDocumentAsync(module.Id.Uri.ToUri(), token)));
        }

        // a refused module's semantics are left out: with no semantics to send, the refused are not looked for; otherwise once for each project of the modules.
        var none = new Dictionary<string, IReadOnlyList<(string ModuleName, VBCompileErrorInfo Error)>>();
        var refused = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<(string ModuleName, VBCompileErrorInfo Error)>>>(WorkspacePaths.Comparer);
        var payloads = new List<DiagnoseDocumentPayload>();
        foreach (var (module, parse) in parsed)
        {
            IReadOnlyDictionary<string, IReadOnlyList<(string ModuleName, VBCompileErrorInfo Error)>>? ofItsProject = none;
            if (semantics && !refused.TryGetValue(module.WorkspaceRoot, out ofItsProject))
            {
                ofItsProject = refused[module.WorkspaceRoot] = RefusedOf(module, token);
            }

            payloads.AddRange(await ModulesOfAsync(module, parse, ofItsProject!, phase, semantics, token));
        }

        var project = projects?.Projects.FirstOrDefault(each => WorkspacePaths.Same(each.Root, root))?.Project.ProjectInfo ?? new RDCoreProject();
        return new DiagnoseProjectModulesPayload(DocumentUri.FromFileSystemPath(Path.Combine(root, ProjectFile.FileName)).ToUri(), project, payloads, phase)
        {
            DisabledCodes = [.. Disabled],
        };
    }

    // what the providers find of a project at a phase: what each answered before, when no module of it changed since and the workspace did not, unless the
    // request failed once or what it is to be sent changed; otherwise it is asked again, and a module whose findings changed is told again, though it did not:
    // all but the one whose findings are being asked for, if one is. Each provider comes with the HasSemantics of what it is sent.
    private async Task<(ProjectRun Run, IReadOnlyDictionary<Uri, IReadOnlyList<Diagnostic>> Found, IReadOnlyDictionary<IRDCoreClientApp, ProviderAnswer> Answers)>
        ProjectRunAsync(string root, AnalysisPhase phase, IReadOnlyList<(IRDCoreClientApp Provider, bool? HasSemantics)> providers, Uri? asking,
            CancellationToken retelling, CancellationToken token)
    {
        var run = RunOf(root, phase);

        IReadOnlyList<Uri> changed;
        IReadOnlyDictionary<Uri, IReadOnlyList<Diagnostic>> found;
        IReadOnlyDictionary<IRDCoreClientApp, ProviderAnswer> answers;
        await run.Gate.WaitAsync(token);
        try
        {
            var modules = ModulesOfProject(root);
            var stamp = $"{refresh.Generation}|{string.Join("|", modules.Select(module => $"{module.Id.Uri.ToUri().AbsoluteUri}@{module.Version}"))}";
            var before = run.Answers;
            var asked = providers.Where(each => !before.TryGetValue(each.Provider, out var last)
                || (last.Stamp is not null && (last.Stamp != stamp || last.Failures == 1 || last.Sent != each.HasSemantics))).ToList();
            if (asked.Count == 0 && before.Count == providers.Count)
            {
                return (run, run.Found, before);
            }

            // built once, and written once for each thing said of the semantics.
            var sent = new Dictionary<IRDCoreClientApp, ProviderAnswer>();
            if (asked.Count > 0)
            {
                var payload = await ProjectPayloadAsync(root, modules, phase, semantics: phase != AnalysisPhase.All, token);
                var written = asked.Select(each => each.HasSemantics).Distinct()
                    .Select(has => (Has: has, Json: PlatformJson.Serialize(payload with { HasSemantics = has })))
                    .ToList();
                var reports = await Task.WhenAll(asked.Select(each => ProjectModulesOfAsync(each.Provider, root,
                    written.First(one => one.Has == each.HasSemantics).Json, stamp, each.HasSemantics, before.GetValueOrDefault(each.Provider), token)));
                for (var index = 0; index < asked.Count; index++)
                {
                    sent[asked[index].Provider] = reports[index];
                }
            }

            // the providers asked about and no others: what is kept of one that is gone goes here.
            answers = providers.ToDictionary(each => each.Provider, each => sent.TryGetValue(each.Provider, out var now) ? now : before[each.Provider]);

            // a finding is kept in the document its module is of, at the version it was found of, when the document's diagnostics are this project's.
            var versions = modules.Where(module => WorkspacePaths.Same(module.WorkspaceRoot, root))
                .ToDictionary(module => module.Id.Uri.ToUri(), module => module.Version);
            found = providers.SelectMany(each => answers[each.Provider].Modules)
                .Select(module => (Document: RDCoreDocument.FileOf(module.Document), Module: module))
                .Where(each => versions.TryGetValue(each.Document, out var version) && version == each.Module.SourceVersion)
                .GroupBy(each => each.Document)
                .ToDictionary(group => group.Key, group => Aggregate(group.Select(each => each.Module.Diagnostics)));

            var previous = run.Found;
            var now = found;
            changed = [.. now.Keys.Union(previous.Keys)
                .Where(document => !SameFindings(previous.GetValueOrDefault(document), now.GetValueOrDefault(document)))];
            (run.Answers, run.Found) = (answers, found);
        }
        finally
        {
            run.Gate.Release();
        }

        // the others are told whatever becomes of the request that found it.
        Retell([.. changed.Where(document => document != asking)], retelling);
        return (run, found, answers);
    }

    // the run of a project at a phase. A project that is closed (no document is of it) has its runs let go of, so that it is analyzed again if it is opened
    // again as it was.
    private ProjectRun RunOf(string root, AnalysisPhase phase)
    {
        var folder = Path.GetFullPath(root);
        lock (_projectRuns)
        {
            var open = documents.GetAllDocuments().Select(document => document.WorkspaceRoot).Where(each => each.Length > 0).Distinct()
                .Select(Path.GetFullPath).ToHashSet(WorkspacePaths.Comparer);
            foreach (var runs in _projectRuns.Values)
            {
                foreach (var closed in runs.Keys.Where(each => !open.Contains(each)).ToList())
                {
                    runs.Remove(closed);
                }
            }

            var ofPhase = _projectRuns.TryGetValue(phase, out var known) ? known : _projectRuns[phase] = new(WorkspacePaths.Comparer);
            return ofPhase.TryGetValue(folder, out var run) ? run : ofPhase[folder] = new ProjectRun();
        }
    }

    // what a provider answers to what it is sent of a project, given what it answered last.
    private async Task<ProviderAnswer> ProjectModulesOfAsync(
        IRDCoreClientApp provider, string root, string json, string stamp, bool? hasSemantics, ProviderAnswer? last, CancellationToken token)
    {
        try
        {
            await provider.WaitForReadyAsync(token);
            var response = await provider.SendRequestAsync<DiagnoseProjectModulesParams, DiagnoseProjectModulesResult>(
                new DiagnoseProjectModulesParams { Json = json }, token);

            // an extension that does not say ran every analyzer on the trees alone: nothing it found is taken, it is found again with the semantics.
            if (hasSemantics == false && response?.SemanticsFor is null)
            {
                return Unsaid;
            }

            return new ProviderAnswer(stamp, hasSemantics, 0, response?.SemanticsFor,
                response?.Modules is { } modules
                    ? [.. modules.Select(module =>
                        (module.Document, module.SourceVersion, ExtensionFindings.Admit(provider.ExtensionInfo, [.. module.Diagnostics], logger)))]
                    : []);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // one provider failing must not sink the others' diagnostics.
            logger.LogWarning(exception, "❌ {provider} project modules diagnostics failed for {root}.", provider.ExtensionInfo?.Title ?? "extension", root);

            // the first failure keeps what was found before, of the modules that did not change since and the codes still enabled, and is asked again.
            if (last is { Failures: 0 })
            {
                return last with { Stamp = stamp, Failures = 1, Modules = [.. last.Modules.Select(EnabledOf)] };
            }

            // what it reads is not known: served as one that does not say.
            return hasSemantics == false ? Unsaid : new ProviderAnswer(stamp, hasSemantics, (last?.Failures ?? 0) + 1, null, []);
        }
    }

    private static readonly ProviderAnswer Unsaid = new(null, false, 0, null, []);

    private (Uri Document, int SourceVersion, IReadOnlyList<Diagnostic> Diagnostics) EnabledOf(
        (Uri Document, int SourceVersion, IReadOnlyList<Diagnostic> Diagnostics) module)
    {
        var codes = Disabled;
        return (module.Document, module.SourceVersion, [.. module.Diagnostics.Where(diagnostic =>
            !(diagnostic.Code is { IsString: true, String: var text } && RDCoreDiagnosticCode.TryParse(text, out var code) && codes.Contains(code)))]);
    }

    private static bool SameFindings(IReadOnlyList<Diagnostic>? before, IReadOnlyList<Diagnostic>? now)
        => (before ?? []).Select(Identity).ToHashSet().SetEquals((now ?? []).Select(Identity));

    private static (OmniSharp.Extensions.LanguageServer.Protocol.Models.Range, string?, string?, string) Identity(Diagnostic diagnostic)
        => (diagnostic.Range, diagnostic.Code?.String, diagnostic.Source, diagnostic.Message);

    // the documents whose findings changed though their text did not: a client that is pushed to is told each again, and one that pulls is asked to pull again.
    private void Retell(IReadOnlyList<Uri> others, CancellationToken token)
    {
        if (others.Count == 0)
        {
            return;
        }

        if (publisher?.IsEnabled != true)
        {
            refresh.Changed();
            return;
        }

        foreach (var document in others)
        {
            _ = RepublishAsync(document, token);
        }
    }

    private async Task RepublishAsync(Uri documentUri, CancellationToken token)
    {
        try
        {
            // the version the findings are of: a client that has a later text can tell.
            var version = Resolve(documentUri)?.Version;
            var result = await GetAsync(documentUri, previousResultId: null, token);
            publisher!.Publish(documentUri, version, result.Diagnostics);
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(exception, "❌ The findings of {uri} could not be published again.", documentUri);
        }
    }
}
