using System.IO.Pipes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.CLI.Host.Handlers;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Client;
using RDCore.SDK.Client.Connection;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Server.Services.States;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A run session's arguments and output cross the platform's connection as they are written: the host is served by an <see cref="RDCoreServerApp"/> and asked by
/// a <see cref="ChildConnection"/>, over a named pipe, as the language server asks the environment host.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class RunValuesOverTheWireTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private static readonly (string Name, string Source)[] Modules =
    [
        ("Tests", StandardModule("Tests",
        [
            "Public Sub ShowDate(ByVal d As Date)",
            "    Debug.Print d",
            "End Sub",
            "Public Sub ShowText(ByVal s As String)",
            "    Debug.Print s",
            "End Sub",
        ])),
    ];

    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task ARunsDateAndItsDateLikeText_ArriveAsWritten(VBExecutionEngine engine)
        => await ModuleWorkspace.WithRunSessionsAsync(Modules, StandardModule("Program", "Public Sub Main()", "End Sub"), async (_, runs) =>
        {
            using var timeout = new CancellationTokenSource(Patience);
            using var host = new InProcessHost(runs);
            using var connection = host.Connect();
            await connection.ConnectAsync(new ChildConnectionRequest
            {
                ServerExecutablePath = "rdc.exe",
                PipeName = $"rdcore-run-values-test-{Guid.NewGuid():N}",
                ExpectedComponent = CoreServerComponent.EnvironmentHost,
                ConfigureClient = _ => { },
                OnPeerExited = () => { },
                MaxRestartAttempts = 0,
            }, timeout.Token);
            var session = await connection.SendRequestAsync<HostRunSessionOpenParams, HostRunSessionOpenResult>(
                new HostRunSessionOpenParams { ProjectUri = ProjectUri }, timeout.Token);

            async Task<string> Ran(string procedure, RunValue argument)
            {
                var ran = await connection.SendRequestAsync<HostRunSessionExecuteParams, HostRunSessionExecuteResult>(
                    new HostRunSessionExecuteParams
                    {
                        SessionId = session.SessionId,
                        ModuleName = "Tests",
                        EntryPoint = procedure,
                        Arguments = [argument],
                    }, timeout.Token);
                var ended = ran.Outcome is ExecutionOutcome.Completed ? "" : $" {ran.ErrorNumber}";
                return $"{ran.Outcome}{ended}: {string.Join("|", ran.Output ?? [])}";
            }

            // a constant expression's tree crosses in its request, and a date or a text like one comes back in the answer as it is written.
            var at = new SourceLocation(new Uri("file:///ws/Tests.bas"), new SourceRange(1, 0, 1, 1));
            var constants = await connection.SendRequestAsync<HostRunSessionConstantValuesParams, HostRunSessionConstantValuesResult>(
                new HostRunSessionConstantValuesParams
                {
                    SessionId = session.SessionId,
                    ModuleName = "Tests",
                    Expressions = PlatformJsonEnvelope.Of<IReadOnlyList<ExpressionNode>>(
                    [
                        new LiteralExpressionNode(new SyntaxNodeId("file:///ws/Tests.bas", [1]), at, new VBDateValue(new DateTime(2026, 1, 31).ToOADate())),
                        new LiteralExpressionNode(new SyntaxNodeId("file:///ws/Tests.bas", [2]), at, new VBStringValue("2026-01-31T00:00:00")),
                    ]),
                }, timeout.Token);

            var date = await Ran("ShowDate", new RunValue("Date", "2026-01-31T00:00:00"));
            var text = await Ran("ShowText", new RunValue("String", "2026-01-31T00:00:00"));

            Assert.AreEqual(
                ("Completed: 1/31/2026", "Completed: 2026-01-31T00:00:00"),
                (date, text));
            CollectionAssert.AreEqual(
                new[] { new RunValue("Date", "2026-01-31T00:00:00"), new RunValue("String", "2026-01-31T00:00:00") },
                constants.Values.Select(constant => constant.Value).ToArray());
            await connection.ShutdownAsync();
        }, engine: engine);

    // the environment host the connection starts: the platform's server app with the host's run session handlers, in this process.
    private sealed class InProcessHost(RunSessions runs) : IRDCoreServerProcess, IDisposable
    {
        private readonly ServerStateProvider _state = new(Options.Create(new SdkServerOptions()));
        private ServiceProvider? _external;
        private NamedPipeServerStream? _pipe;
        private HostApp? _app;
        private Task _running = Task.CompletedTask;

        public int ProcessId => Environment.ProcessId;

        public bool HasExited => _running.IsCompleted;

        public int ExitCode => 0;

        public ChildConnection Connect()
            => new(this, new RDCorePlatformDefaultTransportLayer(Options.Create(new SdkAppOptions())), NullLogger<ChildConnection>.Instance);

        public Task StartAsync(string relativePath, string pipeName, CancellationTokenSource tokenSource, string? mode = null)
        {
            _external = new ServiceCollection().AddLogging().AddSingleton<IServerStateProvider>(_state).BuildServiceProvider();
            _pipe = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            var transport = Substitute.For<ILanguageServerProtocolTransportLayer>();
            transport.ConfigureServer().Returns(_pipe);
            _app = new HostApp(runs, _state, transport);
            _running = _app.RunAsync(_external, []);
            return Task.CompletedTask;
        }

        public Task WaitForExitAsync() => _running;

        // the connection disposes the host before the test does, so the second time the source is gone.
        public void Shutdown()
        {
            if (!HasExited)
            {
                _state.ProcessTokenSource.Cancel();
            }
        }

        public void Dispose()
        {
            Shutdown();
            _app?.Dispose();
            _pipe?.Dispose();
            _external?.Dispose();
            _state.Dispose();
        }
    }

    private sealed class HostApp(RunSessions runs, IServerStateProvider state, ILanguageServerProtocolTransportLayer transport)
        : RDCoreServerApp(Options.Create(new SdkAppOptions()), state,
            new HealthCheckService<HostApp>(NullLogger<HealthCheckService<HostApp>>.Instance, state, Options.Create(new SdkServerOptions())),
            transport, NullLogger<HostApp>.Instance)
    {
        public override CoreServerComponent PlatformComponent => CoreServerComponent.EnvironmentHost;

        protected override void ConfigureHandlers(IRDCoreLSPHandlerConfigurationBuilder builder)
            => builder
                .WithHandler<HostRunSessionOpenHandler>()
                .WithHandler<HostRunSessionExecuteHandler>()
                .WithHandler<HostRunSessionConstantValuesHandler>();

        protected override void ConfigureServices(IServiceCollection services) => services.AddSingleton(runs);

        protected override void RegisterServerCapabilities(ILanguageServer server, ClientCapabilities clientCapabilities) { }
    }
}
