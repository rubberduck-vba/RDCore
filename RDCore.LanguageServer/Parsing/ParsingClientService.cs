using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using RDCore.LanguageServer.Progress;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.SDK.Platform.Components;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.Symbols;
using System.Collections.Immutable;

namespace RDCore.LanguageServer.Parsing;

/// <summary>
/// Sends <c>rdcore/parser/document</c> requests to the parsing server and caches the returned
/// <see cref="ModuleParseResult"/> per document. This is the language server's only entry point to
/// the parser transport.
/// </summary>
internal interface IParsingClientService
{
    /// <summary>
    /// Parses one workspace document, waiting for the parsing server to be ready first, and caches the result.
    /// </summary>
    /// <remarks>
    /// Sends the document's current in-memory text (not necessarily what is saved to disk) as the
    /// request's <c>Fragment</c> — the parser never reads from the filesystem. A URI with no loaded
    /// <see cref="WorkspaceDocument"/> degrades to a failed <see cref="ModuleParseResult"/> rather than
    /// contacting the parser.
    /// </remarks>
    Task<ModuleParseResult> ParseDocumentAsync(Uri documentUri, CancellationToken token);

    /// <summary>
    /// Parses source that is not a workspace document; the last few parses are kept apart from the documents' own, by the text they are of.
    /// </summary>
    /// <remarks>
    /// Not every module a client wants parsed is a file. An interactive shell's program lives in a
    /// buffer, and its immediate-mode line is a procedure that exists for one statement's worth of
    /// time — neither is a workspace document, and neither should evict the cached parse of one.
    /// A completion list is asked of the same text at each name typed on a line - the module with
    /// the line taken out - and the text that was parsed last is answered with the very parse it was,
    /// which is what lets what is composed of it be reused too.
    /// </remarks>
    /// <param name="documentUri">The URI the parse result is addressed under.</param>
    /// <param name="source">The source to parse.</param>
    /// <param name="token">A token that cancels the request.</param>
    Task<ModuleParseResult> ParseFragmentAsync(Uri documentUri, string source, CancellationToken token);

    /// <summary>
    /// Parses a fragment that is defined in the host, as <see cref="ParseFragmentAsync"/> does, and chooses its parse as a document's
    /// (<strong>MS-VBAL §3.4</strong>).
    /// </summary>
    Task<ModuleParseResult> ParseFragmentLiveAsync(Uri documentUri, string source, CancellationToken token);

    /// <summary>
    /// Parses every currently-loaded workspace source document. Failures are logged, not thrown.
    /// </summary>
    /// <param name="token">A token that cancels the parse.</param>
    /// <param name="progress">Where each document is reported as it is parsed.</param>
    Task ParseWorkspaceAsync(CancellationToken token, IProgress<WorkProgressStep>? progress = null);

    /// <summary>
    /// A number that is another one once the parse kept of a document is: what is made of the parses stands while it is the same. It moves after the change, so
    /// it is read before the parses are (<see cref="CountedMap{TKey, TValue}"/>).
    /// </summary>
    long Changes { get; }

    /// <summary>
    /// Gets the last <see cref="ModuleParseResult"/> cached for <paramref name="documentUri"/>.
    /// </summary>
    bool TryGetCached(Uri documentUri, out ModuleParseResult result);

    /// <summary>
    /// Gets the <see cref="ModuleParseResult"/> cached for <paramref name="documentUri"/> if it is a parse of the version of its text that is asked for, and not of another.
    /// </summary>
    /// <remarks>
    /// What is derived from a parse - symbols, the model of the host, diagnostics - is of one version of the text: a parse of another is of text that is not there any more.
    /// </remarks>
    bool TryGetCached(Uri documentUri, int version, out ModuleParseResult result);

    /// <summary>
    /// Says the parse cached for <paramref name="documentUri"/> is of no version of its text, so that it is parsed again when it is next asked for.
    /// </summary>
    /// <remarks>
    /// Until then it is the last parse there is (<see cref="TryGetCached(Uri, out ModuleParseResult)"/>), as it is while an edit is parsed: a module that is
    /// parsed again is a module of the workspace all along. The parse of a document that is gone goes with it.
    /// </remarks>
    void Invalidate(Uri documentUri);

