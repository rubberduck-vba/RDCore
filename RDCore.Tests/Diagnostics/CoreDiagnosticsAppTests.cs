using System.IO.Pipes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.LanguageServer.Client;
using RDCore.Diagnostics;
using RDCore.Parsing;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.ProtocolExtensions;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Server.Services.States;

namespace RDCore.Tests.Diagnostics;

[TestClass]
public sealed class CoreDiagnosticsAppTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(90);

    // an empty catalogue would say every annotation an extension declares is unrecognized (RDC00419): a platform that cannot discover its extensions has
    // no catalogue to say it by, and the request that needs one fails instead of answering with findings that are wrong.
    [TestMethod]
    public async Task WhenTheExtensionsCannotBeDiscovered_TheDiagnoseRequestFails_AndNoAnnotationIsCalledUnrecognized()
    {
        var extensions = Substitute.For<IExtensionsProvider>();
        extensions.Discover().Returns(_ => throw new InvalidOperationException("discovery failed"));
        using var state = new ServerStateProvider(new ConfigurationBuilder().Build());
        using var external = new ServiceCollection().AddLogging().AddSingleton<IServerStateProvider>(state).BuildServiceProvider();
        using var timeout = new CancellationTokenSource(Bound);
        var pipeName = $"rdcore-diagnostics-test-{Guid.NewGuid():N}";
        using var serverPipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var transport = Substitute.For<ILanguageServerProtocolTransportLayer>();
        transport.ConfigureServer().Returns(serverPipe);
        using var app = new CoreDiagnosticsApp(Options.Create(new SdkAppOptions()), Options.Create(new DiagnosticsOptions()), state,
            new HealthCheckService<CoreDiagnosticsApp>(
                NullLogger<HealthCheckService<CoreDiagnosticsApp>>.Instance, state, Options.Create(new SdkServerOptions())),
            transport, extensions, NullLogger<CoreDiagnosticsApp>.Instance);
        var running = app.RunAsync(external, []);

        await using var clientPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await clientPipe.ConnectAsync(timeout.Token);
        using var client = await LanguageClient.From(options => options
            .WithInput(clientPipe)
            .WithOutput(new ConnectionOutput(System.IO.Pipelines.PipeWriter.Create(clientPipe)))
            .WithSerializer(new RDCore.SDK.Server.Serialization.PullDiagnosticsLspSerializer()), timeout.Token);
        var uri = new Uri("file:///C:/Fixture/Probe.bas");
        var parse = new ModuleParser().Parse(uri, "'@TestMethod\r\nSub Probe()\r\nEnd Sub\r\n");
        var request = new DiagnoseDocumentParams { Json = PlatformJson.Serialize(new DiagnoseDocumentPayload(uri, 1, parse, null)) };

        var thrown = await Assert.ThrowsAsync<Exception>(() => client.SendRequest<DiagnoseDocumentResult>(request, timeout.Token));

        Assert.IsFalse(thrown is OperationCanceledException, "the request failed: it was not left waiting");

        await state.ProcessTokenSource.CancelAsync();
        await running.WaitAsync(timeout.Token);
    }
}
