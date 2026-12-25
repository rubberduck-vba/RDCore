using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Platform.Components;

namespace RDCore.CLI.Host.Handlers;

/// <summary>
/// Handles <c>rdcore/host/debug/terminate</c>: ends the program that is running or waits.
/// </summary>
/// <remarks>
/// A program that runs is ended at its next instruction, and one that waits where it waits; either is over once the handlers of its events are. A call outside
/// it that waits on the run's cancellation (a library's, a dialog) is cancelled, and ends at once, as does the <c>Show</c> of a modal form, which is hidden;
/// one of a <c>Declare</c>d procedure or to an automation object, made in the external host, ends after
/// <see cref="RDCore.External.Client.ExternalHost.StopGrace"/>. A program or a handler in a call that nothing ends, such as a <c>Declare</c> of a trusted
/// library in this process, goes on to its end when the call returns: the request is answered once the program is over, or after <see cref="StopWait"/>
/// with the end asked of it, which stands, and says the program is still stopping (<see cref="DebugAck.Stopping"/>). The request is handled as it arrives
/// (<see cref="SDK.Server.HandledOnArrivalAttribute"/>), so nothing here keeps the thread it is handled on, and nothing else bounds it.
/// </remarks>
internal sealed class HostDebugTerminateHandler(IEnvironmentSessionProvider sessionProvider) : RDCoreRequestHandler<HostDebugTerminateParams, DebugAck>
{
    /// <summary>
    /// How long the request waits for the program to be over.
    /// </summary>
    internal static readonly TimeSpan StopWait = ProgramExecution.StopWait;

    protected override async Task<DebugAck> HandleAsync(HostDebugTerminateParams request, CancellationToken token)
    {
        if (!sessionProvider.IsComposed)
        {
            return new DebugAck();
        }

        using var bound = CancellationTokenSource.CreateLinkedTokenSource(token);
        bound.CancelAfter(StopWait);
        return await sessionProvider.Execution.TerminateAsync(request.Wipe, bound.Token);
    }
}
