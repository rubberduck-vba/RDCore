using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;
using RDCore.SDK.Server;
using System.Text.Json;

namespace RDCore.Tests.LanguageServer;

// the protocols of the extensions' own, as the language server takes them from their manifests: which it relays, the handlers it configures for them, and
// when a client's request reaches the extension.
[TestClass]
public sealed class ExtensionClientRequestRelayTests
{
    private readonly IPlatformOrchestrationService _orchestration = Substitute.For<IPlatformOrchestrationService>();
    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly ISymbolSyncService _symbols = Substitute.For<ISymbolSyncService>();
    private readonly IDocumentLifecycleService _lifecycle = Substitute.For<IDocumentLifecycleService>();

    // the handlers a relay configures, by method.
    private sealed class Handlers : IRDCoreLSPHandlerConfigurationBuilder
    {
        public Dictionary<string, Func<JsonElement?, CancellationToken, Task<JsonElement?>>> Requests { get; } = [];

        public Dictionary<string, Func<JsonElement?, CancellationToken, Task>> Notifications { get; } = [];

        public IRDCoreLSPHandlerConfigurationBuilder WithHandler<THandler>() where THandler : class, IJsonRpcHandler => throw new NotSupportedException();

        public IRDCoreLSPHandlerConfigurationBuilder WithJsonRequest(string method, Func<JsonElement?, CancellationToken, Task<JsonElement?>> handler)
        {
            Requests.Add(method, handler);
            return this;
        }

        public IRDCoreLSPHandlerConfigurationBuilder WithSelfContainedJsonRequest(string method, Func<JsonElement?, CancellationToken, Task<JsonElement?>> handler)
            => throw new NotSupportedException();

        public IRDCoreLSPHandlerConfigurationBuilder WithJsonNotification(string method, Func<JsonElement?, CancellationToken, Task> handler)
        {
            Notifications.Add(method, handler);
            return this;
        }
    }

    private static ExtensionClientRequests Protocol(string prefix, string[]? requests = null, string[]? clientNotifications = null,
        string[]? notifications = null) => new()
    {
        Prefix = prefix,
        Requests = requests ?? [],
        ClientNotifications = clientNotifications ?? [],
        Notifications = notifications ?? [],
    };

    private static IRDCoreClientApp Extension(string title, params ExtensionClientRequests[] protocols)
    {
        var extension = Substitute.For<IRDCoreClientApp>();
        extension.ExtensionInfo.Returns(new ExtensionInfo
        {
            Name = $"{title}.exe",
            Title = title,
            Version = new Version(1, 0),
            Publisher = "",
            PublisherWebUrl = "",
            Description = "",
            FileHash = "",
            Capabilities = [],
            ClientRequests = protocols,
        });
        extension.Channel.Returns(Substitute.For<IRDCorePlatformChannel>());
        return extension;
    }

