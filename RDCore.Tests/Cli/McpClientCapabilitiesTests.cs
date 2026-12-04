using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Server;
using RDCore.CLI.App.Mcp;
using RDCore.SDK.Client;
using RDCore.SDK.Client.Connection;
using RDCore.SDK.Server.Configuration;
using System.IO.Pipes;
using OmniSharpLanguageServer = OmniSharp.Extensions.LanguageServer.Server.LanguageServer;

namespace RDCore.Tests.Cli;

/// <summary>
/// What the client of <c>rdc mcp</c> says it can do in its <c>initialize</c> request: it applies the edits the language server makes
/// (<c>workspace/applyEdit</c>), as text edits of documents, creating, renaming and deleting no file. A server that is not told so offers an assistant no fix.
/// </summary>
[TestCategory(TestCategories.Wide)]
[TestClass]
public sealed class McpClientCapabilitiesTests
{
    public TestContext TestContext { get; set; } = null!;

    // the language server the client starts and connects to: an OmniSharp server on the pipe, in this process, which keeps the capabilities it is told.
    private sealed class InProcessLanguageServer : IRDCoreServerProcess, IChildConnectionFactory
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<IDisposable> _held = [];

        public TaskCompletionSource<ClientCapabilities> Told { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ProcessId => Environment.ProcessId;

        public bool HasExited => _exit.Task.IsCompleted;

        public int ExitCode => 0;

        public ChildConnection Create()
            => Hold(new ChildConnection(
                this, new RDCore.SDK.Server.RDCorePlatformDefaultTransportLayer(Microsoft.Extensions.Options.Options.Create(new SdkAppOptions())),
                NullLogger<ChildConnection>.Instance));

        public Task StartAsync(string relativePath, string pipeName, CancellationTokenSource tokenSource, string? mode = null)
        {
            var pipe = Hold(new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous));
            _ = ServeAsync(pipe);
            return Task.CompletedTask;
        }

        private async Task ServeAsync(NamedPipeServerStream pipe)
        {
            await pipe.WaitForConnectionAsync();
            Hold(await OmniSharpLanguageServer.From(server => server
                .WithInput(System.IO.Pipelines.PipeReader.Create(pipe))
                .WithOutput(new RDCore.SDK.Server.ConnectionOutput(System.IO.Pipelines.PipeWriter.Create(pipe)))
                .WithSerializer(new RDCore.SDK.Server.Serialization.PullDiagnosticsLspSerializer())
                .OnInitialize((_, request, _) =>
                {
                    Told.TrySetResult(request.Capabilities!);
                    return Task.CompletedTask;
                })
                .OnJsonRequest(RDCorePlatformProtocol.PlatformInitialize, (JToken _, CancellationToken _) => Task.FromResult<JToken>(
                    JObject.FromObject(new { component = (int)CoreServerComponent.LanguageServer, provided = Array.Empty<string>() })))));
        }

        private T Hold<T>(T disposable) where T : IDisposable
        {
            lock (_held)
            {
                _held.Add(disposable);
            }

            return disposable;
        }

        public Task WaitForExitAsync() => _exit.Task;

        public void Shutdown() => _exit.TrySetResult();

        public void Dispose()
        {
            IDisposable[] held;
            lock (_held)
            {
                held = [.. _held];
                _held.Clear();
            }

            _exit.TrySetResult();
            foreach (var disposable in held.OfType<ChildConnection>().Concat<IDisposable>(held.Where(each => each is not ChildConnection).Reverse()))
            {
                disposable.Dispose();
            }
        }
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task TheMcpClient_SaysItAppliesTheEditsOfTheServer_AsTextEditsOfDocuments()
    {
        var token = TestContext.CancellationToken;
        using var languageServer = new InProcessLanguageServer();
        using var client = new RDCoreMcpClientApp(
            Microsoft.Extensions.Options.Options.Create(new SdkAppOptions { Server = { MaxRestartAttempts = 0 } }),
            languageServer,
            NullLogger<RDCoreMcpClientApp>.Instance);
        var platform = Substitute.For<RDCore.SDK.Platform.IPlatformCompositionService>();
        platform.GetManifest().Returns(new RDCore.SDK.Platform.PlatformManifest { LangService = "RDCore.LanguageServer/RDCore.LanguageServer.exe" });
        using var services = new ServiceCollection().AddSingleton(platform).BuildServiceProvider();

        await client.RunAsync(services, []).WaitAsync(token);
        var told = await languageServer.Told.Task.WaitAsync(token);

        var edit = told.Workspace?.WorkspaceEdit.Value;
        Assert.AreEqual(true, told.Workspace?.ApplyEdit.Value, "ApplyEdit");
        Assert.AreEqual(true, edit?.DocumentChanges, "DocumentChanges");
        Assert.AreEqual(0, edit?.ResourceOperations?.Count() ?? 0, "no resource operations");
    }
}
