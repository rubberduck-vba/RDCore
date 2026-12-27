using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.StdLib;

namespace RDCore.Tests.Cli;

/// <summary>
/// The client's dialogs: each waits until the test answers it, as a person at the shell would.
/// </summary>
internal sealed class WaitingClient : IHostInteractionChannel
{
    private readonly TaskCompletionSource<MessageBoxResult> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource<HostMessageBoxParams> Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // what the message box was asked with: the run's cancellation, which closes it unanswered.
    public CancellationToken AskedWith { get; private set; }

    public void Answer(VBMsgBoxResult result) => _answer.TrySetResult(new MessageBoxResult { Handled = true, Result = (int)result });

    public Task<MessageBoxResult> MessageBoxAsync(HostMessageBoxParams request, CancellationToken token)
    {
        AskedWith = token;
        Asked.TrySetResult(request);
        return _answer.Task.WaitAsync(token);
    }

    public Task<InputBoxResult> InputBoxAsync(HostInputBoxParams request, CancellationToken token)
        => Task.FromResult(new InputBoxResult { Handled = true, Value = "typed" });
}