    /// <summary>
    /// Asks the host again which branches are dead, for every cached parse that has directives, and keeps the parse each makes of the module (MS-VBAL §3.4): a
    /// project's constants, or a host started again, make other branches dead.
    /// </summary>
    /// <returns>Whether other branches of any document are dead now.</returns>
    Task<bool> RechooseAsync(CancellationToken token);

    /// <summary>
    /// Waits until the host has been told of the module as the program reads it, when the parse kept of the document is of its live lines
    /// (<see cref="ModuleParseResult.First"/>): the host's facts are of that parse's nodes, and their positional identities collide with those of the parse as
    /// written. Ends at once for any other document, and after a cap for a host that never redefines.
    /// </summary>
    Task WhenRedefinedAsync(Uri documentUri, CancellationToken token);

    /// <summary>
    /// Says the host has been told of a document's module as of its last parse, or of every document's when none is given.
    /// </summary>
    void Redefined(Uri? documentUri = null);

    /// <summary>
    /// Asks the parsing server for the lexical tokens of a text, and caches nothing.
    /// </summary>
    /// <param name="documentUri">The URI of the document the text is of.</param>
    /// <param name="text">The text, as it is held.</param>
    /// <param name="token">A token that cancels the request.</param>
    /// <returns>The tokens in the order they are in the text; none when the parsing server answered nothing.</returns>
    Task<IReadOnlyList<SyntaxToken>> TokenizeAsync(Uri documentUri, string text, CancellationToken token);
}

