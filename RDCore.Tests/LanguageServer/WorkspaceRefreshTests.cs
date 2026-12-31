using System.IO.Abstractions.TestingHelpers;
using System.IO.Pipelines;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Client;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.Parsing;
using OmniSharpLanguageServer = OmniSharp.Extensions.LanguageServer.Server.LanguageServer;
using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// What a client shows of the documents it did not change is refreshed once another module changed what it declares: each refresh the client says it is
/// asked for (<c>refreshSupport</c>), once for a burst of changes, as a request; and none for a change that no other module can tell.
/// </summary>
[TestClass]
public sealed class WorkspaceRefreshTests
{
    private static readonly string[] Methods = [.. WorkspaceRefresh.Requests.Select(request => request.Method)];

    // a client that says it is asked for every refresh.
    private static WorkspaceClientCapabilities Refreshing() => new()
    {
        Diagnostics = new DiagnosticWorkspaceClientCapabilities { RefreshSupport = true },
        SemanticTokens = new SemanticTokensWorkspaceCapability { RefreshSupport = true },
        InlayHint = new InlayHintWorkspaceClientCapabilities { RefreshSupport = true },
        CodeLens = new CodeLensWorkspaceClientCapabilities { RefreshSupport = true },
    };

    private static ILanguageServerFacade ServerFor(WorkspaceClientCapabilities? workspace)
    {
        var server = Substitute.For<ILanguageServerFacade>();
        server.ClientSettings.Returns(new InitializeParams { Capabilities = new ClientCapabilities { Workspace = workspace } });
        return server;
    }

    [TestMethod]
    public void AClientThatSaysItRefreshes_IsAskedEachRefresh()
        => CollectionAssert.AreEquivalent(new[]
            {
                "workspace/diagnostic/refresh", "workspace/semanticTokens/refresh", "workspace/inlayHint/refresh", "workspace/codeLens/refresh",
            },
            WorkspaceRefresh.SupportedBy(ServerFor(Refreshing())).ToArray());

    [TestMethod]
    public void AClientThatSaysItRefreshesSome_IsAskedThose()
        => CollectionAssert.AreEqual(new[] { "workspace/codeLens/refresh" }, WorkspaceRefresh.SupportedBy(ServerFor(new WorkspaceClientCapabilities
        {
            CodeLens = new CodeLensWorkspaceClientCapabilities { RefreshSupport = true },
            InlayHint = new InlayHintWorkspaceClientCapabilities { RefreshSupport = false },
        })).ToArray());

    [TestMethod]
    public void AClientThatDoesNot_IsNot()
    {
        Assert.IsEmpty(WorkspaceRefresh.SupportedBy(ServerFor(null)));
        Assert.IsEmpty(WorkspaceRefresh.SupportedBy(ServerFor(new WorkspaceClientCapabilities())));
    }

    // what the server registers for a client that sent none of a capability is a capability with no value.
    [TestMethod]
    public void ACapabilityWithNoValue_IsNoSupport_AndThrowsNothing()
        => Assert.IsEmpty(WorkspaceRefresh.SupportedBy(ServerFor(new WorkspaceClientCapabilities
        {
            Diagnostics = new(true), SemanticTokens = new(true), InlayHint = new(true), CodeLens = new(true),
        })));

    [TestMethod]
    public void AChange_ChangesTheGeneration_AtOnce()
    {
        using var refresh = new WorkspaceRefresh(TimeSpan.FromHours(1));
        var before = refresh.Generation;

        refresh.Changed();

        Assert.AreNotEqual(before, refresh.Generation, "a pull that comes before the request is not answered unchanged");
    }

    // each change comes before the burst of the one before it is over: the client is asked once, when the last one's is.
    [TestMethod]
    public void ABurstOfChanges_AsksForEachRefreshOnce()
    {
        var server = ServerFor(Refreshing());
        var clock = new ManualClock();
        using var refresh = new WorkspaceRefresh(TimeSpan.FromMilliseconds(100), clock);
        refresh.Attach(server);

        for (var change = 0; change < 5; change++)
        {
            refresh.Changed();
            clock.Advance(TimeSpan.FromMilliseconds(99));
        }

        foreach (var method in Methods)
        {
            server.DidNotReceive().SendRequest(method);
        }

        clock.Advance(TimeSpan.FromMilliseconds(1));
        foreach (var method in Methods)
        {
            server.Received(1).SendRequest(method);
        }

        Assert.AreEqual(0, clock.Pending, "and nothing more is to be asked");
    }

    // what a module's code refers to is what its code lenses count, and nothing else of another module is of it.
    [TestMethod]
    public void AChangeOfWhatCodeRefersTo_AsksForTheCodeLensesAlone_AndLeavesTheGeneration()
    {
        var server = ServerFor(Refreshing());
        using var refresh = new WorkspaceRefresh(TimeSpan.Zero);
        refresh.Attach(server);
        var before = refresh.Generation;

        refresh.ReferencesChanged();

        server.Received(1).SendRequest(WorkspaceRefresh.CodeLensRefresh);
        foreach (var method in Methods.Where(method => method != WorkspaceRefresh.CodeLensRefresh))
        {
            server.DidNotReceive().SendRequest(method);
        }

        Assert.AreEqual(before, refresh.Generation, "the diagnostics of the other modules are what they were");
    }

