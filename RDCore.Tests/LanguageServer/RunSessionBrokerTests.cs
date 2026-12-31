using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Symbols;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// The run sessions extensions open in the environment host, through the language server: an extension names its sessions by the ids the language server gave
/// it, which address no other extension's session; its runs go to the host behind the shell's program; the host's refusals reach it with their code; and the
/// sessions it left open are closed when it exits.
/// </summary>
[TestClass]
public sealed class RunSessionBrokerTests
{
    private static readonly Uri Project = new("file:///ws/Project.rdproj");

    private readonly IPlatformOrchestrationService _orchestration = Substitute.For<IPlatformOrchestrationService>();
    private readonly IRDCoreClientApp _host = Substitute.For<IRDCoreClientApp>();
    private readonly HostProgramLane _lane = new(capacity: 1);
    private readonly ExtensionInfo _tests = Extension("RDCore.UnitTesting.exe");
    private readonly ExtensionInfo _other = Extension("Other.exe");
    private int _hostSessions;

    public RunSessionBrokerTests()
    {
        _orchestration.RuntimeEnvironment.Returns(_host);
        _host.SendRequestAsync<HostRunSessionOpenParams, HostRunSessionOpenResult>(Arg.Any<HostRunSessionOpenParams>(), Arg.Any<CancellationToken>())
            .Returns(_ => new HostRunSessionOpenResult { SessionId = $"host-{++_hostSessions}" });
        _host.SendRequestAsync<HostRunSessionExecuteParams, HostRunSessionExecuteResult>(Arg.Any<HostRunSessionExecuteParams>(), Arg.Any<CancellationToken>())
            .Returns(call => new HostRunSessionExecuteResult
            {
                Outcome = ExecutionOutcome.Completed,
                ErrorMessage = call.Arg<HostRunSessionExecuteParams>().SessionId,
            });
        _host.SendRequestAsync<HostRunSessionCloseParams, HostRunSessionCloseResult>(Arg.Any<HostRunSessionCloseParams>(), Arg.Any<CancellationToken>())
            .Returns(new HostRunSessionCloseResult { Closed = true });
    }

    private static ExtensionInfo Extension(string name) => new()
    {
        Name = name,
        Title = Path.GetFileNameWithoutExtension(name),
        Version = new Version(1, 0),
        Publisher = "",
        PublisherWebUrl = "",
        Description = "",
        FileHash = "",
        Capabilities = [],
    };

    private readonly ISymbolSyncService _symbols = Substitute.For<ISymbolSyncService>();

    private RunSessionBroker Broker() => new(_orchestration, _lane, _symbols, NullLogger<RunSessionBroker>.Instance);

    private static HostRunSessionExecuteParams Run(string session)
        => new() { SessionId = session, ModuleName = "Tests", EntryPoint = "Test1", Arguments = [] };

    private Task<HostRunSessionExecuteResult> ExecuteAsync(RunSessionBroker broker, ExtensionInfo extension, string session)
        => broker.ExecuteAsync(extension, Run(session), CancellationToken.None);

    private Task HostRanAsync(int times)
        => _host.Received(times).SendRequestAsync<HostRunSessionExecuteParams, HostRunSessionExecuteResult>(
            Arg.Any<HostRunSessionExecuteParams>(), Arg.Any<CancellationToken>());

    // the session is given what the host has of the project when it is opened: the forms that changed since are sent before.
    [TestMethod]
    public async Task TheHostHasTheFormsThatChanged_BeforeASessionIsOpened()
    {
        _ = await Broker().OpenAsync(_other, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);

        Received.InOrder(() =>
        {
            _ = _symbols.SyncDeferredAsync(Arg.Any<CancellationToken>());
            _ = _host.SendRequestAsync<HostRunSessionOpenParams, HostRunSessionOpenResult>(Arg.Any<HostRunSessionOpenParams>(), Arg.Any<CancellationToken>());
        });
    }

    [TestMethod]
    public async Task AnExtensionsSession_IsNamedByItsOwnId_AndRunsInTheHostsSession()
    {
        var broker = Broker();
        _ = await broker.OpenAsync(_other, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);

        var opened = await broker.OpenAsync(_tests, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);
        var ran = await ExecuteAsync(broker, _tests, opened.SessionId);

        Assert.AreEqual("1", opened.SessionId, "the first session the extension opened, whatever the host calls it");
        Assert.AreEqual("host-2", ran.ErrorMessage, "the run went to the host's session, by the host's id");
        Assert.AreEqual(ExecutionOutcome.Completed, ran.Outcome);
    }

    [TestMethod]
    public async Task AnotherExtensionsSessionId_IsRefusedAsUnknown_AndNeverReachesTheHost()
    {
        var broker = Broker();
        var opened = await broker.OpenAsync(_tests, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);

        var refused = await Assert.ThrowsAsync<RpcErrorException>(() => ExecuteAsync(broker, _other, opened.SessionId));

        Assert.AreEqual(RDCoreComponentErrors.UnknownSession, refused.Code);
        await HostRanAsync(0);
    }

    // the values of constant expressions are asked as a run is: of the extension's own session, and behind the shell's program.
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ConstantValues_WaitForTheShellsProgram_AndAreAskedOfTheHostsSession()
    {
        var broker = Broker();
        var answer = new HostRunSessionConstantValuesResult { Values = [new RunConstantValue { ErrorNumber = 6 }] };
        var asked = new HostRunSessionConstantValuesParams { ModuleName = "Tests", DeclaredType = "Long" };
        _host.SendRequestAsync<HostRunSessionConstantValuesParams, HostRunSessionConstantValuesResult>(
            asked with { SessionId = "host-1" }, Arg.Any<CancellationToken>()).Returns(answer);
        var opened = await broker.OpenAsync(_tests, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);
        var shell = _lane.ShellRun();

        var values = broker.ConstantValuesAsync(_tests, asked with { SessionId = opened.SessionId }, CancellationToken.None);
        Assert.IsFalse(values.IsCompleted, "the shell's program runs");
        shell.Dispose();

        Assert.AreSame(answer, await values);
    }

