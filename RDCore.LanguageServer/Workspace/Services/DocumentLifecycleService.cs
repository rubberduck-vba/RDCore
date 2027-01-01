using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Services.Workspace;
using RDCore.LanguageServer.Symbols;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;

namespace RDCore.LanguageServer.Workspace.Services;

/// <summary>
/// The lifecycle of a document a client has open (<strong>LSP 3.17</strong> §Text Document Synchronization): what the server does when a client opens, edits,
/// saves and closes one.
/// </summary>
/// <remarks>
/// The notification is applied to the document at once, in the order it came; what follows from it - parsing the new text, bringing the environment host up to
/// date, and publishing the diagnostics of the text - is done in the background, and never for text that has been edited since: a refresh that is superseded by
/// a later one is cancelled, and one that finds the document at another version than the one it started with stops, so that nothing is ever published for text
/// that is not there any more.
/// <para>
/// An edit is followed by more as the user types: its refresh waits a moment for the next one, which supersedes it, so that a burst of typing is parsed and
/// brought to the host once. A request whose answer is of what the host has (<see cref="WhenSyncedAsync"/>) has the refresh start at once. The diagnostics
/// are found out and pushed for a client that is pushed to; one that pulls them asks for them itself, and is not given them twice over.
/// </para>
/// <para>
/// A module whose text changed what it declares to the other modules (<see cref="ModuleSurface.Declarations"/>) changes what is found out about them: once the
/// host has it, the workspace is defined again against it (<see cref="ISymbolSyncService.SyncWorkspaceAsync"/>), and the client is asked to refresh what it
/// shows of every document (<see cref="IWorkspaceRefresh.Changed"/>). The same goes for a module that is gone. One whose code refers to other names, and
/// declares nothing new (<see cref="ModuleSurface.References"/>), changes only what is counted of the references to their members: the client is asked to
/// refresh its code lenses (<see cref="IWorkspaceRefresh.ReferencesChanged"/>), and nothing is defined again. An edit that changes neither - of a literal, a
/// comment, a statement that uses the same names - does nothing more.
/// </para>
/// <para>
/// The document of an RDForms form (its <c>.xaml</c>) is not a module, and what it declares is its module's: an edit of it is an edit of what the module
/// declares, saved or not, and the module is refreshed as above, without its text being parsed again.
/// </para>
/// <para>
/// A document whose text names another module than it did has the host compose its session again first, and the workspace is defined in that session
/// (<see cref="IWorkspaceReloadService.FollowNamesAsync"/>): a module the session was not composed of is none the host analyzes or runs.
/// </para>
/// </remarks>
internal interface IDocumentLifecycleService
{
    /// <summary>The client opened a document.</summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="text">Its text.</param>
    /// <param name="version">The version the client gives it.</param>
    /// <param name="languageId">The language the client says it is written in (<see cref="WorkspaceDocument.LanguageId"/>).</param>
    void Opened(Uri documentUri, string text, int version, string? languageId = null);

    /// <summary>The client edited a document.</summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="version">The version the client gives the text once edited.</param>
    /// <param name="changes">The edits.</param>
    DocumentChangeOutcome Changed(Uri documentUri, int version, IEnumerable<TextDocumentContentChangeEvent> changes);

    /// <summary>
    /// The client opened, edited or closed the document of an RDForms form, whose text is another now.
    /// </summary>
    /// <param name="formDocumentUri">The form's document (<c>.xaml</c>).</param>
    /// <param name="isEdit">Whether it is an edit, which more are expected to follow.</param>
    void FormDocumentChanged(Uri formDocumentUri, bool isEdit = false);

    /// <summary>The client is about to save a document.</summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="reason">Why it is saved.</param>
    void WillSave(Uri documentUri, TextDocumentSaveReason reason);

    /// <summary>The client is about to save a document, and waits for the edits the server has for it to be saved with.</summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="reason">Why it is saved.</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <returns>The edits to apply before the document is saved; none when it is as it should be.</returns>
    Task<IReadOnlyList<TextEdit>> WillSaveWaitUntilAsync(Uri documentUri, TextDocumentSaveReason reason, CancellationToken token);

    /// <summary>The client saved a document.</summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="text">The text that was saved, when the client says what it was.</param>
    void Saved(Uri documentUri, string? text);

    /// <summary>The client closed a document.</summary>
    /// <param name="documentUri">The document.</param>
    Task ClosedAsync(Uri documentUri);

