using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.IO.Abstractions.TestingHelpers;
using System.IO.Pipelines;
using System.IO.Pipes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Client;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Server.Services.States;
using PipeOptions = System.IO.Pipes.PipeOptions;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The language server starts its children with its host, and each is initialized once the server's own initialize settled the workspace and the language
/// its initialize names (<see cref="WorkspaceSettled"/>): settled when the server's initialize is handled, failed when it throws.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class ChildrenStartEarlyTests
{
    // a cap on a hang: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-children-early-ws");

    private readonly ServerStateProvider _state = new(Options.Create(new SdkServerOptions()));
    private readonly ConcurrentQueue<string> _order = new();
    private readonly IRDCoreClientApp _parsingServer = Substitute.For<IRDCoreClientApp>();
    private readonly IRDCoreClientApp _environmentHost = Substitute.For<IRDCoreClientApp>();
    private readonly IWorkspaceService _workspace = Substitute.For<IWorkspaceService>();
    private readonly IWorkspaceRefresh _refresh = Substitute.For<IWorkspaceRefresh>();

    public ChildrenStartEarlyTests()
    {
        _parsingServer.WaitForTerminalAsync().Returns(new TaskCompletionSource().Task);
        _environmentHost.WaitForTerminalAsync().Returns(new TaskCompletionSource().Task);
        _parsingServer.When(child => child.RunAsync(Arg.Any<IServiceProvider>(), Arg.Any<string[]>())).Do(_ => _order.Enqueue("parsing server started"));
        _environmentHost.When(child => child.RunAsync(Arg.Any<IServiceProvider>(), Arg.Any<string[]>())).Do(_ => _order.Enqueue("environment host started"));
        _workspace.When(workspace => workspace.LoadAsync(
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>>?>(),
                Arg.Any<CancellationToken>(), Arg.Any<Action<RDCore.SDK.Workspace.SupportedLanguage>?>()))
            .Do(_ => _order.Enqueue("workspace loaded"));
    }

    // what a child does before it is initialized (its process, its host) runs as the server starts; its initialize waits for the workspace the server
    // loads as it is initialized, and not after it is.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task TheChildren_AreStartedBeforeTheServerIsInitialized_AndWaitForTheWorkspaceItLoads()
    {
        await using var host = LanguageServerContainersTests.HostServices(new MockFileSystem(), _state);
        var waited = host.GetRequiredService<WorkspaceSettled>().WaitAsync(CancellationToken.None);
        var settledAtLoad = true;
        _workspace.When(workspace => workspace.LoadAsync(
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>>?>(),
                Arg.Any<CancellationToken>(), Arg.Any<Action<RDCore.SDK.Workspace.SupportedLanguage>?>()))
            .Do(_ => settledAtLoad = waited.IsCompleted);

        await ServeAsync(host, async (pipe, token) =>
        {
            using var client = await LanguageClient.From(Client(pipe), token);
            Assert.IsTrue(waited.IsCompletedSuccessfully, "settled once the server is initialized");
            await client.Shutdown();
        });

        Assert.IsFalse(settledAtLoad, "the children wait while the workspace is loaded");
        CollectionAssert.AreEquivalent(new[] { "parsing server started", "environment host started" }, _order.Take(2).ToArray());
        Assert.AreEqual("workspace loaded", _order.ElementAt(2), "the children were started before the server was initialized");
    }

    // the names a later change of a module's name is told from are taken once the workspace is loaded, before the client is answered and can open a document.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task TheNamesOfTheModules_AreTakenOnceTheWorkspaceIsLoaded_BeforeTheServerIsInitialized()
    {
        var reload = Substitute.For<IWorkspaceReloadService>();
        reload.When(service => service.WorkspaceLoaded()).Do(_ => _order.Enqueue("names taken"));
        await using var host = LanguageServerContainersTests.HostServices(new MockFileSystem(), _state, reload);
        string[] atInitialized = [];

        await ServeAsync(host, async (pipe, token) =>
        {
            using var client = await LanguageClient.From(Client(pipe), token);
            atInitialized = [.. _order];
            await client.Shutdown();
        });

        CollectionAssert.AreEqual(new[] { "workspace loaded", "names taken" }, atInitialized.Where(step => !step.EndsWith("started", StringComparison.Ordinal)).ToArray());
    }

    // a server whose initialize throws settled nothing: what its children wait for fails, with what failed, and none is initialized with values that were
    // never settled. The request is written as a client writes it and its answer is not waited for: OmniSharp answers no initialize whose handler throws.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AServerWhoseInitializeThrows_FailsWhatItsChildrenWaitFor()
    {
        await using var host = LanguageServerContainersTests.HostServices(new MockFileSystem(), _state);
        var waited = host.GetRequiredService<WorkspaceSettled>().WaitAsync(CancellationToken.None);
        _refresh.When(refresh => refresh.Attach(Arg.Any<ILanguageServerFacade>())).Do(_ => throw new InvalidOperationException("the refresh is broken"));

        await ServeAsync(host, async (pipe, token) =>
        {
            var initialize = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new { processId = (int?)null, rootUri = DocumentUri.FromFileSystemPath(Root).ToString(), capabilities = new { } },
            }));
            await pipe.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {initialize.Length}\r\n\r\n"), token);
            await pipe.WriteAsync(initialize, token);

            // the signal fails before the handler's exception leaves it, as the request is handled: a signal never failed is seen in seconds, not at the cap.
            var failed = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => waited.WaitAsync(TimeSpan.FromSeconds(10), token));
            Assert.AreEqual("the refresh is broken", failed.Message);
            await _state.ProcessTokenSource.CancelAsync();
        });
    }

    private static Action<LanguageClientOptions> Client(NamedPipeClientStream pipe)
        => options => options
            .WithInput(pipe)
            .WithOutput(new ConnectionOutput(PipeWriter.Create(pipe)))
            .WithRootUri(DocumentUri.FromFileSystemPath(Root));

    // the language server, run as its host runs it, until the client it answers over its pipe is done with it.
    private async Task ServeAsync(IServiceProvider host, Func<NamedPipeClientStream, CancellationToken, Task> client)
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        var pipeName = $"rdcore-children-early-{Guid.NewGuid():N}"[..36];
        var transport = Substitute.For<ILanguageServerProtocolTransportLayer>();
        transport.ConfigureServer().Returns(_ => new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous));
        using var app = App(host, transport);
        var serving = app.RunAsync(host, []);

        await using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await pipe.ConnectAsync(timeout.Token);
            await client(pipe, timeout.Token);
        }

        await serving.WaitAsync(timeout.Token);
    }

    // the language server app over the test's children, workspace and refresh, with the platform's signal its children wait for.
    private CoreLanguageServerApp App(IServiceProvider host, ILanguageServerProtocolTransportLayer transport)
    {
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        orchestration.ParsingService.Returns(_parsingServer);
        orchestration.RuntimeEnvironment.Returns(_environmentHost);
        orchestration.Extensions.Returns([]);
        var extensions = Substitute.For<IExtensionsProvider>();
        extensions.Discover().Returns([]);
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        var diagnostics = Substitute.For<IDocumentDiagnosticsService>();
        var publisher = Substitute.For<IDiagnosticsPublisher>();
        return new CoreLanguageServerApp(
            host.GetRequiredService<IOptions<SdkAppOptions>>(), _state, Substitute.For<IPlatformCompositionService>(), orchestration,
            extensions, Substitute.For<IHealthCheckService<CoreLanguageServerApp>>(), transport, _workspace, documents,
            Substitute.For<IWorkspaceProjects>(), parsing, Substitute.For<ISymbolSyncService>(), diagnostics, publisher,
            new EditStatusPublication(
                Substitute.For<IEditStatusMonitor>(), documents, parsing, diagnostics, publisher, NullLogger<EditStatusPublication>.Instance),
            Substitute.For<IClientInteractionRelay>(), Substitute.For<ISessionStopRelay>(), Substitute.For<IWorkProgressReporter>(),
            _refresh, NullLogger<CoreLanguageServerApp>.Instance, settled: host.GetRequiredService<WorkspaceSettled>());
    }
}
