using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.LanguageServer.Workspace.States;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Progress;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A pull of every module while the workspace is being defined in the environment host: no module is asked about, and the pull ends.
/// </summary>
[TestClass]
public sealed class WorkspacePullDuringASyncTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-pull-during-sync-ws");

    [TestMethod]
    [DataRow(0, DisplayName = "the sync began before the pull")]
    [DataRow(1, DisplayName = "the sync began while the first module was asked about")]
    public async Task NoModule_IsAskedAbout_DuringASync(int before)
    {
        var asked = 0;
        var documents = Substitute.For<IWorkspaceDocumentService>();
        documents.WorkspaceRoot.Returns(Root);
        documents.GetAllDocuments().Returns([new WorkspaceDocument("First.bas", Root, ""), new WorkspaceDocument("Second.bas", Root, "")]);
        var diagnostics = Substitute.For<IDocumentDiagnosticsService>();
        diagnostics.GetAsync(Arg.Any<Uri>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>()).Returns(_ =>
        {
            asked++;
            return Task.FromResult(DocumentDiagnosticsResult.Fresh(1, []));
        });
        var symbols = Substitute.For<ISymbolSyncService>();
        symbols.DeclinesPull().Returns(_ => asked >= before);
        var refresh = Substitute.For<IWorkspaceRefresh>();
        var handler = new WorkspaceDiagnosticHandler(documents, new DocumentStateProvider(NullLogger<DocumentStateProvider>.Instance), diagnostics,
            Substitute.For<IDocumentLifecycleService>(), symbols, new WorkProgressReporter(), new IncomingDocumentChanges(), Substitute.For<ILanguageServerFacade>(),
            Substitute.For<ISerializer>(), new OpenDialogs(), refresh);

        var declined = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => handler.Handle(new WorkspaceDiagnosticParams(), CancellationToken.None));

        Assert.AreEqual(before, asked, "modules asked about");
        Assert.AreEqual(ErrorCodes.ServerCancelled, declined.Code);
        Assert.IsFalse(((DiagnosticServerCancellationData)declined.Error!).RetriggerRequest, "the client is asked to pull again after the sync");
        // asked now, the client would pull, be declined, and be asked again for as long as the sync lasts.
        refresh.DidNotReceive().PullsDeclined();
    }
}