    // a pull declined while a dialog was open is asked again, and nothing else: what the client was last answered is still what is found out.
    [TestMethod]
    public void APullDeclined_AsksForTheDiagnosticsAlone_AndLeavesTheGeneration()
    {
        var server = ServerFor(Refreshing());
        using var refresh = new WorkspaceRefresh(TimeSpan.Zero);
        refresh.Attach(server);
        var before = refresh.Generation;

        refresh.PullsDeclined();

        server.Received(1).SendRequest(WorkspaceRefresh.DiagnosticRefresh);
        foreach (var method in Methods.Where(method => method != WorkspaceRefresh.DiagnosticRefresh))
        {
            server.DidNotReceive().SendRequest(method);
        }

        Assert.AreEqual(before, refresh.Generation, "no document is answered in full for it");
    }

    // a burst of a declined pull and a change of what code refers to asks for both of those, once each, and for nothing else.
    [TestMethod]
    public void ABurstOfADeclinedPullAndAChangeOfReferences_AsksForTheDiagnosticsAndTheCodeLenses_Once()
    {
        var server = ServerFor(Refreshing());
        var clock = new ManualClock();
        using var refresh = new WorkspaceRefresh(TimeSpan.FromMilliseconds(100), clock);
        refresh.Attach(server);

        refresh.PullsDeclined();
        refresh.ReferencesChanged();
        refresh.PullsDeclined();
        clock.Advance(TimeSpan.FromMilliseconds(100));

        server.Received(1).SendRequest(WorkspaceRefresh.DiagnosticRefresh);
        server.Received(1).SendRequest(WorkspaceRefresh.CodeLensRefresh);
        server.DidNotReceive().SendRequest("workspace/semanticTokens/refresh");
        server.DidNotReceive().SendRequest("workspace/inlayHint/refresh");
    }

    // a burst of both is asked for once, and for every refresh.
    [TestMethod]
    public void ABurstOfChangesOfBothKinds_AsksForEachRefreshOnce()
    {
        var server = ServerFor(Refreshing());
        var clock = new ManualClock();
        using var refresh = new WorkspaceRefresh(TimeSpan.FromMilliseconds(100), clock);
        refresh.Attach(server);

        refresh.ReferencesChanged();
        refresh.Changed();
        refresh.ReferencesChanged();
        clock.Advance(TimeSpan.FromMilliseconds(100));

        foreach (var method in Methods)
        {
            server.Received(1).SendRequest(method);
        }

        Assert.AreEqual(0, clock.Pending, "and nothing more is to be asked");
    }

    // ---- over an actual connection: OmniSharp 0.19.9's own Send*Refresh write a notification, with no id ----

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-refresh-ws");
    private static readonly Uri ModuleA = new(Path.Combine(Root, "A.bas"));

    private const string A = "Public Function Twice(ByVal Value As Long) As Long\r\n    Twice = Value * 2\r\nEnd Function\r\n";

    // what a connection waits on is the event itself: the connection made, the server's message written. The cap only keeps one that never comes from
    // hanging the run; a loaded machine takes as long as it takes.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    // the server, its client, what the server wrote to the client, and a lifecycle of documents that asks the client to refresh.
    private sealed class Connection : IAsyncDisposable
    {
        private readonly StringBuilder _wire = new();
        // released each time the server writes to the wire: what a wait for a message wakes on.
        private readonly SemaphoreSlim _written = new(0);
        private readonly MockFileSystem _files = new();
        private OmniSharp.Extensions.LanguageServer.Protocol.Server.ILanguageServer? _server;
        private LanguageClient? _client;
        private WorkspaceRefresh? _refresh;

        public DocumentLifecycleService Documents { get; private set; } = null!;

        // what the burst of the refresh is timed by: the client is asked only once the test moves it past the burst.
        public ManualClock Clock { get; } = new();

        public static async Task<Connection> OpenAsync(CancellationToken token)
        {
            var connection = new Connection();
            await connection.StartAsync(token);
            return connection;
        }

