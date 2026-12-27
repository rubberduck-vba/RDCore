using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.IO.Pipelines;
using System.IO.Pipes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Client;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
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
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Progress;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Server.Services.States;
using PipeOptions = System.IO.Pipes.PipeOptions;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The language server's two containers, as it runs over its pipe: the container its handlers are made in takes the services of its host's container as
/// they are, and leaves them to the host's container, which made them and is the one that disposes them.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class LanguageServerContainersTests
{
    // a cap on a hang: each wait is on the event itself, which a loaded machine brings as late as it does.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-ls-containers-ws");
    private static readonly string Frx = Path.Combine(Root, "Dialog.frx");

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AFileARenameStaged_OutlivesTheServer_AndIsDeletedWithTheHost()
    {
        var files = new MockFileSystem(new Dictionary<string, MockFileData> { [Frx] = new([1, 2, 3, 4]) });
        var state = new ServerStateProvider(Options.Create(new SdkServerOptions()));
        var host = HostServices(files, state);
        var staged = host.GetRequiredService<StagedFiles>().Stage(DocumentUri.FromFileSystemPath(Frx), [1, 2, 3, 4], [5, 6, 7]);
        Assert.IsNotNull(staged, "staged beside the .frx it replaces");
        var path = staged.Staged.GetFileSystemPath();

        // the client is about to rename the staged file, which the server's handler verifies with the host's staged files; then it stops the server.
        await ServeAsync(host, state, async (client, token) => Assert.IsNull(await client.SendRequest(
            "workspace/willRenameFiles",
            new WillRenameWorkspaceFilesParams
        {
            Files = [new WorkspaceFileRename { OldUri = staged.Staged.ToString(), NewUri = staged.Target.ToString() }],
        }).Returning<WorkspaceEdit?>(token), "the server answers without an edit"));

        Assert.IsTrue(files.File.Exists(path), "the server's container leaves what the host's container made");
        await host.DisposeAsync();
        Assert.IsFalse(files.File.Exists(path), "which deletes it as it is disposed");
    }

    // the handlers, made in the server's container, keep the text of a form's document where the host's services read it: the rename's and the tools'.
    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AFormDocumentTheClientOpens_IsKeptByTheHostsService()
    {
        var state = new ServerStateProvider(Options.Create(new SdkServerOptions()));
        await using var host = HostServices(new MockFileSystem(), state);
        var xaml = DocumentUri.FromFileSystemPath(Path.Combine(Root, "Board.xaml"));

        // the server answers the client's shutdown after what the client sent before it.
        await ServeAsync(host, state, (client, token) =>
        {
            client.SendNotification(new DidOpenTextDocumentParams
            {
                TextDocument = new TextDocumentItem { Uri = xaml, LanguageId = "xml", Version = 1, Text = "<Form />" },
            });
            return Task.CompletedTask;
        });

        Assert.AreEqual(("<Form />", 1), host.GetRequiredService<OpenFormDocuments>().Of(xaml.GetFileSystemPath()));
    }

    // the host's container, as the language server's host makes it: the platform's services, over the test's file system and options, and the changes of the
    // workspace a test gives in the place of the platform's.
    internal static ServiceProvider HostServices(IFileSystem files, IServerStateProvider state, IWorkspaceReloadService? reload = null)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IOptions<SdkAppOptions>>(Options.Create(new SdkAppOptions()))
            .AddSingleton(files)
            .AddSingleton(state)
            .AddPlatformCoordination(new Version(0, 0, 0), runsOneProgram: false);

        // and what the SDK's host registers besides, which the platform's services take: a stand-in for each.
        foreach (var type in SdkServicesTaken(services))
        {
            services.AddSingleton(type, Substitute.For([type], []));
        }

        if (reload is not null)
        {
            services.AddSingleton(reload);
        }

        return services.BuildServiceProvider();
    }

    // the SDK's interfaces that a type of the language server takes and that the platform's services do not register.
    private static IEnumerable<Type> SdkServicesTaken(IServiceCollection services)
        => typeof(CoreLanguageServerApp).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false })
            .SelectMany(type => type.GetConstructors(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
            .SelectMany(constructor => constructor.GetParameters())
            .Select(parameter => parameter.ParameterType)
            .Concat([typeof(ILiveSettings), typeof(IPlatformEnvironment)])
            .Where(type => type is { IsInterface: true, IsGenericType: false } && type.Namespace?.StartsWith("RDCore.SDK", StringComparison.Ordinal) == true)
            .Distinct()
            .Where(type => services.All(descriptor => descriptor.ServiceType != type))
            .ToList();

    // the language server, run as its host runs it, until the client it answers over its pipe stops it.
    private static async Task ServeAsync(IServiceProvider host, IServerStateProvider state, Func<LanguageClient, CancellationToken, Task> client)
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        var pipeName = $"rdcore-containers-{Guid.NewGuid():N}";
        var transport = Substitute.For<ILanguageServerProtocolTransportLayer>();
        transport.ConfigureServer().Returns(_ => new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous));
        using var app = App(host, state, transport);
        var serving = app.RunAsync(host, []);

        await using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await pipe.ConnectAsync(timeout.Token);
            // LanguageClient.From sends initialize, and returns once it is answered.
            using var languageClient = await LanguageClient.From(options => options
                .WithInput(pipe)
                .WithOutput(new ConnectionOutput(PipeWriter.Create(pipe)))
                .WithRootUri(DocumentUri.FromFileSystemPath(Root)), timeout.Token);
            await client(languageClient, timeout.Token);
            await languageClient.Shutdown();
        }

        await serving.WaitAsync(timeout.Token);
    }

    // the language server app, with the platform's components up for as long as it runs, and a workspace that loads nothing.
    private static CoreLanguageServerApp App(IServiceProvider host, IServerStateProvider state, ILanguageServerProtocolTransportLayer transport)
    {
        var orchestration = Substitute.For<IPlatformOrchestrationService>();
        var parsingServer = Substitute.For<IRDCoreClientApp>();
        var environmentHost = Substitute.For<IRDCoreClientApp>();
        parsingServer.WaitForTerminalAsync().Returns(new TaskCompletionSource().Task);
        environmentHost.WaitForTerminalAsync().Returns(new TaskCompletionSource().Task);
        orchestration.ParsingService.Returns(parsingServer);
        orchestration.RuntimeEnvironment.Returns(environmentHost);
        orchestration.Extensions.Returns([]);
        var extensions = Substitute.For<IExtensionsProvider>();
        extensions.Discover().Returns([]);
        var documents = Substitute.For<IWorkspaceDocumentService>();
        var parsing = Substitute.For<IParsingClientService>();
        var diagnostics = Substitute.For<IDocumentDiagnosticsService>();
        var publisher = Substitute.For<IDiagnosticsPublisher>();
        return new CoreLanguageServerApp(
            host.GetRequiredService<IOptions<SdkAppOptions>>(), state, Substitute.For<IPlatformCompositionService>(), orchestration,
            extensions, Substitute.For<IHealthCheckService<CoreLanguageServerApp>>(), transport, Substitute.For<IWorkspaceService>(), documents,
            Substitute.For<IWorkspaceProjects>(), parsing, Substitute.For<ISymbolSyncService>(), diagnostics, publisher,
            new EditStatusPublication(
                Substitute.For<IEditStatusMonitor>(), documents, parsing, diagnostics, publisher, NullLogger<EditStatusPublication>.Instance),
            Substitute.For<IClientInteractionRelay>(), Substitute.For<ISessionStopRelay>(), Substitute.For<IWorkProgressReporter>(),
            Substitute.For<IWorkspaceRefresh>(),
            NullLogger<CoreLanguageServerApp>.Instance);
    }
}
