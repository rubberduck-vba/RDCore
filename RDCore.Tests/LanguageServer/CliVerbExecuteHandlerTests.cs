using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.LanguageServer;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Commands;
using RDCore.SDK.Platform.Commands;

namespace RDCore.Tests.LanguageServer;

// rdcore/cli/execute: the language server has the extension whose manifest has the verb run it, once the workspace is defined, and answers with its answer.
[TestClass]
public sealed class CliVerbExecuteHandlerTests
{
    private readonly IPlatformOrchestrationService _orchestration = Substitute.For<IPlatformOrchestrationService>();
    private readonly IWorkspaceDocumentService _documents = Substitute.For<IWorkspaceDocumentService>();
    private readonly ISymbolSyncService _symbols = Substitute.For<ISymbolSyncService>();
    private readonly IDocumentLifecycleService _lifecycle = Substitute.For<IDocumentLifecycleService>();
    private readonly IRDCoreClientApp _tests = Extension("RDCore.UnitTesting.exe", new ExtensionVerb { Name = "test", Aliases = ["t"] });
    private readonly IRDCoreClientApp _other = Extension("Other.exe", new ExtensionVerb { Name = "other" });

    public CliVerbExecuteHandlerTests()
    {
        _orchestration.Extensions.Returns([_other, _tests]);
        _documents.WorkspaceRoot.Returns("C:/Workspace");
        _tests.SendRequestAsync<CliExecuteParams, CliExecuteResult>(Arg.Any<CliExecuteParams>(), Arg.Any<CancellationToken>())
            .Returns(new CliExecuteResult { ExitCode = 1, Outputs = 3 });
    }

    private static IRDCoreClientApp Extension(string name, ExtensionVerb verb)
    {
        var extension = Substitute.For<IRDCoreClientApp>();
        extension.ExtensionInfo.Returns(new ExtensionInfo
        {
            Name = name,
            Title = Path.GetFileNameWithoutExtension(name),
            Version = new Version(1, 0),
            Publisher = "",
            PublisherWebUrl = "",
            Description = "",
            FileHash = "",
            Capabilities = [new PlatformExtensionServerCapability(nameof(CliCommand))],
            Verbs = [verb],
        });
        return extension;
    }

    private CliVerbExecuteHandler Handler() => new(_orchestration, _documents, _symbols, _lifecycle, NullLogger<CliVerbExecuteHandler>.Instance);

    private static readonly CliExecuteParams Verb = new() { RunId = "run", Verb = "t", Arguments = [] };

    [TestMethod]
    public async Task AnExtensionThatExitsWhileItRunsTheVerb_RefusesItAsFailed_NamingTheExtension()
    {
        _tests.SendRequestAsync<CliExecuteParams, CliExecuteResult>(Arg.Any<CliExecuteParams>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<CliExecuteResult>(new SDK.ServerProtocolSdkException("The child process exited before it answered.")));

        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => Handler().Handle(Verb, CancellationToken.None));

        Assert.AreEqual(-32803, refused.Code);
        StringAssert.Contains(refused.Message, "'RDCore.UnitTesting'");
    }

    [TestMethod]
    public async Task AnExtensionThatExitsBeforeItIsReady_RefusesTheVerbAsFailed_NamingTheExtension()
    {
        _tests.WaitForReadyAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(new SDK.ServerProtocolSdkException("The connection has exited.")));

        var refused = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => Handler().Handle(Verb, CancellationToken.None));

        Assert.AreEqual(-32803, refused.Code);
        StringAssert.Contains(refused.Message, "'RDCore.UnitTesting'");
        await _tests.DidNotReceiveWithAnyArgs().SendRequestAsync<CliExecuteParams, CliExecuteResult>(default!, default);
    }

    [TestMethod]
    public async Task AVerbTheClientCancelled_IsCancelled_WhateverTheExtensionMadeOfIt()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _tests.SendRequestAsync<CliExecuteParams, CliExecuteResult>(Arg.Any<CliExecuteParams>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<CliExecuteResult>(new SDK.ServerProtocolSdkException("The child process exited before it answered.")));

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => Handler().Handle(Verb, cancelled.Token));
    }

    [TestMethod]
    public async Task AVerb_RunsInTheExtensionThatHasIt_OnceTheWorkspaceIsDefined()
    {
        var request = new CliExecuteParams { RunId = "run", Verb = "t", Arguments = ["C:/Workspace"] };

        var answer = await Handler().Handle(request, CancellationToken.None);

        Assert.AreEqual(1, answer.ExitCode);
        Assert.AreEqual(3, answer.Outputs);
        Received.InOrder(() =>
        {
            _ = _symbols.WorkspaceDefinedAsync(Arg.Any<CancellationToken>());
            _ = _lifecycle.WhenAllLoadedAsync(Arg.Any<CancellationToken>());
            _ = _tests.SendRequestAsync<CliExecuteParams, CliExecuteResult>(request, Arg.Any<CancellationToken>());
        });
        await _other.DidNotReceiveWithAnyArgs().SendRequestAsync<CliExecuteParams, CliExecuteResult>(default!, default);
    }

    [TestMethod]
    public async Task AVerb_RunsInTheExtension_OnceTheEditsBeforeItAreLoaded()
    {
        var loaded = new TaskCompletionSource();
        _lifecycle.WhenAllLoadedAsync(Arg.Any<CancellationToken>()).Returns(loaded.Task);

        var answering = Handler().Handle(Verb, CancellationToken.None);

        await _tests.DidNotReceiveWithAnyArgs().SendRequestAsync<CliExecuteParams, CliExecuteResult>(default!, default);
        loaded.SetResult();
        Assert.AreEqual(1, (await answering).ExitCode);
        await _tests.Received(1).SendRequestAsync<CliExecuteParams, CliExecuteResult>(Verb, Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task AVerbNoExtensionHas_IsRefused()
    {
        var refused = await Assert.ThrowsAsync<RpcErrorException>(
            () => Handler().Handle(new CliExecuteParams { RunId = "run", Verb = "missing", Arguments = [] }, CancellationToken.None));

        Assert.AreEqual(-32803, refused.Code);
        StringAssert.Contains(refused.Message, "'missing'");
        await _tests.DidNotReceiveWithAnyArgs().SendRequestAsync<CliExecuteParams, CliExecuteResult>(default!, default);
    }
}