internal sealed class ParsingClientService(
    IPlatformOrchestrationService orchestration,
    IWorkspaceDocumentService documents,
    ILogger<ParsingClientService> logger) : IParsingClientService
{
    // the last parse of each document, the version of the text it is a parse of, and the companion its designer was read from.
    private readonly CountedMap<Uri, (int Version, ModuleParseResult Result, ReadOnlyMemory<byte> Companion)> _cache = new();

    public long Changes => _cache.Changes;

    public bool TryGetCached(Uri documentUri, out ModuleParseResult result)
    {
        var found = _cache.TryGetValue(documentUri, out var cached);
        result = cached.Result;
        return found;
    }

    public bool TryGetCached(Uri documentUri, int version, out ModuleParseResult result)
    {
        var found = _cache.TryGetValue(documentUri, out var cached) && cached.Version == version;
        result = found ? cached.Result : default!;
        return found;
    }

    // what was parsed of the document is not what it reads: neither the parse kept nor the one in flight is its own (a document opened with the version it was
    // read from disk with, and the client's text).
    public void Invalidate(Uri documentUri)
    {
        InFlightParse? running;
        lock (_inFlight)
        {
            if (!documents.TryGetDocument(documentUri, out _))
            {
                _ = _cache.TryRemove(documentUri);
            }
            else if (_cache.TryGetValue(documentUri, out var last))
            {
                _cache[documentUri] = last with { Version = -1 };
            }

            if (_inFlight.Remove(documentUri, out running) is false)
            {
                running = null;
            }
        }

        running?.Cancellation.Cancel();
    }

    public async Task<IReadOnlyList<SyntaxToken>> TokenizeAsync(Uri documentUri, string text, CancellationToken token)
    {
        await orchestration.ParsingService.WaitForReadyAsync(token);

        var result = await orchestration.ParsingService.SendRequestAsync<ParseTokensParams, ParseTokensResult>(
            new ParseTokensParams { DocumentUri = documentUri, Text = text }, token);
        return result?.Tokens ?? [];
    }

    public async Task<ModuleParseResult> ParseFragmentAsync(Uri documentUri, string source, CancellationToken token)
    {
        lock (_fragments)
        {
            var index = _fragments.FindIndex(fragment => fragment.Uri == documentUri.AbsoluteUri && fragment.Source == source);
            if (index >= 0)
            {
                var kept = _fragments[index];
                _fragments.RemoveAt(index);
                _fragments.Insert(0, kept);
                return kept.Parse;
            }
        }

        await orchestration.ParsingService.WaitForReadyAsync(token);

        var envelope = await orchestration.ParsingService.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(
            new ParseDocumentParams
            {
                DocumentUri = documentUri,
                Fragment = source,
                LanguageId = documents.TryGetDocument(documentUri, out var held) ? held.LanguageId : null,
            },
            token);

        if (envelope is null)
        {
            return ModuleParseResult.Failed(new SourceLocation(documentUri, SourceRange.Empty), "the parser returned no result");
        }

        var parse = ParserJson.Unwrap(envelope);
        lock (_fragments)
        {
            _fragments.Insert(0, (documentUri.AbsoluteUri, source, parse));
            if (_fragments.Count > KeptFragments)
            {
                _fragments.RemoveAt(_fragments.Count - 1);
            }
        }

        return parse;
    }

    public async Task<ModuleParseResult> ParseFragmentLiveAsync(Uri documentUri, string source, CancellationToken token)
    {
        var first = await ParseFragmentAsync(documentUri, source, token);
        return first.PrecompilerTrivia.Length > 0 ? await ChooseAsync(documentUri, source, first, token) : first;
    }

    // the fragments parsed last, the last first: a few, since each holds the syntax tree of a whole module.
    private const int KeptFragments = 4;
    private readonly List<(string Uri, string Source, ModuleParseResult Parse)> _fragments = [];

    public async Task<ModuleParseResult> ParseDocumentAsync(Uri documentUri, CancellationToken token)
    {
        if (!documents.TryGetDocument(documentUri, out var document))
        {
            var error = ModuleParseResult.Failed(new SourceLocation(documentUri, SourceRange.Empty),
                "no workspace document is loaded for this URI");
            _cache[documentUri] = (-1, error, default);
            logger.LogWarning("❌ Parse skipped for {uri}: no workspace document is loaded for it.", documentUri);
            return error;
        }

        // a parse of this text already asked for is waited for, not asked for again: the refresh of a keystroke and the client's pull and tokens requests after
        // it each want the same one, and so get the same tree, with the same node identities - the ones the host is defined from. A parse of another text
        // supersedes it (the parser is told to stop), and so does every one of its callers giving up. A caller whose parse was superseded is given the parse of
        // what the document reads now: a superseded parse is no failure of its caller's.
        for (var attempt = 0; ; attempt++)
        {
            if (!documents.TryGetDocument(documentUri, out document))
            {
                return ModuleParseResult.Failed(new SourceLocation(documentUri, SourceRange.Empty), "no workspace document is loaded for this URI");
            }

            // the text has not changed since it was parsed: so the parse has not either, but for what the designer declares when its companion is another.
            if (_cache.TryGetValue(documentUri, out var cached) && cached.Version == document.Version)
            {
                return cached.Companion.Equals(document.Companion) ? cached.Result : ReadDesignerAgain(documentUri, document, cached.Result);
            }

            var parse = Join(documentUri, document, out var superseded);
            if (superseded is not null)
            {
                await superseded.Cancellation.CancelAsync();
            }

            try
            {
                return await parse.Answer.WaitAsync(token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && attempt < MaxSupersededAttempts)
            {
                // superseded: the document reads otherwise now, and its parse is asked for, or joined.
            }
            finally
            {
                if (Leave(documentUri, parse))
                {
                    await parse.Cancellation.CancelAsync();
                }
            }
        }
    }

    // the parse kept of the text, with the designer as the companion declares it now: the parser is not asked, for it reads text alone. It is another parse, of
    // the same tree, so that whoever has the last one is given it.
    private ModuleParseResult ReadDesignerAgain(Uri documentUri, WorkspaceDocument document, ModuleParseResult last)
    {
        var designer = DesignerOf(document);
        var result = last with { Designer = designer, First = last.First is { } first ? first with { Designer = designer } : null };
        lock (_inFlight)
        {
            if (_cache.TryGetValue(documentUri, out var current) && ReferenceEquals(current.Result, last))
            {
                Keep(documentUri, document.Version, result, document.Companion);
            }
        }

        return result;
    }

    // with the lock of _inFlight held. A parse of a later version is not replaced.
    private void Keep(Uri documentUri, int version, ModuleParseResult result, ReadOnlyMemory<byte> companion)
    {
        _cache.AddOrUpdate(documentUri, (version, result, companion), (_, existing) => existing.Version > version ? existing : (version, result, companion));
        if (result.First is not null)
        {
            _ = _redefining.AddOrUpdate(documentUri, _ => new(TaskCreationOptions.RunContinuationsAsynchronously), (_, held) => held);
        }
    }

    // how many times a parse is asked for again after being superseded: a document that is edited faster than it can be parsed is parsed as it reads then.
    private const int MaxSupersededAttempts = 8;

    // the parse of this text in flight, or a new one asked for; and the one it supersedes, which the caller cancels once it has let go of the lock.
    private InFlightParse Join(Uri documentUri, WorkspaceDocument document, out InFlightParse? superseded)
    {
        superseded = null;
        lock (_inFlight)
        {
            if (_inFlight.TryGetValue(documentUri, out var running) && running.Version == document.Version
                && string.Equals(running.Text, document.Text, StringComparison.Ordinal) && running.Companion.Equals(document.Companion))
            {
                running.Waiting++;
                return running;
            }

            superseded = running;
            var parse = new InFlightParse(document.Version, document.Text, document.Companion);
            parse.Answer = ParseVersionAsync(documentUri, document, parse);
            _inFlight[documentUri] = parse;
            parse.Waiting++;
            return parse;
        }
    }

    // a caller no longer waits for the parse: whether it was the last one to, while the parse is not over, which is then cancelled.
    private bool Leave(Uri documentUri, InFlightParse parse)
    {
        lock (_inFlight)
        {
            if (--parse.Waiting > 0)
            {
                return false;
            }

            if (_inFlight.TryGetValue(documentUri, out var current) && ReferenceEquals(current, parse))
            {
                _inFlight.Remove(documentUri);
            }

            return !parse.Answer.IsCompleted;
        }
    }

    // a parse asked of the parser: of which text, and how many callers wait for it.
    private sealed class InFlightParse(int version, string text, ReadOnlyMemory<byte> companion)
    {
        public int Version { get; } = version;

        public string Text { get; } = text;

        public ReadOnlyMemory<byte> Companion { get; } = companion;

        public CancellationTokenSource Cancellation { get; } = new();

        public Task<ModuleParseResult> Answer { get; set; } = Task.FromResult<ModuleParseResult>(null!);

        public int Waiting { get; set; }
    }

    private readonly Dictionary<Uri, InFlightParse> _inFlight = [];

    private async Task<ModuleParseResult> ParseVersionAsync(Uri documentUri, WorkspaceDocument document, InFlightParse parse)
    {
        var token = parse.Cancellation.Token;

        // not under the lock it is asked for in: the request is sent once the caller has let go of it.
        await Task.Yield();
        await orchestration.ParsingService.WaitForReadyAsync(token);

        var envelope = await orchestration.ParsingService.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(
            new ParseDocumentParams { DocumentUri = documentUri, Fragment = ModuleSourceOf(document), LanguageId = document.LanguageId }, token);

        // an error response from the parser comes back as a null envelope; degrade this one document
        // rather than abort the whole workspace parse.
        var result = envelope is not null
            ? WithDesigner(ParserJson.Unwrap(envelope), DesignerOf(document))
            : ModuleParseResult.Failed(new SourceLocation(documentUri, SourceRange.Empty), "the parser returned no result");

        // MS-VBAL §3.4: the choice is made here, before the parse is kept or any caller is answered. Until it is, the versioned TryGetCached answers no parse
        // of this version, so that nothing is defined, loaded or sent from the text as written (Choosing); whoever asked for the parse is answered the
        // chosen one, and syncs the document after it.
        if (envelope is not null && result.PrecompilerTrivia.Length > 0)
        {
            result = await ChooseAsync(documentUri, ModuleSourceOf(document), result, token);
        }

        // what the parser answered is the parse of the version it was sent. A failure to answer is not: it is kept under no version, so that it is what the last
        // parse was without being taken for the parse of any text, and the next ask is another try. A parse that comes back after a later one has been kept does
        // not replace it.
        // a parse that is no longer the document's own - superseded by another text, or invalidated since it was asked for - is kept by no one: its version
        // may be the same as the text's that replaced it.
        var parsedVersion = envelope is not null ? document.Version : -1;
        lock (_inFlight)
        {
            if (!_inFlight.TryGetValue(documentUri, out var current) || !ReferenceEquals(current, parse))
            {
                token.ThrowIfCancellationRequested();
                return result;
            }

            Keep(documentUri, parsedVersion, result, document.Companion);
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("📄 Parsed {uri}: {status}", documentUri,
                result.IsSuccess ? "ok" : $"{result.SyntaxErrors.Length} syntax error(s)");
        }
        if (!result.IsSuccess && logger.IsEnabled(LogLevel.Warning))
        {
            foreach (var error in result.SyntaxErrors)
            {
                logger.LogWarning("   ↳ {detail}", error.Verbose);
            }
        }
        return result;
    }

    // the host's answer to which branches are dead, asked once for the directives of a text and held for as long as the host is what it was: the directives'
    // JSON is the key, since the constants are the host's.
    private readonly ConcurrentDictionary<string, ImmutableArray<SourceLocation>> _dead = new();

    // the caps on a hang, not budgets: a host that has composed no session is asked again every HostRetryEvery for HostWaitCap, then the module is read as
    // written; a pull waits RedefiningCap for the host to be told of a module.
    internal TimeSpan HostWaitCap { get; init; } = TimeSpan.FromMinutes(1);

    internal TimeSpan HostRetryEvery { get; init; } = TimeSpan.FromMilliseconds(250);

    internal TimeSpan RedefiningCap { get; init; } = TimeSpan.FromSeconds(30);

    // Redefining: the documents whose parse is of their live lines and whose module the host has not been told of since.
    private readonly ConcurrentDictionary<Uri, TaskCompletionSource> _redefining = new();

    public async Task WhenRedefinedAsync(Uri documentUri, CancellationToken token)
    {
        if (!_redefining.TryGetValue(documentUri, out var redefining))
        {
            return;
        }

        try
        {
            await redefining.Task.WaitAsync(RedefiningCap, token);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("⚠️ {uri}: the host was not told of the module as its parse chose it in time; the pull goes on without it.", documentUri);
            _ = _redefining.TryRemove(new KeyValuePair<Uri, TaskCompletionSource>(documentUri, redefining));
        }
    }

    public void Redefined(Uri? documentUri = null)
    {
        foreach (var uri in documentUri is null ? _redefining.Keys : [documentUri])
        {
            if (_redefining.TryRemove(uri, out var redefining))
            {
                _ = redefining.TrySetResult();
            }
        }
    }

    public async Task<bool> RechooseAsync(CancellationToken token)
    {
        var changed = false;
        _dead.Clear();
        foreach (var (uri, cached) in _cache.Where(entry => entry.Value.Result.PrecompilerTrivia.Length > 0).ToList())
        {
            if (!documents.TryGetDocument(uri, out var document) || document.Version != cached.Version)
            {
                continue;
            }

            var chosen = await ChooseAsync(uri, ModuleSourceOf(document), cached.Result.First ?? cached.Result, token);
            if (!ReferenceEquals(chosen, cached.Result))
            {
                changed |= _cache.TryUpdate(uri, cached with { Result = chosen }, cached) && !chosen.DeadBranches.SequenceEqual(cached.Result.DeadBranches);
            }
        }

        return changed;
    }

    // The choosing state (MS-VBAL §3.4): the host's answer is outstanding. A host that has not composed its session is waited for; one that does not provide
    // the capability, or answers with an error, has said nothing, and the parse is the one of the text as written.
    private async Task<ModuleParseResult> ChooseAsync(Uri documentUri, string text, ModuleParseResult first, CancellationToken token)
    {
        var host = orchestration.RuntimeEnvironment;
        if (host.PlatformInfo?.Provides<DefineSymbols>() != true)
        {
            return first;
        }

        // the directives are evaluated with the constants of the document's own project: the host's run session for the primary one, the analysis session of
        // the other (a lone document's implicit project is one). That session is composed by the sync, which waits for every parse: a document of another
        // project is not waited for, and is read as written until the next choice (RechooseAsync).
        var (root, primary) = ProjectOf(documentUri);
        var json = DefineSymbolsParams.PrecompilerTriviaJsonOf(first);
        var key = $"{root}|{json}";
        if (!_dead.TryGetValue(key, out var dead))
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                await host.WaitForReadyAsync(token);
                DeadBranchesResult? answer;
                try
                {
                    answer = await host.SendRequestAsync<DeadBranchesParams, DeadBranchesResult>(
                        new DeadBranchesParams { WorkspaceRoot = root, PrecompilerTriviaJson = json }, token);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    answer = null;
                }

                if (answer is null)
                {
                    return first;
                }

                if (answer.Composed)
                {
                    dead = [.. answer.DeadBranches];
                    _dead[key] = dead;
                    break;
                }

                if (!primary || waited.Elapsed > HostWaitCap)
                {
                    logger.LogWarning("⚠️ {uri}: the environment host has composed no session for its project; the module is read as written.", documentUri);
                    return first;
                }

                await Task.Delay(HostRetryEvery, token);
            }
        }

        return await LiveParse.OfAsync(first, text, dead, async (text, cancel) =>
        {
            var reparsed = await orchestration.ParsingService.SendRequestAsync<ParseDocumentParams, PlatformJsonEnvelope>(
                new ParseDocumentParams { DocumentUri = documentUri, Fragment = text }, cancel);
            return reparsed is null ? ModuleParseResult.Failed(new SourceLocation(documentUri, SourceRange.Empty), "the parser returned no result")
                : ParserJson.Unwrap(reparsed);
        }, token);
    }

    // the root the document's project is analyzed under, and whether it is the project the host runs (its root is the one the host is asked about: none).
    private (Uri? Root, bool Primary) ProjectOf(Uri documentUri)
    {
        if (!documents.TryGetDocument(documentUri, out var document) || 
            document.Projects.Any(project => WorkspacePaths.Same(project, documents.WorkspaceRoot)))
        {
            return (null, true);
        }

        return (document.IsLone ? document.ProjectRoot : SymbolUri.Root(document.Projects[0]), false);
    }

    public async Task ParseWorkspaceAsync(CancellationToken token, IProgress<WorkProgressStep>? progress = null)
    {
        try
        {
            await orchestration.ParsingService.WaitForReadyAsync(token);

            var parsed = 0;
            var failed = 0;
            var all = documents.GetAllDocuments().ToList();

            // two parses are in flight at once: the parser handles one request at a time, so one is being parsed and one is ready behind it, and the parser
            // never waits for this server in between. More would gain nothing, and a document the client opens meanwhile waits behind two at most.
            Task<ModuleParseResult>? ahead = null;
            for (var index = 0; index < all.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var document = all[index];
                var uri = document.Id.Uri.ToUri();
                progress?.Report(new WorkProgressStep(
                    string.Format(ProgressMessages.ItemOf, document.Name, parsed + failed + 1, all.Count), 100 * (parsed + failed) / Math.Max(1, all.Count)));
                var parse = ahead ?? ParseDocumentAsync(uri, token);
                ahead = index + 1 < all.Count ? ParseDocumentAsync(all[index + 1].Id.Uri.ToUri(), token) : null;
                try
                {
                    await parse;
                    parsed++;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    // a parser failure on one module must not abort the whole workspace parse.
                    failed++;
                    logger.LogError(exception, "❌ Parse failed for {uri}.", uri);
                }
            }

            LogIfEnabled(LogLevel.Information, $"✅ Workspace parse completed ({parsed} ok, {failed} failed)");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            LogIfEnabled(LogLevel.Information, "Workspace parse was cancelled; language server is shutting down.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "❌ Workspace parse failed.");
        }
    }

    // what a form module's designer declares, from its text and its companion file: the parser reads text alone. A UserForm whose designer data cannot be read
    // is still a form, with the class and properties its text declares and no controls; the designer's own problem is logged.
    // TODO: report an unreadable designer as a diagnostic of the form module, by its FormDesignerFormatProblem.
    // a module that is no form, or whose designer block is not terminated, keeps the parse the parser answered, and with it the JSON that goes to the host.
    private static ModuleParseResult WithDesigner(ModuleParseResult parse, FormDescriptor? designer)
        => designer is null ? parse : parse with { Designer = designer };

    private FormDescriptor? DesignerOf(WorkspaceDocument document)
    {
        var designer = FormDesigner.Read(document.RelativePath, document.Text, document.Companion, out var problem);
        if (problem is not null)
        {
            logger.LogWarning("⚠️ The designer of {uri} cannot be read: {reason}", document.Id.Uri, problem.Message);
        }

        return designer;
    }

    // what the parser is given of a document: its text, or - for a program of the platform's BASIC, which is lines and nothing around them - the module the lines are.
    internal static string ModuleSourceOf(WorkspaceDocument document)
        => BasicProgramText.IsProgram(document.Id.Uri.GetFileSystemPath()) ? BasicProgramText.ToModuleSource(document.Text) : document.Text;

    // the module kind is the project's word for a document module, a class module for an RDForms form's .rdform, and a fact of the source (the VERSION
    // header) otherwise, as the environment host reads it too (ModuleKinds.Of). It is not sent to the parser, which has no use for it.
    internal static ModuleType ModuleTypeOf(WorkspaceDocument document) => ModuleKinds.Of(document.Super, document.Text, document.RelativePath);

    private void LogIfEnabled(LogLevel level, string message)
    {
        if (logger.IsEnabled(level))
        {
            logger.Log(level, "{message}", message);
        }
    }
}