    private ExtensionClientRequestRelay Relay(params IRDCoreClientApp[] extensions)
    {
        _orchestration.Extensions.Returns(extensions);
        return new(_orchestration, _documents, _symbols, _lifecycle, NullLogger<ExtensionClientRequestRelay>.Instance);
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [TestMethod]
    public void TheRequestsAndClientNotificationsOfAProtocol_AreHandledByTheLanguageServer_AndItsNotificationsByTheExtensionsConnection()
    {
        var tests = Extension("Tests", Protocol("rdcore/test/", ["rdcore/test/discover", "rdcore/test/run"], ["rdcore/test/stop"], ["rdcore/test/result"]));
        var relay = Relay(tests);
        var server = new Handlers();
        var connection = new Handlers();

        relay.Configure(server);
        relay.ConfigureExtension(connection, tests.ExtensionInfo!);

        CollectionAssert.AreEquivalent(new[] { "rdcore/test/discover", "rdcore/test/run" }, server.Requests.Keys);
        CollectionAssert.AreEquivalent(new[] { "rdcore/test/stop" }, server.Notifications.Keys);
        Assert.IsEmpty(connection.Requests);
        CollectionAssert.AreEquivalent(new[] { "rdcore/test/result" }, connection.Notifications.Keys);
    }

    [TestMethod]
    [DataRow("rdcore/test/", "rdcore/test/", DisplayName = "the same prefix")]
    [DataRow("rdcore/test/", "rdcore/test/unit/", DisplayName = "a prefix under the first's")]
    [DataRow("rdcore/test/unit/", "rdcore/test/", DisplayName = "a prefix over the first's")]
    public void AProtocolWhosePrefixOverlapsOneRelayedBeforeIt_IsNotRelayed_AndTheFirstIs(string firsts, string seconds)
    {
        // each prefix is one an extension may take: only the overlap refuses the second.
        Assert.IsNull(ClientRequestPrefixes.RefusalOf(seconds));
        var first = Extension("First", Protocol(firsts, [firsts + "run"]));
        var second = Extension("Second", Protocol(seconds, [seconds + "other"]), Protocol("rdcore/coverage/", ["rdcore/coverage/report"]));
        var server = new Handlers();

        Relay(first, second).Configure(server);

        CollectionAssert.AreEquivalent(new[] { firsts + "run", "rdcore/coverage/report" }, server.Requests.Keys,
            "the second extension's other protocol is relayed");
    }

    [TestMethod]
    [DataRow("rdcore/cli/", "rdcore/cli/execute", DisplayName = "the platform's own prefix")]
    [DataRow("rdcore/test/", "rdcore/cli/execute", DisplayName = "a method that is not under its prefix")]
    [DataRow("test/", "test/run", DisplayName = "a prefix that is not under rdcore/")]
    public void AProtocolAManifestGivesThatIsNotAnExtensionsToTake_IsNotRelayed(string prefix, string method)
    {
        var server = new Handlers();

        Relay(Extension("Tests", Protocol(prefix, [method]))).Configure(server);

        Assert.IsEmpty(server.Requests);
    }

    [TestMethod]
    public async Task AClientsRequest_ReachesTheExtensionOnceTheWorkspaceIsDefined_AsWritten_AndItsAnswerIsTheExtensions()
    {
        var tests = Extension("Tests", Protocol("rdcore/test/", ["rdcore/test/run"]));
        var defined = new TaskCompletionSource();
        _documents.WorkspaceRoot.Returns("C:/Workspace");
        _symbols.WorkspaceDefinedAsync(Arg.Any<CancellationToken>()).Returns(defined.Task);
        tests.Channel.SendRequestAsync("rdcore/test/run", Arg.Any<JsonElement?>(), Arg.Any<CancellationToken>()).Returns(Json("""{"passed":2}"""));
        var channel = tests.Channel;
        var server = new Handlers();
        Relay(tests).Configure(server);

        var answering = server.Requests["rdcore/test/run"](Json("""{"runId":"r1"}"""), CancellationToken.None);
        Assert.IsFalse(answering.IsCompleted);
        await tests.Channel.DidNotReceiveWithAnyArgs().SendRequestAsync(default!, default, default);
        defined.SetResult();
        var answer = await answering;

        Assert.AreEqual("""{"passed":2}""", answer?.GetRawText());
        await tests.Channel.Received(1).SendRequestAsync(
            "rdcore/test/run", Arg.Is<JsonElement?>(sent => sent!.Value.GetRawText() == """{"runId":"r1"}"""), Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            _ = _symbols.WorkspaceDefinedAsync(Arg.Any<CancellationToken>());
            _ = _lifecycle.WhenAllLoadedAsync(Arg.Any<CancellationToken>());
            _ = tests.WaitForReadyAsync(Arg.Any<CancellationToken>());
            _ = channel.SendRequestAsync("rdcore/test/run", Arg.Any<JsonElement?>(), Arg.Any<CancellationToken>());
        });
    }

    // a workspace with one extension that takes rdcore/test/run, and the handler the language server has for it.
    private (IRDCoreClientApp Extension, Func<JsonElement?, CancellationToken, Task<JsonElement?>> Run) RunRequest()
    {
        var tests = Extension("Tests", Protocol("rdcore/test/", ["rdcore/test/run"]));
        _documents.WorkspaceRoot.Returns("C:/Workspace");
        var server = new Handlers();
        Relay(tests).Configure(server);
        return (tests, server.Requests["rdcore/test/run"]);
    }

