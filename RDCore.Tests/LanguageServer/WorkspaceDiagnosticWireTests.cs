using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Client;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Server;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Server.Handlers.Document;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Server.Serialization;
using System.IO.Pipelines;
using System.Text;
using OmniSharpLanguageServer = OmniSharp.Extensions.LanguageServer.Server.LanguageServer;
using Range = OmniSharp.Extensions.LanguageServer.Protocol.Models.Range;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// <c>workspace/diagnostic</c> over the wire: a report for every module, open or not; unchanged for a module the client has the result of; each streamed
/// to a client that gives a partial result token; and the pull given up for a change to any document or a save, which the client is asked to make again.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class WorkspaceDiagnosticWireTests
{
    // a cap on a hang, not a budget: each wait is on the answer itself, which a loaded machine gives as late as it does.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-workspace-diagnostic-ws");

    // the module the client has open, at its version 3, and one it has not, as the server loaded it.
    private readonly WorkspaceDocument _open = new("Open.bas", Root, "Attribute VB_Name = \"Open\"\r\n", version: 3);
    private readonly WorkspaceDocument _closed = new("Closed.bas", Root, "Attribute VB_Name = \"Closed\"\r\n", version: 1);
    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly DocumentStateProvider _states = new(NullLogger<DocumentStateProvider>.Instance);
    private readonly IDocumentDiagnosticsService _diagnostics = Substitute.For<IDocumentDiagnosticsService>();
    private readonly IDocumentLifecycleService _lifecycle = Substitute.For<IDocumentLifecycleService>();
    private readonly IncomingDocumentChanges _incoming = new();
    private readonly OpenDialogs _dialogs = new();
    private readonly WorkspaceRefresh _refresh = new(TimeSpan.Zero);
    private readonly TaskCompletionSource _errorSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _refreshAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ISymbolSyncService _symbols = Substitute.For<ISymbolSyncService>();

    public WorkspaceDiagnosticWireTests()
    {
        _documents.WorkspaceRoot.Returns(Root);
        _documents.GetAllDocuments().Returns([_open, _closed]);
        _states.Initialize([_open.Id, _closed.Id]);
        _states.OnDocumentLoaded(_closed.Id);
        _states.OnDocumentOpenedByClient(_open.Id);

        // a module's own pull: unchanged for the result the client has, a finding of its own otherwise.
        _diagnostics.GetAsync(Arg.Any<Uri>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>()).Returns(call =>
        {
            var document = call.Arg<Uri>().AbsolutePath.EndsWith("Open.bas", StringComparison.OrdinalIgnoreCase) ? _open : _closed;
            return Task.FromResult(call.Arg<string?>() == DocumentDiagnosticsResult.ResultIdOf(document.Version, generation: 0)
                ? DocumentDiagnosticsResult.NotChanged(document.Version)
                : DocumentDiagnosticsResult.Fresh(document.Version, [new Diagnostic { Range = new Range(0, 0, 0, 9), Message = $"in {document.Name}" }]));
        });
    }

    // a server of the pull, and its client: each message the server writes is kept as it is written, to read what the client's own types would hide.
    // a tapped server knows of a save as it arrives, as the platform's servers do.
    private async Task<(OmniSharpLanguageServer Server, LanguageClient Client, List<JObject> Wire)> ConnectAsync(CancellationToken token, bool tapped = false)
    {
        var toServer = new Pipe();
        var fromServer = new Pipe();
        var toClient = new Pipe();
        var wire = new List<JObject>();
        var pending = new StringBuilder();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var read = await fromServer.Reader.ReadAsync();
                foreach (var segment in read.Buffer)
                {
                    lock (wire)
                    {
                        pending.Append(Encoding.UTF8.GetString(segment.Span));
                        Frames(pending, wire);
                        if (wire.Any(message => message["error"] is JObject))
                        {
                            _errorSent.TrySetResult();
                        }

                        if (wire.Any(message => message.Value<string>("method") == "workspace/diagnostic/refresh"))
                        {
                            _refreshAsked.TrySetResult();
                        }
                    }

                    await toClient.Writer.WriteAsync(segment);
                }

                fromServer.Reader.AdvanceTo(read.Buffer.End);
                if (read.IsCompleted)
                {
                    break;
                }
            }
        });

        var input = toServer.Reader.AsStream();
        var serving = OmniSharpLanguageServer.From(server => server
            .WithInput(tapped ? _incoming.Tap(input) : input)
            .WithOutput(fromServer.Writer)
            // as the platform's servers write a pull diagnostic report (RDCoreServerApp).
            .WithSerializer(new PullDiagnosticsLspSerializer())
            .WithServices(services => services
                .AddSingleton(_documents)
                .AddSingleton<IDocumentStateProvider>(_states)
                .AddSingleton(_diagnostics)
                .AddSingleton(_lifecycle)
                .AddSingleton(_symbols)
                .AddSingleton<IWorkProgressReporter>(new WorkProgressReporter())
                .AddSingleton(_incoming)
                .AddSingleton(_dialogs)
                .AddSingleton<IWorkspaceRefresh>(_refresh))
            .WithEveryRequestAnswered()
            .WithHandler<WorkspaceDiagnosticHandler>()
            .AddHandler(new DidSaveTextDocumentHandler(_lifecycle, new TextDocumentSelector(new TextDocumentFilter { Pattern = "**/*.bas" }))), token);
        // the client says it is asked to refresh; that it handles no such request changes nothing of what the server wrote.
        var connecting = LanguageClient.From(client => client.WithInput(toClient.Reader).WithOutput(toServer.Writer)
            .WithCapability(new DiagnosticWorkspaceClientCapabilities { RefreshSupport = true }), token);
        await Task.WhenAll(serving, connecting);
        _refresh.Attach(await serving);
        return (await serving, await connecting, wire);
    }

    // the messages a buffer holds whole: a Content-Length header, then that many bytes of JSON.
    private static void Frames(StringBuilder pending, List<JObject> wire)
    {
        while (pending.ToString() is var text && text.IndexOf("\r\n\r\n", StringComparison.Ordinal) is var end and >= 0)
        {
            var length = int.Parse(text[..end].Split(':')[1].Trim());
            var body = Encoding.UTF8.GetBytes(text[(end + 4)..]);
            if (body.Length < length)
            {
                return;
            }

            var json = Encoding.UTF8.GetString(body, 0, length);
            wire.Add(JObject.Parse(json));
            pending.Remove(0, end + 4 + json.Length);
        }
    }

    private static Task<JToken> PullAsync(LanguageClient client, WorkspaceDiagnosticParams request, CancellationToken token)
        => client.SendRequest("workspace/diagnostic", request).Returning<JToken>(token);

    private static string[] Reported(JToken items)
        => [.. items.Select(item => $"{Path.GetFileName(DocumentUri.From(item.Value<string>("uri")!).GetFileSystemPath())} {item.Value<string>("kind")} {item.Value<string>("resultId")} v={(item["version"] is JValue { Type: JTokenType.Null } ? "null" : item.Value<int>("version").ToString())} {item["items"]?.Count() ?? 0}")];

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task EveryModule_IsReported_OpenOrNot_AndUnchanged_WhenTheClientHasItsResult()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        var (server, client, _) = await ConnectAsync(timeout.Token);
        using var _server = server;
        using var _client = client;
        Assert.IsTrue(client.ServerSettings.Capabilities.DiagnosticProvider?.WorkspaceDiagnostics, "the server says it serves workspace/diagnostic");

        var first = await PullAsync(client, new WorkspaceDiagnosticParams { PreviousResultIds = new Container<PreviousResultId>() }, timeout.Token);
        CollectionAssert.AreEqual(new[] { "Closed.bas full v1.0 v=null 1", "Open.bas full v3.0 v=3 1" }, Reported(first["items"]!),
            "the open module at the client's version, the closed one at none");

        var second = await PullAsync(client, new WorkspaceDiagnosticParams
        {
            PreviousResultIds = new Container<PreviousResultId>(
                new PreviousResultId { Uri = _open.Id.Uri, Value = "v3.0" },
                new PreviousResultId { Uri = _closed.Id.Uri, Value = "v1.0" }),
        }, timeout.Token);
        CollectionAssert.AreEqual(new[] { "Closed.bas unchanged v1.0 v=null 0", "Open.bas unchanged v3.0 v=3 0" }, Reported(second["items"]!));
    }

    // the document of a form is not a module of the workspace, and is reported after the form's: by its own pull, and never cleared as a module that is gone.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task TheDocumentOfAForm_IsReportedAfterItsModule()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        _documents.GetAllDocuments().Returns([_closed, new WorkspaceDocument("Board.rdform", Root, "Attribute VB_Name = \"Board\"\r\n", version: 1)]);
        var form = DocumentUri.FromFileSystemPath(Path.Combine(Root, "Board.xaml"));
        _diagnostics.GetAsync(form.ToUri(), "form:1", Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>())
            .Returns(new DocumentDiagnosticsResult("form:1", Unchanged: true, []));
        var (server, client, _) = await ConnectAsync(timeout.Token);
        using var _server = server;
        using var _client = client;

        var answer = await PullAsync(client, new WorkspaceDiagnosticParams
        {
            PreviousResultIds = new Container<PreviousResultId>(new PreviousResultId { Uri = form, Value = "form:1" }),
        }, timeout.Token);

        CollectionAssert.AreEqual(new[] { "Board.rdform full v1.0 v=null 1", "Board.xaml unchanged form:1 v=null 0", "Closed.bas full v1.0 v=null 1" }, Reported(answer["items"]!));
    }

    // a module the project no longer lists: what the client shows of it is cleared, and there is no result id for it to send again.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AModuleTheWorkspaceNoLongerHas_IsReportedWithNoFindings()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        var (server, client, _) = await ConnectAsync(timeout.Token);
        using var _server = server;
        using var _client = client;
        var gone = DocumentUri.FromFileSystemPath(Path.Combine(Root, "Gone.bas"));

        var answer = await PullAsync(client, new WorkspaceDiagnosticParams
        {
            PreviousResultIds = new Container<PreviousResultId>(new PreviousResultId { Uri = gone, Value = "v2.0" }),
        }, timeout.Token);

        CollectionAssert.Contains(Reported(answer["items"]!), "Gone.bas full  v=null 0");
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AClientThatGivesAPartialResultToken_IsSentEachModulesReportAsItIsMade_AndAnEmptyAnswer()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        var (server, client, wire) = await ConnectAsync(timeout.Token);
        using var _server = server;
        using var _client = client;

        var answer = await PullAsync(client, new WorkspaceDiagnosticParams { PreviousResultIds = new Container<PreviousResultId>(), PartialResultToken = "partial" }, timeout.Token);

        Assert.IsEmpty(answer["items"]!, "the partial results are the answer");
        List<JObject> progress;
        lock (wire)
        {
            progress = [.. wire.Where(message => message.Value<string>("method") == "$/progress" && message["params"]!.Value<string>("token") == "partial")];
        }

        CollectionAssert.AreEqual(new[] { "Closed.bas full v1.0 v=null 1", "Open.bas full v3.0 v=3 1" },
            progress.SelectMany(message => Reported(message["params"]!["value"]!["items"]!)).ToArray(), "one module at a time");
    }

    // a change to any document gives the pull up at once: the change, and the client's next request, do not wait for the whole workspace.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AChangeToAnyDocument_GivesThePullUp_AnsweredServerCancelled_ToBeRetriggered()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        var started = new TaskCompletionSource();
        _diagnostics.GetAsync(Arg.Any<Uri>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>()).Returns(async call =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return DocumentDiagnosticsResult.Fresh(0, []);
        });
        var (server, client, wire) = await ConnectAsync(timeout.Token);
        using var _server = server;
        using var _client = client;

        var pulling = PullAsync(client, new WorkspaceDiagnosticParams { PreviousResultIds = new Container<PreviousResultId>() }, timeout.Token);
        await started.Task.WaitAsync(timeout.Token);
        _incoming.Arrived(new Uri(Path.Combine(Root, "Elsewhere.bas")));

        // a client answers ContentModified with an empty report and does not pull again; it pulls again on ServerCancelled with retriggerRequest.
        await Assert.ThrowsAsync<Exception>(() => pulling);
        JObject error;
        lock (wire)
        {
            error = (JObject)wire.Single(message => message["error"] is JObject).Value<JObject>("error")!;
        }

        Assert.AreEqual(-32802, error.Value<int>("code"), "ServerCancelled: " + error);
        Assert.IsTrue(error["data"]!.Value<bool>("retriggerRequest"), "to be retriggered: " + error);
    }

    // HexIDE asks for the workspace again only when it is asked to, and a save that changes no declaration asks it for nothing: the pull the save ends does.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task APullASaveEnds_IsFollowedByOneRefresh_AndTheNextPullReportsEveryModule()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HoldTheFirstModuleAskedAbout(started);
        var (server, client, wire) = await ConnectAsync(timeout.Token, tapped: true);
        using var _server = server;
        using var _client = client;

        var pulling = PullAsync(client, new WorkspaceDiagnosticParams { PreviousResultIds = new Container<PreviousResultId>() }, timeout.Token);
        await started.Task.WaitAsync(timeout.Token);
        client.SendNotification("textDocument/didSave", new DidSaveTextDocumentParams { TextDocument = new TextDocumentIdentifier(_open.Id.Uri) });

        await Assert.ThrowsAsync<Exception>(() => pulling);
        await _refreshAsked.Task.WaitAsync(timeout.Token);
        var again = await PullAsync(client, new WorkspaceDiagnosticParams { PreviousResultIds = new Container<PreviousResultId>() }, timeout.Token);

        CollectionAssert.AreEqual(new[] { "Closed.bas full v1.0 v=null 1", "Open.bas full v3.0 v=3 1" }, Reported(again["items"]!));
        Assert.AreEqual(1, RefreshesAsked(wire), "asked once");
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task APullTheClientCancels_AsksForNoRefresh()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HoldTheFirstModuleAskedAbout(started);
        var (server, client, wire) = await ConnectAsync(timeout.Token);
        using var _server = server;
        using var _client = client;
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);

        var pulling = PullAsync(client, new WorkspaceDiagnosticParams { PreviousResultIds = new Container<PreviousResultId>() }, cancelled.Token);
        await started.Task.WaitAsync(timeout.Token);
        await cancelled.CancelAsync();

        await Assert.ThrowsAsync<Exception>(() => pulling);
        // a refresh asked for a pull is written before its error.
        await _errorSent.Task.WaitAsync(timeout.Token);
        Assert.AreEqual(0, RefreshesAsked(wire));
    }

    // the first module's pull waits until it is cancelled; each after it is answered with a finding.
    private void HoldTheFirstModuleAskedAbout(TaskCompletionSource started)
        => _diagnostics.GetAsync(Arg.Any<Uri>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>()).Returns(async call =>
        {
            if (started.TrySetResult())
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            }

            var document = call.Arg<Uri>().AbsolutePath.EndsWith("Open.bas", StringComparison.OrdinalIgnoreCase) ? _open : _closed;
            return DocumentDiagnosticsResult.Fresh(document.Version, [new Diagnostic { Range = new Range(0, 0, 0, 9), Message = $"in {document.Name}" }]);
        });

    private static int RefreshesAsked(List<JObject> wire)
    {
        lock (wire)
        {
            return wire.Count(message => message.Value<string>("method") == "workspace/diagnostic/refresh");
        }
    }

    // the save is read after the requests that came before it are answered: a pull that waited for the sync would hold it back, and what comes after it.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task ASaveSentBehindAPull_IsReadWhileTheWorkspaceIsBeingDefined()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        var defining = new TaskCompletionSource<DefineSymbolsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (symbols, host) = SymbolSyncServiceTests.Build(new ModuleParser().Parse(new Uri(Path.Combine(Root, "Open.bas")), "Public Sub Foo()\r\nEnd Sub"));
        host.SendRequestAsync<DefineSymbolsParams, DefineSymbolsResult>(Arg.Any<DefineSymbolsParams>(), Arg.Any<CancellationToken>()).Returns(defining.Task);
        _symbols = symbols;
        var syncing = symbols.SyncWorkspaceAsync(timeout.Token);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _lifecycle.When(lifecycle => lifecycle.Saved(Arg.Any<Uri>(), Arg.Any<string?>())).Do(_ => saved.TrySetResult());
        var (server, client, _) = await ConnectAsync(timeout.Token);
        using var _server = server;
        using var _client = client;

        var pulling = PullAsync(client, new WorkspaceDiagnosticParams { PreviousResultIds = new Container<PreviousResultId>() }, timeout.Token);
        client.SendNotification("textDocument/didSave", new DidSaveTextDocumentParams { TextDocument = new TextDocumentIdentifier(_open.Id.Uri) });

        await saved.Task.WaitAsync(timeout.Token);
        Assert.IsFalse(syncing.IsCompleted, "the save is read during the sync");
        await Assert.ThrowsAsync<Exception>(() => pulling);

        defining.SetResult(new DefineSymbolsResult { Defined = 1 });
        await syncing.WaitAsync(timeout.Token);
        var again = await PullAsync(client, new WorkspaceDiagnosticParams { PreviousResultIds = new Container<PreviousResultId>() }, timeout.Token);
        CollectionAssert.AreEqual(new[] { "Closed.bas full v1.0 v=null 1", "Open.bas full v3.0 v=3 1" }, Reported(again["items"]!));
    }

    // a program that waits for its client to answer a dialog: the host takes no other text until it is answered. The pull would wait for it, and is
    // declined at once instead, ServerCancelled, which the client is told not to retrigger: it is asked to pull again once the dialog is answered.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task APullWhileADialogIsOpen_IsAnsweredServerCancelled_NotToBeRetriggered_AndTheClientIsAskedAgainOnceItIsAnswered()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pullAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _lifecycle.WhenAllSyncedAsync(Arg.Any<CancellationToken>()).Returns(call => answer.Task.WaitAsync(call.Arg<CancellationToken>()));
        _dialogs.PullAgain = () => pullAgain.TrySetResult();
        var (server, client, wire) = await ConnectAsync(timeout.Token);
        using var _server = server;
        using var _client = client;
        var asked = _dialogs.WhileOpenAsync(() => answer.Task);

        var pulling = PullAsync(client, new WorkspaceDiagnosticParams { PreviousResultIds = new Container<PreviousResultId>() }, timeout.Token);
        try
        {
            await pulling;
            Assert.Fail("the pull was answered while the dialog was open");
        }
        catch (Exception exception) when (exception is not AssertFailedException)
        {
            Assert.IsFalse(timeout.IsCancellationRequested, "the pull was declined at once, not left to wait for the program: " + exception.Message);
        }

        JObject error;
        lock (wire)
        {
            error = (JObject)wire.Single(message => message["error"] is JObject).Value<JObject>("error")!;
        }

        Assert.AreEqual(-32802, error.Value<int>("code"), "ServerCancelled: " + error);
        Assert.IsFalse(error["data"]!.Value<bool>("retriggerRequest"), "a client that retriggers would ask again and again while the dialog is open: " + error);
        Assert.IsFalse(pullAgain.Task.IsCompleted, "the client is not asked to pull again while the dialog is open");

        answer.SetResult(1);
        await asked.WaitAsync(timeout.Token);
        await pullAgain.Task.WaitAsync(timeout.Token);
        var again = await PullAsync(client, new WorkspaceDiagnosticParams { PreviousResultIds = new Container<PreviousResultId>() }, timeout.Token);
        CollectionAssert.AreEqual(new[] { "Closed.bas full v1.0 v=null 1", "Open.bas full v3.0 v=3 1" }, Reported(again["items"]!));
    }
}
