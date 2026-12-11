namespace RDCore.LanguageServer;

// the workspace and the language the children's initialize names, settled: by the language server's own initialize, or by the debug workspace's load. Its
// children are started before, and each waits for it before it is initialized (RDCoreClientApp.BeforeInitializeAsync).
internal sealed class WorkspaceSettled
{
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WaitAsync(CancellationToken token) => _settled.Task.WaitAsync(token);

    public void Settle() => _settled.TrySetResult();

    // a child is not initialized with values that were never settled: its connection fails, with what failed.
    public void Fail(Exception exception) => _settled.TrySetException(exception);

    // the owner stops: nothing is settled, and no child waits for it any longer.
    public void Cancel() => _settled.TrySetCanceled();
}