    [TestMethod]
    public async Task AClosedSession_IsUnknown_AndClosingItAgainClosesNothing()
    {
        var broker = Broker();
        var opened = await broker.OpenAsync(_tests, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);

        var closed = await broker.CloseAsync(_tests, new HostRunSessionCloseParams { SessionId = opened.SessionId }, CancellationToken.None);
        var again = await broker.CloseAsync(_tests, new HostRunSessionCloseParams { SessionId = opened.SessionId }, CancellationToken.None);
        var refused = await Assert.ThrowsAsync<RpcErrorException>(() => ExecuteAsync(broker, _tests, opened.SessionId));

        Assert.IsTrue(closed.Closed);
        Assert.IsFalse(again.Closed);
        Assert.AreEqual(RDCoreComponentErrors.UnknownSession, refused.Code);
        await _host.Received(1).SendRequestAsync<HostRunSessionCloseParams, HostRunSessionCloseResult>(
            Arg.Is<HostRunSessionCloseParams>(close => close.SessionId == "host-1"), Arg.Any<CancellationToken>());
        await HostRanAsync(0);
    }

    [TestMethod]
    public async Task AnExtensionThatExits_HasEveryHostSessionItLeftOpenClosed_AndNoOtherExtensions()
    {
        var broker = Broker();
        var first = await broker.OpenAsync(_tests, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);
        _ = await broker.OpenAsync(_tests, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);
        _ = await broker.OpenAsync(_other, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);

        await broker.ExtensionExitedAsync(_tests, CancellationToken.None);
        var refused = await Assert.ThrowsAsync<RpcErrorException>(() => ExecuteAsync(broker, _tests, first.SessionId));

        var closed = _host.ReceivedCalls()
            .Where(call => call.GetArguments() is [HostRunSessionCloseParams, _])
            .Select(call => ((HostRunSessionCloseParams)call.GetArguments()[0]!).SessionId)
            .Order().ToList();
        CollectionAssert.AreEqual(new[] { "host-1", "host-2" }, closed);
        Assert.AreEqual(RDCoreComponentErrors.UnknownSession, refused.Code);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ARun_WaitsForTheShellsProgram_AndGoesToTheHostWhenItEnds()
    {
        var broker = Broker();
        var opened = await broker.OpenAsync(_tests, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);
        var shell = _lane.ShellRun();

        var run = ExecuteAsync(broker, _tests, opened.SessionId);
        Assert.IsFalse(run.IsCompleted, "the shell's program runs");
        await HostRanAsync(0);

        shell.Dispose();
        Assert.AreEqual(ExecutionOutcome.Completed, (await run).Outcome);
        await HostRanAsync(1);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ARunPastTheLanesCapacity_IsRefusedAsHostBusy()
    {
        var broker = Broker();
        var opened = await broker.OpenAsync(_tests, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);
        using var shell = _lane.ShellRun();
        _ = ExecuteAsync(broker, _tests, opened.SessionId);

        var refused = await Assert.ThrowsAsync<RpcErrorException>(() => ExecuteAsync(broker, _tests, opened.SessionId));

        Assert.AreEqual(RDCoreComponentErrors.HostBusy, refused.Code);
        await HostRanAsync(0);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ARunWaiting_WhenItsExtensionExits_IsRefusedAsUnknown_AndNeverReachesTheHost()
    {
        var broker = Broker();
        var opened = await broker.OpenAsync(_tests, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);
        var shell = _lane.ShellRun();
        var run = ExecuteAsync(broker, _tests, opened.SessionId);

        await broker.ExtensionExitedAsync(_tests, CancellationToken.None);
        var refused = await Assert.ThrowsAsync<RpcErrorException>(() => run);
        shell.Dispose();

        Assert.AreEqual(RDCoreComponentErrors.UnknownSession, refused.Code);
        await HostRanAsync(0);
    }

    [TestMethod]
    [DataRow(RDCoreComponentErrors.HostBusy, true, DisplayName = "busy: the session stays")]
    [DataRow(RDCoreComponentErrors.UnknownSession, false, DisplayName = "unknown: the session is gone")]
    public async Task TheHostsRefusal_ReachesTheExtensionWithItsCode(int code, bool sessionStays)
    {
        var broker = Broker();
        var opened = await broker.OpenAsync(_tests, new HostRunSessionOpenParams { ProjectUri = Project }, CancellationToken.None);
        _host.SendRequestAsync<HostRunSessionExecuteParams, HostRunSessionExecuteResult>(Arg.Any<HostRunSessionExecuteParams>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<HostRunSessionExecuteResult>(new JsonRpcException(code, requestId: null!, "refused by the host", data: null!)));

        var refused = await Assert.ThrowsAsync<RpcErrorException>(() => ExecuteAsync(broker, _tests, opened.SessionId));
        var again = await Assert.ThrowsAsync<RpcErrorException>(() => ExecuteAsync(broker, _tests, opened.SessionId));

        Assert.AreEqual(code, refused.Code);
        StringAssert.Contains(refused.Message, "refused by the host");
        await HostRanAsync(sessionStays ? 2 : 1);
        Assert.AreEqual(sessionStays ? code : RDCoreComponentErrors.UnknownSession, again.Code);
    }
}
