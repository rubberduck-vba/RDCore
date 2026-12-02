using NSubstitute;
using RDCore.LanguageServer.Assistant;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;

namespace RDCore.Tests.LanguageServer;

/// <summary>
/// A tool answers from the workspace as its files read: one called after a tool changed a file (<c>rdc mcp</c> says so with
/// <c>workspace/didChangeWatchedFiles</c>) waits for the change to be defined in the environment host, whose model of a module is what the module declared
/// before the change until then.
/// </summary>
[TestClass]
public sealed class AssistantDocumentsTests
{
    // a cap on a hang, not a budget: the wait is on the task itself.
    private static readonly TimeSpan SafetyCap = TimeSpan.FromMinutes(5);

    [TestMethod]
    public async Task TheWorkspace_IsLoaded_OnceAChangeOfItsFilesIsDefinedInTheHost()
    {
        var defined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reload = Substitute.For<IWorkspaceReloadService>();
        reload.WhenIdleAsync(Arg.Any<CancellationToken>()).Returns(defined.Task);
        var symbols = Substitute.For<ISymbolSyncService>();
        symbols.WorkspaceDefinedAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var documents = new AssistantDocuments(Substitute.For<IWorkspaceDocumentService>(), symbols, reload);

        var loaded = documents.LoadedAsync(CancellationToken.None);
        Assert.IsFalse(loaded.IsCompleted, "the change is not defined in the host yet");

        defined.SetResult();
        await loaded.WaitAsync(SafetyCap);
        _ = reload.Received(1).WhenIdleAsync(Arg.Any<CancellationToken>());
    }
}
