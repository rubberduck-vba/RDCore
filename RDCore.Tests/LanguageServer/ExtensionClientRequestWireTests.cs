using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Client;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Client.Connection;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Server;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using OmniSharpLanguageServer = OmniSharp.Extensions.LanguageServer.Server.LanguageServer;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// An extension's own protocol, over the wire, from a client through the language server to the extension and back: a request reaches the extension and
/// its answer the client, as written; the extension's notifications reach the client in order, and one it does not declare does not; a refusal keeps its
/// code and message; a method of no protocol is not found; a cancelled request is cancelled in the extension; one the extension does not answer before it
/// exits is refused; and a client's notification reaches the extension.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class ExtensionClientRequestWireTests
{
    // a cap on a hang, not a budget: each wait is on the event itself, which a loaded machine gives as late as it does.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    private static readonly ExtensionInfo Manifest = new()
    {
        Name = "RDCore.UnitTesting.exe",
        Title = "RDCore.UnitTesting",
        Version = new Version(1, 0),
        Publisher = "",
        PublisherWebUrl = "",
        Description = "",
        FileHash = "",
        Capabilities = [],
        ClientRequests =
        [
            new ExtensionClientRequests
            {
                Prefix = "rdcore/test/",
                Requests = ["rdcore/test/discover", "rdcore/test/run", "rdcore/test/refused", "rdcore/test/hang"],
                ClientNotifications = ["rdcore/test/stop"],
                Notifications = ["rdcore/test/result"],
            },
        ],
    };

    // the three ends: the client, which asks; the language server, which relays; and the extension, which answers.
    private sealed class Wires : IAsyncDisposable
    {
        private readonly List<IDisposable> _ends = [];

        public LanguageClient Client { get; private set; } = null!;

        public ConcurrentQueue<string> ClientHeard { get; } = new();

        public ConcurrentQueue<string> ExtensionHeard { get; } = new();

        public TaskCompletionSource HangStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource HangCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource StopHeard { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // completes as the extension's process exits, as a child connection's does.
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // completes once the client has heard as many notifications as the run sends.
        public TaskCompletionSource AllHeard { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<Wires> ConnectAsync(int results, CancellationToken token)
        {
            var wires = new Wires();
            OmniSharpLanguageServer? extensionServer = null;

            // the language server's relay, over the platform it was brought up with: one extension, and no workspace to wait for.
            var orchestration = Substitute.For<IPlatformOrchestrationService>();
            var documents = Substitute.For<IWorkspaceDocumentService>();
            documents.WorkspaceRoot.Returns(string.Empty);
            var relay = new ExtensionClientRequestRelay(orchestration, documents, Substitute.For<ISymbolSyncService>(),
                Substitute.For<IDocumentLifecycleService>(), NullLogger<ExtensionClientRequestRelay>.Instance);

            // the extension answers its protocol as RDCore.UnitTesting would: the run sends its results, then answers how many it sent.
            var (extensionServing, toExtensionConnecting) = Connect(
                server => server
                    .OnJsonRequest("rdcore/test/discover", (JToken parameters, CancellationToken _) =>
                    {
                        wires.ExtensionHeard.Enqueue(parameters.ToString(Newtonsoft.Json.Formatting.None));
                        return Task.FromResult<JToken>(JToken.Parse("""{"projects":[{"name":"Project","modules":[{"name":"Tests","tests":["Test1"]}]}]}"""));
                    })
                    .OnJsonRequest("rdcore/test/run", (JToken parameters, CancellationToken _) =>
                    {
                        // one the extension does not declare, sent first: it would reach the client first, were it relayed.
                        extensionServer!.SendNotification("rdcore/test/undeclared", JToken.Parse("{}"));
                        for (var index = 0; index < results; index++)
                        {
                            var result = $$"""{"runId":"{{parameters["runId"]}}","index":{{index}}}""";
                            extensionServer.SendNotification("rdcore/test/result", JToken.Parse(result));
                        }

                        return Task.FromResult<JToken>(JToken.Parse($$"""{"passed":{{results}},"results":{{results}}}"""));
                    })
                    .OnJsonRequest("rdcore/test/refused", (JToken _, CancellationToken _) =>
                        throw new RpcErrorException(-32803, null!, "No test is called 'Tests.Missing'."))
                    .OnJsonRequest("rdcore/test/hang", async (JToken _, CancellationToken cancelled) =>
                    {
                        wires.HangStarted.TrySetResult();
                        try
                        {
                            await Task.Delay(Timeout.Infinite, cancelled);
                        }
                        catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
                        {
                            // heard as the handler's own wait ends: a callback registered on the token is skipped when the handler, woken first, has
                            // already disposed its registration, and the cancellation reached the extension all the same.
                            wires.HangCancelled.TrySetResult();
                            throw;
                        }

                        return JValue.CreateNull();
                    }, new JsonRpcHandlerOptions { RequestProcessType = RequestProcessType.Parallel })
                    .OnJsonNotification("rdcore/test/stop", (JToken parameters, CancellationToken _) =>
                    {
                        wires.ExtensionHeard.Enqueue(parameters.ToString(Newtonsoft.Json.Formatting.None));
                        wires.StopHeard.TrySetResult();
                        return Task.CompletedTask;
                    }),
                // the language server's end of the extension: its connection, configured as the proxy factory configures an extension's.
                client => relay.ConfigureExtension(new RDCoreLanguageClientHandlersConfigurationBuilder(client), Manifest),
                token);
            await Task.WhenAll(extensionServing, toExtensionConnecting);
            extensionServer = await extensionServing;
            var toExtension = await toExtensionConnecting;
            wires._ends.AddRange([extensionServer, toExtension]);
            var extension = Substitute.For<IRDCoreClientApp>();
            extension.ExtensionInfo.Returns(Manifest);
            extension.Channel.Returns(new OmniSharpPlatformChannel(toExtension, peer: "Extension", lost: wires.Exited.Task));
            orchestration.Extensions.Returns([extension]);

            // the client's end of the language server, which answers with the handlers the relay configures, as CoreLanguageServerApp has it do.
            var (languageServerServing, clientConnecting) = Connect(
                server => relay.Configure(new RDCoreLanguageServerHandlersConfigurationBuilder(server)),
                client => client
                    .OnJsonNotification("rdcore/test/result", (JToken parameters, CancellationToken _) =>
                    {
                        wires.ClientHeard.Enqueue(parameters.ToString(Newtonsoft.Json.Formatting.None));
                        if (wires.ClientHeard.Count == results)
                        {
                            wires.AllHeard.TrySetResult();
                        }

                        return Task.CompletedTask;
                    }, new JsonRpcHandlerOptions { RequestProcessType = RequestProcessType.Serial })
                    .OnJsonNotification("rdcore/test/undeclared", (JToken _, CancellationToken _) =>
                    {
                        wires.ClientHeard.Enqueue("undeclared");
                        return Task.CompletedTask;
                    }, new JsonRpcHandlerOptions { RequestProcessType = RequestProcessType.Serial }),
                token);
            await Task.WhenAll(languageServerServing, clientConnecting);
            var languageServer = await languageServerServing;
            relay.Attach(languageServer);
            wires.Client = await clientConnecting;
            wires._ends.AddRange([languageServer, wires.Client]);
            return wires;
        }

        private static (Task<OmniSharpLanguageServer> Serving, Task<LanguageClient> Connecting) Connect(
            Action<OmniSharp.Extensions.LanguageServer.Server.LanguageServerOptions> server, Action<LanguageClientOptions> client, CancellationToken token)
        {
            var toServer = new Pipe();
            var toClient = new Pipe();
            return (
                OmniSharpLanguageServer.From(options => server(options.WithInput(toServer.Reader).WithOutput(toClient.Writer)), token),
                LanguageClient.From(options => client(options.WithInput(toClient.Reader).WithOutput(toServer.Writer)), token));
        }

        public Task<JToken> SendAsync(string method, string parameters, CancellationToken token)
            => Client.SendRequest(method, JToken.Parse(parameters)).Returning<JToken>(token);

        public ValueTask DisposeAsync()
        {
            foreach (var end in _ends)
            {
                end.Dispose();
            }

            return ValueTask.CompletedTask;
        }
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AClientsRequest_ReachesTheExtensionAsWritten_AndItsAnswerReachesTheClientAsWritten()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        await using var wires = await Wires.ConnectAsync(0, timeout.Token);

        var found = await wires.SendAsync("rdcore/test/discover", """{"projects":["Project"]}""", timeout.Token);

        Assert.AreEqual("""{"projects":["Project"]}""", Assert.ContainsSingle(wires.ExtensionHeard));
        Assert.AreEqual("""{"projects":[{"name":"Project","modules":[{"name":"Tests","tests":["Test1"]}]}]}""",
            found.ToString(Newtonsoft.Json.Formatting.None));
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task TheExtensionsNotifications_ReachTheClientInOrder_AndOneItDoesNotDeclareDoesNot()
    {
        const int Results = 20;
        using var timeout = new CancellationTokenSource(SafetyCap);
        await using var wires = await Wires.ConnectAsync(Results, timeout.Token);

        var summary = await wires.SendAsync("rdcore/test/run", """{"runId":"r1"}""", timeout.Token);
        // the notifications were sent before the answer, which says how many: the client waits for those it has not handled.
        Assert.AreEqual(Results, summary["results"]!.Value<int>());
        await wires.AllHeard.Task.WaitAsync(timeout.Token);

        CollectionAssert.AreEqual(
            Enumerable.Range(0, Results).Select(index => $$"""{"runId":"r1","index":{{index}}}""").ToArray(), wires.ClientHeard.ToArray(),
            "the undeclared notification, sent first, would be first");
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task TheExtensionsRefusal_ReachesTheClient_WithItsCodeAndMessage()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        await using var wires = await Wires.ConnectAsync(0, timeout.Token);

        var refused = await Assert.ThrowsAsync<RequestException>(() => wires.SendAsync("rdcore/test/refused", "{}", timeout.Token));

        Assert.AreEqual(-32803, refused.ErrorCode);
        Assert.AreEqual("No test is called 'Tests.Missing'.", refused.Message);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AMethodOfNoProtocol_IsNotFound()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        await using var wires = await Wires.ConnectAsync(0, timeout.Token);

        var refused = await Assert.ThrowsAsync<RequestException>(() => wires.SendAsync("rdcore/coverage/report", "{}", timeout.Token));

        Assert.AreEqual(-32601, refused.ErrorCode, "MethodNotFound: the extension is not installed");
        Assert.IsEmpty(wires.ExtensionHeard);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task ARequestTheClientCancels_IsCancelledInTheExtension()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        await using var wires = await Wires.ConnectAsync(0, timeout.Token);
        using var asked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);

        var hanging = wires.SendAsync("rdcore/test/hang", "{}", asked.Token);
        await wires.HangStarted.Task.WaitAsync(timeout.Token);
        await asked.CancelAsync();

        await wires.HangCancelled.Task.WaitAsync(timeout.Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => hanging);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task ARequestTheExtensionExitsWithoutAnswering_IsRefusedAsFailed()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        await using var wires = await Wires.ConnectAsync(0, timeout.Token);

        var hanging = wires.SendAsync("rdcore/test/hang", "{}", timeout.Token);
        await wires.HangStarted.Task.WaitAsync(timeout.Token);
        wires.Exited.SetResult();

        var refused = await Assert.ThrowsAsync<RequestException>(() => hanging);
        Assert.AreEqual(-32803, refused.ErrorCode);
        StringAssert.Contains(refused.Message, "'RDCore.UnitTesting'");
        StringAssert.Contains(refused.Message, "exited");
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AClientsNotification_ReachesTheExtensionAsWritten()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        await using var wires = await Wires.ConnectAsync(0, timeout.Token);

        wires.Client.SendNotification("rdcore/test/stop", JToken.Parse("""{"runId":"r1"}"""));

        await wires.StopHeard.Task.WaitAsync(timeout.Token);
        Assert.AreEqual("""{"runId":"r1"}""", Assert.ContainsSingle(wires.ExtensionHeard));
    }
}