        private async Task StartAsync(CancellationToken token)
        {
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var toClient = new Pipe();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    var read = await serverToClient.Reader.ReadAsync();
                    foreach (var segment in read.Buffer)
                    {
                        lock (_wire)
                        {
                            _wire.Append(Encoding.UTF8.GetString(segment.Span));
                        }

                        _ = _written.Release();

                        await toClient.Writer.WriteAsync(segment);
                    }

                    serverToClient.Reader.AdvanceTo(read.Buffer.End);
                    if (read.IsCompleted)
                    {
                        await toClient.Writer.CompleteAsync();
                        return;
                    }
                }
            });

            var serverTask = OmniSharpLanguageServer.From(options => options.WithInput(clientToServer.Reader).WithOutput(serverToClient.Writer), token);
            var clientTask = LanguageClient.From(options => options
                .WithInput(toClient.Reader)
                .WithOutput(clientToServer.Writer)
                .WithClientCapabilities(new ClientCapabilities { Workspace = Refreshing() }), token);
            _server = await serverTask;
            _client = await clientTask;

            _refresh = new WorkspaceRefresh(TimeSpan.FromMilliseconds(100), Clock);
            _refresh.Attach(_server);

            var documents = new WorkspaceDocumentService(
                new DocumentStateProvider(NullLogger<DocumentStateProvider>.Instance), NullLogger<WorkspaceDocumentService>.Instance, _files.Path, _files.File);
            documents.Initialize(Root);
            var parsing = Substitute.For<IParsingClientService>();
            parsing.ParseDocumentAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(new ModuleParser().Parse((Uri)call[0], documents.TryGetDocument((Uri)call[0], out var document) ? document.Text : string.Empty)));
            var diagnostics = Substitute.For<IDocumentDiagnosticsService>();
            diagnostics.GetPhaseAsync(Arg.Any<Uri>(), Arg.Any<AnalysisPhase>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(DocumentDiagnosticsResult.Fresh(1, [])));
            var symbols = Substitute.For<ISymbolSyncService>();
            symbols.SyncWorkspaceAsync(Arg.Any<CancellationToken>(), Arg.Any<IProgress<RDCore.SDK.Server.Progress.WorkProgressStep>?>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(true);
            Documents = new DocumentLifecycleService(documents, parsing, symbols, diagnostics, Substitute.For<IDiagnosticsPublisher>(),
                _refresh, NullLogger<DocumentLifecycleService>.Instance, editDelay: TimeSpan.Zero);
        }

        public string Wire
        {
            get
            {
                lock (_wire)
                {
                    return _wire.ToString();
                }
            }
        }

        // each message the server wrote for a method.
        public IReadOnlyList<string> MessagesOf(string method)
            => [.. Regex.Split(Wire, "Content-Length: \\d+\\r\\n\\r\\n").Where(message => message.Contains($"\"method\":\"{method}\"", StringComparison.Ordinal))];

        // what the server wrote comes as the transport delivers it: the condition is looked at again each time the server writes, until it holds.
        public async Task WaitForAsync(Func<bool> condition)
        {
            using var cap = new CancellationTokenSource(SafetyCap);
            while (!condition())
            {
                await _written.WaitAsync(cap.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _refresh?.Dispose();
            _client?.Dispose();
            _server?.Dispose();
            _written.Dispose();
            await Task.CompletedTask;
        }
    }

    [TestMethod]
    public async Task AChangeOfWhatAModuleDeclares_AsksForEachRefresh_AsARequest_OnTheWire()
    {
        using var connecting = new CancellationTokenSource(SafetyCap);
        await using var connection = await Connection.OpenAsync(connecting.Token);
        connection.Documents.Opened(ModuleA, A, 1);
        await connection.Documents.WhenRefreshedAsync(ModuleA);

        // the procedure another module calls is gone.
        connection.Documents.Changed(ModuleA, 2, [new TextDocumentContentChangeEvent { Text = A.Replace("Twice", "Thrice") }]);
        await connection.Documents.WhenRefreshedAsync(ModuleA);
        connection.Clock.Advance(TimeSpan.FromMilliseconds(100));
        await connection.WaitForAsync(() => Methods.All(method => connection.MessagesOf(method).Count == 1));

        foreach (var method in Methods)
        {
            var message = connection.MessagesOf(method).Single();
            StringAssert.Contains(message, "\"id\":", $"{method} is a request, which the client answers");
        }
    }

    [TestMethod]
    public async Task AChangeNoOtherModuleCanTell_AsksForNoRefresh()
    {
        using var connecting = new CancellationTokenSource(SafetyCap);
        await using var connection = await Connection.OpenAsync(connecting.Token);
        var thrice = A.Replace("Twice", "Thrice");
        connection.Documents.Opened(ModuleA, A, 1);
        await connection.Documents.WhenRefreshedAsync(ModuleA);
        connection.Documents.Changed(ModuleA, 2, [new TextDocumentContentChangeEvent { Text = thrice }]);
        await connection.Documents.WhenRefreshedAsync(ModuleA);
        connection.Clock.Advance(TimeSpan.FromMilliseconds(100));
        await connection.WaitForAsync(() => Methods.All(method => connection.MessagesOf(method).Count == 1));
        Assert.AreEqual(Methods.Length, Methods.Sum(method => connection.MessagesOf(method).Count), "a change the other modules can tell asks once for each");

        connection.Documents.Changed(ModuleA, 3, [new TextDocumentContentChangeEvent { Text = thrice.Replace("Value * 2", "Value * 3 ' thrice") }]);
        await connection.Documents.WhenRefreshedAsync(ModuleA);

        // a refresh that asked for one would have its burst to wait out: none is.
        Assert.AreEqual(0, connection.Clock.Pending, "a literal and a comment in a function's body are its own");
        Assert.AreEqual(Methods.Length, Methods.Sum(method => connection.MessagesOf(method).Count));
    }
}