    /// <summary>
    /// A task that completes once what follows from the last notification about a document is done: parsed, synchronized with the host, and published.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    Task WhenRefreshedAsync(Uri documentUri);

    /// <summary>
    /// A task that completes once the environment host has the text of a document as it is now, which is what its findings are to be of: a refresh that waits
    /// for more edits starts at once.
    /// </summary>
    /// <param name="documentUri">The document.</param>
    /// <param name="token">A token that cancels the wait, and not the refresh.</param>
    /// <remarks>A refresh that a later notification supersedes - a save, as the edit is still being brought to the host - hands the wait on to the later one.</remarks>
    Task WhenSyncedAsync(Uri documentUri, CancellationToken token);

    /// <summary>
    /// A task that completes once the environment host has the text of every document as it is now (<see cref="WhenSyncedAsync"/>): every refresh that waits for
    /// more edits starts at once.
    /// </summary>
    /// <param name="token">A token that cancels the wait, and not the refreshes.</param>
    Task WhenAllSyncedAsync(CancellationToken token);

    /// <summary>
    /// A task that completes once the environment host has every document as it is now, and the rest of the workspace defined again against what each declares:
    /// what a program that waits is checked against when it is asked to go on. Every refresh that waits for more edits starts at once, and one that a newer edit
    /// supersedes hands the wait on to the newer one.
    /// </summary>
    /// <param name="token">A token that cancels the wait, and not the refreshes.</param>
    Task WhenAllLoadedAsync(CancellationToken token);
}

