using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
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
using RDCore.SDK.Server.Serialization;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A pull of every module says which have not changed in one message, and is sent the findings of each of the others as they are made.
/// </summary>
[TestClass]
public sealed class WorkspacePullAtRestTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rdcore-pull-at-rest-ws");

    [TestMethod]
    [DataRow("", "A.bas unchanged, B.bas unchanged, C.bas unchanged", DisplayName = "nothing changed")]
    [DataRow("B.bas", "B.bas full; A.bas unchanged, C.bas unchanged", DisplayName = "one module changed")]
    [DataRow("A.bas B.bas C.bas", "A.bas full; B.bas full; C.bas full", DisplayName = "every module changed")]
    public async Task TheModulesThatHaveNotChanged_AreOneMessage(string changed, string expected)
    {
        var documents = Substitute.For<IWorkspaceDocumentService>();
        documents.WorkspaceRoot.Returns(Root);
        documents.GetAllDocuments().Returns([.. new[] { "A.bas", "B.bas", "C.bas" }.Select(name => new WorkspaceDocument(name, Root, ""))]);
        var diagnostics = Substitute.For<IDocumentDiagnosticsService>();
        diagnostics.GetAsync(Arg.Any<Uri>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<IProgress<WorkProgressStep>?>()).Returns(call
            => DocumentDiagnosticsResult.Fresh(1, []) with { Unchanged = !changed.Split(' ').Contains(Path.GetFileName(call.Arg<Uri>().LocalPath)) });
        var server = Substitute.For<ILanguageServerFacade>();
        var handler = new WorkspaceDiagnosticHandler(documents, new DocumentStateProvider(NullLogger<DocumentStateProvider>.Instance), diagnostics,
            Substitute.For<IDocumentLifecycleService>(), Substitute.For<ISymbolSyncService>(), new WorkProgressReporter(), new IncomingDocumentChanges(), server,
            new PullDiagnosticsLspSerializer(), new OpenDialogs(), Substitute.For<IWorkspaceRefresh>());

        var answer = await handler.Handle(new WorkspaceDiagnosticParams { PartialResultToken = "token" }, CancellationToken.None);

        var messages = server.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<ProgressParams>()
            .Select(message => string.Join(", ", message.Value["items"]!.Select(item => $"{Path.GetFileName(new Uri((string)item["uri"]!).LocalPath)} {item["kind"]}")));
        Assert.AreEqual(expected, string.Join("; ", messages));
        Assert.IsEmpty(answer.Items);
    }
}