    [TestMethod]
    public async Task AClientsRequest_ReachesTheExtension_OnceTheEditsBeforeItAreLoaded()
    {
        var loaded = new TaskCompletionSource();
        _lifecycle.WhenAllLoadedAsync(Arg.Any<CancellationToken>()).Returns(loaded.Task);
        var (tests, run) = RunRequest();

        var answering = run(null, CancellationToken.None);

        await tests.Channel.DidNotReceiveWithAnyArgs().SendRequestAsync(default!, default, default);
        loaded.SetResult();
        await answering;
        await tests.Channel.Received(1).SendRequestAsync("rdcore/test/run", Arg.Any<JsonElement?>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task ACancelledRequest_StopsWaitingForTheEdits()
    {
        var never = new TaskCompletionSource();
        _lifecycle.WhenAllLoadedAsync(Arg.Any<CancellationToken>()).Returns(call => never.Task.WaitAsync((CancellationToken)call[0]));
        var (tests, run) = RunRequest();
        using var cancelled = new CancellationTokenSource();

        var answering = run(null, cancelled.Token);
        await cancelled.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => answering);
        await tests.Channel.DidNotReceiveWithAnyArgs().SendRequestAsync(default!, default, default);
    }

    [TestMethod]
    public async Task AReloadThatFailed_RefusesTheRequest_WithItsReason()
    {
        _lifecycle.WhenAllLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("The project file could not be read.")));
        var (tests, run) = RunRequest();

        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => run(null, CancellationToken.None));

        Assert.AreEqual(-32803, refused.Code);
        StringAssert.Contains(refused.Message, "The project file could not be read.");
        await tests.Channel.DidNotReceiveWithAnyArgs().SendRequestAsync(default!, default, default);
    }

    [TestMethod]
    public async Task ARequestWithNoWorkspace_WaitsForNothing()
    {
        var never = new TaskCompletionSource();
        _lifecycle.WhenAllLoadedAsync(Arg.Any<CancellationToken>()).Returns(never.Task);
        var (tests, run) = RunRequest();
        _documents.WorkspaceRoot.Returns(string.Empty);

        var answering = run(null, CancellationToken.None);

        await tests.Channel.Received(1).SendRequestAsync("rdcore/test/run", Arg.Any<JsonElement?>(), Arg.Any<CancellationToken>());
        await answering;
    }

    [TestMethod]
    public async Task AClientsRequest_ToAnExtensionThatHasExited_IsRefusedAsFailed_NamingTheExtension()
    {
        var tests = Extension("Tests", Protocol("rdcore/test/", ["rdcore/test/run"]));
        _documents.WorkspaceRoot.Returns(string.Empty);
        tests.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(new SDK.ServerProtocolSdkException("The connection has exited.")));
        var server = new Handlers();
        Relay(tests).Configure(server);

        var refused = await Assert.ThrowsAsync<RpcErrorException>(() => server.Requests["rdcore/test/run"](null, CancellationToken.None));

        Assert.AreEqual(-32803, refused.Code);
        StringAssert.Contains(refused.Message, "'Tests'");
        await tests.Channel.DidNotReceiveWithAnyArgs().SendRequestAsync(default!, default, default);
    }

    [TestMethod]
    public async Task AClientsRequest_ToAnExtensionThatExitsWhileItAnswers_IsRefusedAsFailed_NamingTheExtension()
    {
        var tests = Extension("Tests", Protocol("rdcore/test/", ["rdcore/test/run"]));
        _documents.WorkspaceRoot.Returns(string.Empty);
        tests.Channel.SendRequestAsync("rdcore/test/run", Arg.Any<JsonElement?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<JsonElement?>(new SDK.ServerProtocolSdkException("The child process exited before it answered.")));
        var server = new Handlers();
        Relay(tests).Configure(server);

        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => server.Requests["rdcore/test/run"](null, CancellationToken.None));

        Assert.AreEqual(-32803, refused.Code);
        StringAssert.Contains(refused.Message, "'Tests'");
    }

    [TestMethod]
    public async Task AClientsRequest_TheClientCancelled_IsCancelled_WhateverTheExtensionMadeOfIt()
    {
        var tests = Extension("Tests", Protocol("rdcore/test/", ["rdcore/test/run"]));
        _documents.WorkspaceRoot.Returns(string.Empty);
        tests.Channel.SendRequestAsync("rdcore/test/run", Arg.Any<JsonElement?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<JsonElement?>(new SDK.ServerProtocolSdkException("The child process exited before it answered.")));
        var server = new Handlers();
        Relay(tests).Configure(server);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => server.Requests["rdcore/test/run"](null, cancelled.Token));
    }

    [TestMethod]
    public void ANotificationOfAProtocolThatIsNotRelayed_DoesNotReachTheClient()
    {
        var first = Extension("First", Protocol("rdcore/test/", notifications: ["rdcore/test/result"]));
        var second = Extension("Second", Protocol("rdcore/test/", notifications: ["rdcore/test/result"]));
        var relay = Relay(first, second);
        var client = Substitute.For<IResponseRouter>();
        relay.Attach(client);
        relay.Configure(new Handlers());
        var firsts = new Handlers();
        var seconds = new Handlers();
        relay.ConfigureExtension(firsts, first.ExtensionInfo!);
        relay.ConfigureExtension(seconds, second.ExtensionInfo!);

        _ = seconds.Notifications["rdcore/test/result"](Json("""{"from":"second"}"""), CancellationToken.None);
        _ = firsts.Notifications["rdcore/test/result"](Json("""{"from":"first"}"""), CancellationToken.None);

        client.Received(1).SendNotification("rdcore/test/result", Arg.Any<Newtonsoft.Json.Linq.JToken>());
        client.Received(1).SendNotification("rdcore/test/result", Arg.Is<Newtonsoft.Json.Linq.JToken>(sent => sent.ToString(Newtonsoft.Json.Formatting.None)
            == """{"from":"first"}"""));
    }
}