/// <param name="documents">The documents of the workspace.</param>
/// <param name="parsing">Parses a document.</param>
/// <param name="symbols">Tells the environment host what a document declares and what its code is.</param>
/// <param name="diagnostics">What is found of a document, for a client that is pushed to.</param>
/// <param name="publisher">Pushes what is found to the client, when it is pushed to.</param>
/// <param name="refresh">Asks the client to refresh what it shows of every document.</param>
/// <param name="logger">The log.</param>
/// <param name="editDelay">How long a refresh waits after an edit for another one, which supersedes it: a burst of typing is refreshed once
/// (<see cref="EditDelay"/> when not said).</param>
/// <param name="wait">How the refresh waits for that long; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> when not said.</param>
/// <param name="editStatus">What the program that waits does not have of the edits made while it waits: asked once the host has an edit, before what is found
/// of the document is.</param>
/// <param name="reload">The changes of the workspace's files and project, which what is loaded is waited for to include (<see cref="WhenAllLoadedAsync"/>), and
/// what has the host follow the names of the modules.</param>
internal sealed class DocumentLifecycleService(
    IWorkspaceDocumentService documents,
    IParsingClientService parsing,
    ISymbolSyncService symbols,
    IDocumentDiagnosticsService diagnostics,
    IDiagnosticsPublisher publisher,
    IWorkspaceRefresh refresh,
    ILogger<DocumentLifecycleService> logger,
    TimeSpan? editDelay = null,
    Func<TimeSpan, CancellationToken, Task>? wait = null,
    IEditStatusMonitor? editStatus = null,
    IWorkspaceReloadService? reload = null) : IDocumentLifecycleService
{
    /// <summary>How long a refresh waits after an edit for another one when nothing else is said: a quarter of a second, a pause in typing.</summary>
    public static readonly TimeSpan EditDelay = TimeSpan.FromMilliseconds(250);

    private readonly TimeSpan _editDelay = editDelay ?? EditDelay;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait = wait ?? Task.Delay;


    // a refresh in flight: what cancels it, what has it start without waiting for more edits, and what is over once the host has its text or once it ends
    // without it - which of the two, it says.
    private sealed class Refresh
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Hurry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool IsSynced;
        public Task Done { get; set; } = Task.CompletedTask;
    }

    // the refresh in flight for each document: a later notification about the document supersedes it. Swapped under the gate, so that a document with a refresh
    // under way always has one in it.
    private readonly Dictionary<Uri, Refresh> _refreshes = [];
    private readonly object _refreshGate = new();

    // what the other modules were last defined against of each module, in the host, and what its code referred to then, and the version of the text that was:
    // compared, and changed, under the gate.
    private readonly Dictionary<Uri, (int Version, string? Declarations, string? References)> _surfaces = [];
    private readonly object _surfaceGate = new();

    // what the other modules are defined against while a sync of them is under way, or when one did not finish: no surface, so that the next change syncs them
    // again whatever it is.
    private const string Unsynced = "\0unsynced";

    // the forms whose document is another text than when it was last read: read again by the module's next refresh, whichever notification that one follows, so
    // that a burst of edits is read once.
    private readonly ConcurrentDictionary<Uri, byte> _changedForms = [];

    // the documents whose text a refresh is to bring to the host and to the client, and the last such refresh asked for: one that ran to its end takes it out.
    private readonly ConcurrentDictionary<Uri, Refresh> _changedTexts = [];

    public void Opened(Uri documentUri, string text, int version, string? languageId = null)
    {
        documents.Open(documentUri, text, version, languageId);

        // the text of the client is not the text that was parsed from disk, whatever the version it comes with says: what the workspace was told by the text
        // on disk is what the client's is told apart from. A refresh under way may have parsed a control the workspace was not told of yet: what is recorded
        // is then what it was told.
        RecordSurface(documentUri, replace: RefreshOf(documentUri) is not { Done.IsCompleted: false });
        parsing.Invalidate(documentUri);
        ScheduleRefresh(documentUri, publish: true);
    }

    public DocumentChangeOutcome Changed(Uri documentUri, int version, IEnumerable<TextDocumentContentChangeEvent> changes)
    {
        var outcome = documents.Change(documentUri, version, changes);
        if (outcome == DocumentChangeOutcome.Applied)
        {
            ScheduleRefresh(documentUri, publish: true, delay: _editDelay);
        }

        return outcome;
    }

    public void FormDocumentChanged(Uri formDocumentUri, bool isEdit = false)
    {
        var path = FormDesigner.RDFormsModuleOf(DocumentUri.From(formDocumentUri).GetFileSystemPath());
        if (!documents.TryGetModule(DocumentUri.FromFileSystemPath(path).ToUri(), out var module))
        {
            return;
        }

        // a module the client never opened has none of its own recorded: what the workspace was told by the form as it was is what this one's is told apart from.
        var documentUri = module.Id.Uri.ToUri();
        RecordSurface(documentUri, replace: false);
        _changedForms[documentUri] = 0;
        ScheduleRefresh(documentUri, publish: documents.IsOpen(module.Id), delay: isEdit ? _editDelay : default, isText: false);
    }

    // what the workspace was told by the module as it was last parsed.
    private void RecordSurface(Uri documentUri, bool replace)
    {
        lock (_surfaceGate)
        {
            if (!replace && _surfaces.ContainsKey(documentUri))
            {
                return;
            }
        }

        if (parsing.TryGetCached(documentUri, out var parsed))
        {
            var surface = ModuleSurface.Of(documentUri, parsed);
            lock (_surfaceGate)
            {
                _surfaces[documentUri] = (0, surface?.Declarations, surface?.References);
            }
        }
    }

    public void WillSave(Uri documentUri, TextDocumentSaveReason reason)
        => logger.LogInformation("💾 {uri} will be saved ({reason}).", documentUri, reason);

    public Task<IReadOnlyList<TextEdit>> WillSaveWaitUntilAsync(Uri documentUri, TextDocumentSaveReason reason, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        // nothing in the platform rewrites a document before it is saved yet: it is as it should be.
        logger.LogInformation("💾 {uri} will be saved ({reason}); no edits to make.", documentUri, reason);
        return Task.FromResult<IReadOnlyList<TextEdit>>([]);
    }

    public void Saved(Uri documentUri, string? text)
    {
        if (!documents.Saved(documentUri, text))
        {
            logger.LogWarning("🐛 {uri} was saved, but the document is not open.", documentUri);
            return;
        }

        // what is saved is what is on disk, and so what the rest of the workspace is built on.
        ScheduleRefresh(documentUri, publish: true);
    }

    public async Task ClosedAsync(Uri documentUri)
    {
        Supersede(documentUri);

        // the names the host has the document's modules under are read off the text they were defined from, which is gone once the document is.
        var moduleNames = ModuleNamesOf(documentUri);

        var document = await documents.CloseAsync(documentUri);
        parsing.Invalidate(documentUri);
        diagnostics.Forget(documentUri);

        // a document that is closed has nothing wrong with it to say: what is published for it is cleared. What is on disk, when there is a file, is what the
        // workspace is built on again.
        publisher.Clear(documentUri);
        if (document is not null)
        {
            ScheduleRefresh(documentUri, publish: false);
        }
        else if (moduleNames is not null)
        {
            // the workspace has no document of it any more, and so none of its modules: what the host holds of them - the variables their lines declared, and
            // the storage they were given - is not the workspace's either, and what the other modules found of them is gone.
            foreach (var moduleName in moduleNames)
            {
                await DiscardModuleAsync(moduleName);
            }

            lock (_surfaceGate)
            {
                _surfaces.Remove(documentUri);
            }

            await SyncWorkspaceAsync(CancellationToken.None, onlyAffected: false);
            refresh.Changed();
        }
    }

    // the other modules are defined again against what one declares now - what their declarations are bound to, and what their code calls - as when a module
    // changes outside the editor; whether the sync ran to its end. A host that could not be told has some of them as they were.
    private async Task<bool> SyncWorkspaceAsync(CancellationToken token, bool onlyAffected)
    {
        try
        {
            return await symbols.SyncWorkspaceAsync(token, replace: true, onlyAffected: onlyAffected);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "❌ The environment host could not be brought up to date with the workspace.");
            return false;
        }
    }

    private IReadOnlyList<string>? ModuleNamesOf(Uri documentUri)
        // a document that is a module of no project has a project of its own in the host, which the sync that follows lets go of: no module of the workspace
        // is discarded by its name, as a module of that name is another's.
        => documents.TryGetDocument(documentUri, out var document)
            ? document.IsLone ? []
            : parsing.TryGetCached(documentUri, out var parse) && parse.SyntaxTree is not null ? ParsedModules.NamesOf(parse, document.Name) : null
            : null;

    private async Task DiscardModuleAsync(string moduleName)
    {
        try
        {
            await symbols.DiscardModuleAsync(moduleName, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // a failure to tell the host is not a failure to close: the document is closed.
            logger.LogWarning(exception, "🗑️ The host could not be told that module {module} is gone.", moduleName);
        }
    }

    public Task WhenRefreshedAsync(Uri documentUri)
        => RefreshOf(documentUri)?.Done ?? Task.CompletedTask;

    public async Task WhenSyncedAsync(Uri documentUri, CancellationToken token)
    {
        // what the document of a form declares is its module's, and is refreshed with it.
        if (OpenFormDocuments.Is(documentUri))
        {
            documentUri = OpenFormDocuments.ModuleOf(documentUri, documents)?.Id.Uri.ToUri() ?? documentUri;
        }

        // a refresh that ends without the host having its text - superseded, by a save as much as by an edit - hands the wait on to the one that superseded it.
        while (RefreshOf(documentUri) is { } current)
        {
            current.Hurry.TrySetResult();
            await current.Settled.Task.WaitAsync(token);
            if (current.IsSynced || RefreshOf(documentUri) == current)
            {
                return;
            }

            HandedOn?.Invoke(documentUri);
        }
    }

    /// <summary>
    /// Called when a wait for the host (<see cref="WhenSyncedAsync"/>) is handed on from a refresh that ended without the host having the text, to the one that
    /// superseded it.
    /// </summary>
    internal Action<Uri>? HandedOn { get; set; }

    public Task WhenAllSyncedAsync(CancellationToken token)
    {
        Uri[] pending;
        lock (_refreshGate)
        {
            pending = [.. _refreshes.Keys];
        }

        return Task.WhenAll(pending.Select(documentUri => WhenSyncedAsync(documentUri, token)));
    }

    public async Task WhenAllLoadedAsync(CancellationToken token)
    {
        // a file of the project another editor saved is the document as it is now, whether the watcher has said so yet or not: the files the client has not
        // opened are read, and those whose text is not what was loaded are loaded - one that is open is the client's, and is not read.
        if (reload is not null && documents.GetProjectDocuments(documents.WorkspaceRoot).Where(document => document.IsFile).Select(document => document.Id.Uri.ToUri()).ToArray() is { Length: > 0 } files)
        {
            _ = await reload.ReloadFilesAsync(files, token);
        }

        // a refresh that ends superseded leaves its document to the one that superseded it, which is waited for in turn; and a change of the workspace's files or
        // of its project - what the client did not edit - is loaded too. The wait is over once every document's latest refresh is, and no change is being made.
        while (true)
        {
            Refresh[] pending;
            lock (_refreshGate)
            {
                pending = [.. _refreshes.Values.Where(refresh => !refresh.Done.IsCompleted)];
            }

            foreach (var refresh in pending)
            {
                refresh.Hurry.TrySetResult();
            }

            await Task.WhenAll(pending.Select(refresh => refresh.Done)).WaitAsync(token);
            if (reload is not null)
            {
                await reload.WhenIdleAsync(token);
            }

            lock (_refreshGate)
            {
                if (_refreshes.Values.All(refresh => refresh.Done.IsCompleted))
                {
                    break;
                }
            }
        }

        await symbols.SyncDeferredAsync(token);
    }

    private Refresh? RefreshOf(Uri documentUri)
    {
        lock (_refreshGate)
        {
            return _refreshes.GetValueOrDefault(documentUri);
        }
    }

    private void Supersede(Uri documentUri)
    {
        Refresh? previous;
        lock (_refreshGate)
        {
            _refreshes.Remove(documentUri, out previous);
        }

        previous?.Cancellation.Cancel();
    }

    // isText: whether the text of the document is another, and not only the form's document beside it.
    private void ScheduleRefresh(Uri documentUri, bool publish, TimeSpan delay = default, bool isText = true)
    {
        // the refresh that supersedes another takes its place before the other is cancelled: what waits for the host to have the document always finds one.
        // it is started and put in its place under one gate, so that a later one, even one asked for while it already runs, supersedes it and not the other way
        // around. It yields first: nothing of it runs here.
        var current = new Refresh();
        Refresh? previous;
        lock (_refreshGate)
        {
            if (isText)
            {
                _changedTexts[documentUri] = current;
            }

            current.Done = RefreshAsync(documentUri, publish, delay, current);
            _refreshes.Remove(documentUri, out previous);
            _refreshes[documentUri] = current;
        }

        previous?.Cancellation.Cancel();
    }

    private async Task RefreshAsync(Uri documentUri, bool publish, TimeSpan delay, Refresh current)
    {
        // runs in the background, off the notification that scheduled it.
        await Task.Yield();
        var token = current.Cancellation.Token;

        try
        {
            // an edit is followed by more as the user types: what the next one supersedes before the wait is over is never begun. A request that needs what the
            // host has of the text does not wait for it.
            if (delay > TimeSpan.Zero)
            {
                await Task.WhenAny(_wait(delay, token), current.Hurry.Task);
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            var changedText = _changedTexts.GetValueOrDefault(documentUri);
            if (_changedForms.TryRemove(documentUri, out _) && documents.ReloadCompanion(new TextDocumentIdentifier(documentUri)))
            {
                symbols.Defer(documentUri);
            }

            if (!documents.TryGetDocument(documentUri, out var document))
            {
                return;
            }

            var version = document.Version;
            var parse = await parsing.ParseDocumentAsync(documentUri, token);
            if (IsSuperseded(documentUri, version, token))
            {
                return;
            }

            // a control that is moved, or has a property set, changes the form a program shows, and nothing that any code is bound against: the host is told of
            // it before it runs something (ISymbolSyncService.SyncDeferredAsync). A program that waits is told of an edit as it is made.
            if (changedText is null && editStatus is not { Current.Suspended: true } && IsAsRecorded(documentUri, parse))
            {
                parsing.Redefined(documentUri);
                current.IsSynced = true;
                return;
            }

            // the host is told what the text says now, so that what it found out is of it. A module the text names otherwise is a module of the host's session
            // before it is told of the document; when the whole workspace was defined for it, this text's surface was part of it.
            try
            {
                if (reload is not null && await reload.FollowNamesAsync(documentUri, token) && !IsSuperseded(documentUri, version, token))
                {
                    var defined = ModuleSurface.Of(documentUri, parse);
                    lock (_surfaceGate)
                    {
                        _surfaces[documentUri] = (version, defined?.Declarations, defined?.References);
                    }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "❌ The environment host could not be given the modules {uri} v{version} names.", documentUri, version);
            }

            try
            {
                await symbols.SyncDocumentAsync(documentUri, token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "❌ The environment host could not be brought up to date with {uri} v{version}.", documentUri, version);
            }

            // a program that waits may not have the edit: what is found of the document says so, and a request that waits for the host waits for that too.
            if (editStatus is not null)
            {
                await editStatus.CheckAsync(token, afterLoad: true);
            }

            if (!IsSuperseded(documentUri, version, token))
            {
                current.IsSynced = true;
                current.Settled.TrySetResult();
            }

            if (IsSuperseded(documentUri, version, token))
            {
                return;
            }

            // a client that pulls asks for what it shows itself: nothing is found out for it here, which it would only find out again.
            if (publish && publisher.IsEnabled)
            {
                // what is ready is not held back for what is not: the phases of the analysis are asked for in turn, and what each finds is published as soon as it
                // is there, together with what the earlier ones found - a publication replaces the one before it. The static findings reach the client while the
                // facts that come of evaluating the code are still being found out.
                var published = new List<Diagnostic>();
                foreach (var phase in new[] { AnalysisPhase.Static, AnalysisPhase.Runtime })
                {
                    var result = await diagnostics.GetPhaseAsync(documentUri, phase, token);
                    if (IsSuperseded(documentUri, version, token))
                    {
                        return;
                    }

                    // a phase that found nothing changes nothing, except that the first one is what clears what the text had before.
                    if (result.Diagnostics.Count > 0 || phase == AnalysisPhase.Static)
                    {
                        published.AddRange(result.Diagnostics);
                        publisher.Publish(documentUri, version, [.. published]);
                    }
                }
            }

            if (changedText is not null)
            {
                _ = _changedTexts.TryRemove(new KeyValuePair<Uri, Refresh>(documentUri, changedText));
            }

            // what the other modules are told by this one changed: the host has them defined again against what it declares, and then what the client shows of
            // them is refreshed; what its code refers to changed, and nothing it declares: the counts of their members' references are. A refresh that is
            // superseded before the sync starts leaves it to the next one, which the host's others are still as they were for.
            var surface = ModuleSurface.Of(documentUri, parse);
            var (declarations, references) = (surface?.Declarations, surface?.References);
            lock (_surfaceGate)
            {
                if (!_surfaces.TryGetValue(documentUri, out var previous))
                {
                    // a module the server has had no text of yet - opened before the workspace was parsed, or of no workspace - is what the workspace is defined
                    // with when it is: what it tells is kept, for its next change.
                    _surfaces[documentUri] = (version, declarations, references);
                    return;
                }

                if (IsSuperseded(documentUri, version, token) || (previous.Declarations == declarations && previous.References == references))
                {
                    return;
                }

                if (previous.Declarations == declarations)
                {
                    // nothing is defined again: the host's others are bound against what this one declares, which is what it was.
                    _surfaces[documentUri] = (version, declarations, references);
                    refresh.ReferencesChanged();
                    return;
                }

                // the others are being defined again: until they all are, against no one surface. A refresh of a later version that compares meanwhile syncs
                // them again itself.
                _surfaces[documentUri] = (version, Unsynced, references);
            }

            // once a sync is under way the host is not what it was, whatever becomes of this refresh: what the others are defined against is kept, and the
            // client told. A sync that did not finish leaves them defined against no one surface, which the next change syncs again whatever it is.
            var synced = false;
            try
            {
                synced = await SyncWorkspaceAsync(token, onlyAffected: true);
            }
            finally
            {
                lock (_surfaceGate)
                {
                    // a later version that has synced them since is what they are defined against.
                    if (!_surfaces.TryGetValue(documentUri, out var recorded) || recorded.Version <= version)
                    {
                        _surfaces[documentUri] = (version, synced ? declarations : Unsynced, references);
                    }
                }

                refresh.Changed();
            }
        }
        catch (OperationCanceledException)
        {
            // superseded, or the server is shutting down: either way, nothing is left to do for this version.
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "❌ Refreshing {uri} failed.", documentUri);
        }
        finally
        {
            // whatever became of the refresh, nothing waits for it any longer than it runs: what waits for the host to have the document waits for the next one,
            // if there is one.
            current.Settled.TrySetResult();
        }
    }

    private bool IsAsRecorded(Uri documentUri, ModuleParseResult parse)
    {
        var surface = ModuleSurface.Of(documentUri, parse);
        lock (_surfaceGate)
        {
            return _surfaces.TryGetValue(documentUri, out var told) && told.Declarations == surface?.Declarations && told.References == surface?.References;
        }
    }

    // the text this refresh is of is not the text there is: it has been edited since, or the refresh was cancelled.
    private bool IsSuperseded(Uri documentUri, int version, CancellationToken token)
        => token.IsCancellationRequested || !documents.TryGetDocument(documentUri, out var current) || current.Version != version;
}
