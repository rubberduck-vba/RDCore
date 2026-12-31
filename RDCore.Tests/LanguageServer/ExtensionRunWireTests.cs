using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Client;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Symbols;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using OmniSharpLanguageServer = OmniSharp.Extensions.LanguageServer.Server.LanguageServer;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The run requests of an extension, over the wire, as the language server answers them: an extension that declares the <see cref="RunProcedures"/> platform
/// service opens a run session, runs a procedure in it and closes it, each request reaching the environment host and its answer coming back; one that does not
/// declare it is refused, and nothing it asks reaches the host.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class ExtensionRunWireTests
{
    // a cap on a hang, not a budget: each wait is on the answer itself, which a loaded machine gives as late as it does.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    private static readonly Uri Project = new("file:///ws/Project.rdproj");

    private static ExtensionInfo Extension(params string[] services) => new()
    {
        Name = "RDCore.UnitTesting.exe",
        Title = "RDCore.UnitTesting",
        Version = new Version(1, 0),
        Publisher = "",
        PublisherWebUrl = "",
        Description = "",
        FileHash = "",
        Capabilities = [],
        PlatformServices = services,
    };

    // the three ends: the extension, which asks; the language server, a client of the extension's as of every child's; and the environment host, which runs.
    private sealed class Wires : IAsyncDisposable
    {
        private readonly List<IDisposable> _ends = [];

        public ConcurrentQueue<object> HostHeard { get; } = new();

        public OmniSharpLanguageServer Extension { get; private set; } = null!;

        public static async Task<Wires> ConnectAsync(ExtensionInfo extension, CancellationToken token)
        {
            var wires = new Wires();

            // the host answers as the environment host does: by its own session ids, and the run with what the program did.
            var (hostServing, hostConnecting) = Connect(
                server => server
                    .OnRequest<HostRunSessionOpenParams, HostRunSessionOpenResult>(RDCoreComponentProtocol.HostRunSessionOpen, (request, _) =>
                    {
                        wires.HostHeard.Enqueue(request);
                        return Task.FromResult(new HostRunSessionOpenResult { SessionId = "host-7" });
                    })
                    .OnRequest<HostRunSessionExecuteParams, HostRunSessionExecuteResult>(RDCoreComponentProtocol.HostRunSessionExecute, (request, _) =>
                    {
                        wires.HostHeard.Enqueue(request);
                        return Task.FromResult(new HostRunSessionExecuteResult
                        {
                            Outcome = ExecutionOutcome.RuntimeError,
                            ErrorNumber = 11,
                            ErrorMessage = $"{request.ModuleName}.{request.EntryPoint} in {request.SessionId}",
                            SessionReset = true,
                        });
                    })
                    .OnRequest<HostRunSessionConstantValuesParams, HostRunSessionConstantValuesResult>(
                        RDCoreComponentProtocol.HostRunSessionConstantValues, (request, _) =>
                        {
                            wires.HostHeard.Enqueue(request);
                            return Task.FromResult(new HostRunSessionConstantValuesResult
                            {
                                Values = [new RunConstantValue { Value = new RunValue("Integer", "6") }, new RunConstantValue { ErrorNumber = 6 }],
                            });
                        })
                    .OnRequest<HostRunSessionCloseParams, HostRunSessionCloseResult>(RDCoreComponentProtocol.HostRunSessionClose, (request, _) =>
                    {
                        wires.HostHeard.Enqueue(request);
                        return Task.FromResult(new HostRunSessionCloseResult { Closed = true });
                    }),
                _ => { },
                token);
            await Task.WhenAll(hostServing, hostConnecting);
            var hostServer = await hostServing;
            var toHost = await hostConnecting;
            wires._ends.AddRange([hostServer, toHost]);

            // the language server's end of the host, as the broker sees it.
            var host = Substitute.For<IRDCoreClientApp>();
            host.SendRequestAsync<HostRunSessionOpenParams, HostRunSessionOpenResult>(Arg.Any<HostRunSessionOpenParams>(), Arg.Any<CancellationToken>())
                .Returns(call => toHost.SendRequest<HostRunSessionOpenResult>(call.Arg<HostRunSessionOpenParams>(), call.Arg<CancellationToken>()));
            host.SendRequestAsync<HostRunSessionExecuteParams, HostRunSessionExecuteResult>(
                    Arg.Any<HostRunSessionExecuteParams>(), Arg.Any<CancellationToken>())
                .Returns(call => toHost.SendRequest<HostRunSessionExecuteResult>(call.Arg<HostRunSessionExecuteParams>(), call.Arg<CancellationToken>()));
            host.SendRequestAsync<HostRunSessionConstantValuesParams, HostRunSessionConstantValuesResult>(
                    Arg.Any<HostRunSessionConstantValuesParams>(), Arg.Any<CancellationToken>())
                .Returns(call => toHost.SendRequest<HostRunSessionConstantValuesResult>(
                    call.Arg<HostRunSessionConstantValuesParams>(), call.Arg<CancellationToken>()));
            host.SendRequestAsync<HostRunSessionCloseParams, HostRunSessionCloseResult>(Arg.Any<HostRunSessionCloseParams>(), Arg.Any<CancellationToken>())
                .Returns(call => toHost.SendRequest<HostRunSessionCloseResult>(call.Arg<HostRunSessionCloseParams>(), call.Arg<CancellationToken>()));
            var orchestration = Substitute.For<IPlatformOrchestrationService>();
            orchestration.RuntimeEnvironment.Returns(host);
            var broker = new RunSessionBroker(orchestration, new HostProgramLane(), Substitute.For<ISymbolSyncService>(), NullLogger<RunSessionBroker>.Instance);

            // the language server answers the extension with the handlers and services its proxy factory gives an extension's connection.
            var (extensionServing, languageServerConnecting) = Connect(
                _ => { },
                client => client
                    .WithServices(services => services.AddSingleton(new ExtensionConnection(extension)).AddSingleton<RunSessionBroker>(broker))
                    .WithHandler<ExtensionRunOpenHandler>()
                    .WithHandler<ExtensionRunExecuteHandler>()
                    .WithHandler<ExtensionRunConstantValuesHandler>()
                    .WithHandler<ExtensionRunCloseHandler>(),
                token);
            await Task.WhenAll(extensionServing, languageServerConnecting);
            wires.Extension = await extensionServing;
            wires._ends.AddRange([wires.Extension, await languageServerConnecting]);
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
    public async Task AnExtensionThatDeclaresTheService_RunsInTheHost_AndHasTheHostsAnswer()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        await using var wires = await Wires.ConnectAsync(Extension(PlatformService.NameOf<RunProcedures>()), timeout.Token);

        var opened = await wires.Extension.SendRequest(new RunOpenParams { ProjectUri = Project }, timeout.Token);
        var ran = await wires.Extension.SendRequest(
            new RunExecuteParams { SessionId = opened.SessionId, ModuleName = "Tests", EntryPoint = "Test1" }, timeout.Token);
        var closed = await wires.Extension.SendRequest(new RunCloseParams { SessionId = opened.SessionId }, timeout.Token);

        Assert.AreEqual("1", opened.SessionId, "the extension's own id for the session");
        Assert.AreEqual(ExecutionOutcome.RuntimeError, ran.Outcome);
        Assert.AreEqual(11, ran.ErrorNumber);
        Assert.AreEqual("Tests.Test1 in host-7", ran.ErrorMessage, "the run went to the host's session, by the host's id");
        Assert.IsTrue(ran.SessionReset);
        Assert.IsTrue(closed.Closed);
        var heard = wires.HostHeard.ToArray();
        Assert.HasCount(3, heard);
        Assert.AreEqual(Project, ((HostRunSessionOpenParams)heard[0]).ProjectUri);
        Assert.AreEqual("host-7", ((HostRunSessionCloseParams)heard[2]).SessionId);
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AnExtensionThatDeclaresTheService_HasTheHostsValuesOfConstantExpressions()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        await using var wires = await Wires.ConnectAsync(Extension(PlatformService.NameOf<RunProcedures>()), timeout.Token);
        var opened = await wires.Extension.SendRequest(new RunOpenParams { ProjectUri = Project }, timeout.Token);

        var answered = await wires.Extension.SendRequest(
            new RunConstantValuesParams
            {
                SessionId = opened.SessionId,
                ModuleName = "Tests",
                Expressions = new PlatformJsonEnvelope { Json = "[1]" },
                DeclaredType = "Long",
            }, timeout.Token);

        CollectionAssert.AreEqual(
            new[] { new RunConstantValue { Value = new RunValue("Integer", "6") }, new RunConstantValue { ErrorNumber = 6 } }, answered.Values.ToArray());
        Assert.AreEqual(
            new HostRunSessionConstantValuesParams
            {
                SessionId = "host-7",
                ModuleName = "Tests",
                Expressions = new PlatformJsonEnvelope { Json = "[1]" },
                DeclaredType = "Long",
            }, wires.HostHeard.Last(), "the host's session, by the host's id, and the rest as it was asked");
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task AnExtensionThatDoesNotDeclareTheService_IsRefused_AndTheHostHearsNothing()
    {
        using var timeout = new CancellationTokenSource(SafetyCap);
        await using var wires = await Wires.ConnectAsync(Extension(PlatformService.NameOf<WorkspaceModules>()), timeout.Token);

        var open = await Assert.ThrowsAsync<OmniSharp.Extensions.JsonRpc.Server.RequestException>(
            () => wires.Extension.SendRequest(new RunOpenParams { ProjectUri = Project }, timeout.Token));
        var run = await Assert.ThrowsAsync<OmniSharp.Extensions.JsonRpc.Server.RequestException>(
            () => wires.Extension.SendRequest(new RunExecuteParams { SessionId = "1", ModuleName = "Tests", EntryPoint = "Test1" }, timeout.Token));
        var values = await Assert.ThrowsAsync<OmniSharp.Extensions.JsonRpc.Server.RequestException>(
            () => wires.Extension.SendRequest(new RunConstantValuesParams { SessionId = "1", ModuleName = "Tests" }, timeout.Token));

        Assert.AreEqual(-32803, open.ErrorCode, "RequestFailed, whose message is the reason");
        Assert.AreEqual(-32803, run.ErrorCode);
        Assert.AreEqual(-32803, values.ErrorCode);
        StringAssert.Contains(open.Message, PlatformService.NameOf<RunProcedures>());
        Assert.IsEmpty(wires.HostHeard);
    }
}
