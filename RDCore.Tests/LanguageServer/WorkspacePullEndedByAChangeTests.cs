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
/// A pull of every module that a change to a document ends.
/// </summary>
[TestClass]
public sealed class WorkspacePullEndedByAChangeTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-pull-ended-by-a-change-ws");

    [TestMethod]
    public async Task APull_AChangeEnds_AsksTheClientToPullAgain()
    {
        var module = new WorkspaceDocument("First.bas", Root, "");
        var documents = Substitute.For<IWorkspaceDocumentService>();
        documents.WorkspaceRoot.Returns(Root);
        documents.GetAllDocuments().Returns([module]);
        var incoming = new IncomingDocumentChanges();
        var diagnostics = Substitute.For<IDocumentDiagnosticsService>();
        diagnostics.GetAsync(Arg.Any<Uri>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>()).Returns(call =>
        {
            // the change arrives while the module is being analyzed.
            incoming.Arrived(module.Id.Uri.ToUri());
            call.Arg<CancellationToken>().ThrowIfCancellationRequested();
            return Task.FromResult(DocumentDiagnosticsResult.Fresh(1, []));
        });
        var refresh = Substitute.For<IWorkspaceRefresh>();
        var handler = new WorkspaceDiagnosticHandler(documents, new DocumentStateProvider(NullLogger<DocumentStateProvider>.Instance), diagnostics,
            Substitute.For<IDocumentLifecycleService>(), Substitute.For<ISymbolSyncService>(), new WorkProgressReporter(), incoming, Substitute.For<ILanguageServerFacade>(),
            Substitute.For<ISerializer>(), new OpenDialogs(), refresh);

        var ended = await Assert.ThrowsExactlyAsync<RpcErrorException>(() => handler.Handle(new WorkspaceDiagnosticParams(), CancellationToken.None));

        Assert.IsTrue(((DiagnosticServerCancellationData)ended.Error!).RetriggerRequest);
        refresh.Received(1).PullsDeclined();
    }
}
