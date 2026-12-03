using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Services;

namespace RDCore.LanguageServer.Runtime;

/// <summary>
/// Handles <c>rdcore/session/debug/resume</c>: relays a client's request to go on with the program it ran under a debugger to the component that owns the runtime
/// session, and answers what that answers - where the program waits next, or how it ended.
/// </summary>
/// <remarks>
/// The program is checked against the edits made while it waited, which the host has once the workspace is loaded as the documents are now: the request is
/// relayed then (<see cref="IDocumentLifecycleService.WhenAllLoadedAsync"/>), lest a module the edit changed be checked against what the others were. Once it is
/// answered - the program went on, is over, or was refused - what it does not have of the edits is asked again.
/// </remarks>
internal sealed class SessionDebugResumeHandler(
    IProgramDebugService debugging, IPlatformClientCapabilitiesService clientCapabilities, IEditStatusMonitor editStatus, IDocumentLifecycleService lifecycle)
    : RDCoreRequestHandler<SessionDebugResumeRequest, ExecuteResult>
{
    protected override async Task<ExecuteResult> HandleAsync(SessionDebugResumeRequest request, CancellationToken token)
    {
        SessionDebugRelay.RequireCapability(clientCapabilities);
        await lifecycle.WhenAllLoadedAsync(token);
        var result = await debugging.ResumeAsync(request.Step, token);
        await editStatus.CheckAsync(token);
        return result;
    }
}

/// <summary>
/// Handles <c>rdcore/session/debug/pause</c>: relays a client's request to stop the program that is running.
/// </summary>
internal sealed class SessionDebugPauseHandler(IProgramDebugService debugging, IPlatformClientCapabilitiesService clientCapabilities)
    : RDCoreRequestHandler<SessionDebugPauseRequest, DebugAck>
{
    protected override Task<DebugAck> HandleAsync(SessionDebugPauseRequest request, CancellationToken token)
    {
        SessionDebugRelay.RequireCapability(clientCapabilities);
        return debugging.PauseAsync(token);
    }
}

/// <summary>
/// Handles <c>rdcore/session/debug/goto</c>: relays a client's request to move the point the program that waits goes on from.
/// </summary>
/// <remarks>
/// A point moved to applies the edits made while the program waited, as going on does: the request is relayed once the workspace is loaded as the documents are
/// now, and what the program does not have of the edits is asked again once it is answered.
/// </remarks>
internal sealed class SessionDebugGotoHandler(
    IProgramDebugService debugging, IPlatformClientCapabilitiesService clientCapabilities, IEditStatusMonitor editStatus, IDocumentLifecycleService lifecycle)
    : RDCoreRequestHandler<SessionDebugGotoRequest, DebugGotoResult>
{
    protected override async Task<DebugGotoResult> HandleAsync(SessionDebugGotoRequest request, CancellationToken token)
    {
        SessionDebugRelay.RequireCapability(clientCapabilities);
        await lifecycle.WhenAllLoadedAsync(token);
        var result = await debugging.GotoAsync(request.Line, request.Label, token);
        await editStatus.CheckAsync(token);
        return result;
    }
}

/// <summary>
/// Handles <c>rdcore/session/debug/editStatus</c>: relays a client's question of which edits made while the program waits are not applied to it.
/// </summary>
/// <remarks>
/// The edits are those of the workspace loaded as the documents are now, which the question waits for; what the host answers is what the diagnostics of the
/// edited modules are of, too (<see cref="IEditStatusMonitor"/>).
/// </remarks>
internal sealed class SessionDebugEditStatusHandler(IPlatformClientCapabilitiesService clientCapabilities, IEditStatusMonitor editStatus, IDocumentLifecycleService lifecycle)
    : RDCoreRequestHandler<SessionDebugEditStatusRequest, DebugEditStatusResult>
{
    protected override async Task<DebugEditStatusResult> HandleAsync(SessionDebugEditStatusRequest request, CancellationToken token)
    {
        SessionDebugRelay.RequireCapability(clientCapabilities);
        await lifecycle.WhenAllLoadedAsync(token);
        await editStatus.CheckAsync(token);
        return editStatus.Current;
    }
}

/// <summary>
/// Handles <c>rdcore/session/debug/terminate</c>: relays a client's request to end the program that is running or waits.
/// </summary>
/// <remarks>
/// A program that is over has no edits it does not have: what is said of them is cleared once it is answered. A program that is still stopping
/// (<see cref="DebugAck.Stopping"/>) is not asked of yet: the host answers that question after the request that runs the program, which is done when the
/// program is, and the request that relays it would wait as long. Its edits are told when the program ends, as the end of any run tells them.
/// </remarks>
internal sealed class SessionDebugTerminateHandler(IProgramDebugService debugging, IPlatformClientCapabilitiesService clientCapabilities, IEditStatusMonitor editStatus)
    : RDCoreRequestHandler<SessionDebugTerminateRequest, DebugAck>
{
    protected override async Task<DebugAck> HandleAsync(SessionDebugTerminateRequest request, CancellationToken token)
    {
        SessionDebugRelay.RequireCapability(clientCapabilities);
        var result = await debugging.TerminateAsync(request.Wipe, token);
        if (!result.Stopping)
        {
            await editStatus.CheckAsync(token);
        }

        return result;
    }
}

/// <summary>
/// Handles <c>rdcore/session/debug/breakpoints</c>: relays the lines of a module a client wants the program to wait at.
/// </summary>
internal sealed class SessionDebugBreakpointsHandler(IProgramDebugService debugging, IPlatformClientCapabilitiesService clientCapabilities)
    : RDCoreRequestHandler<SessionDebugBreakpointsRequest, DebugBreakpointsResult>
{
    protected override Task<DebugBreakpointsResult> HandleAsync(SessionDebugBreakpointsRequest request, CancellationToken token)
    {
        SessionDebugRelay.RequireCapability(clientCapabilities);
        return debugging.SetBreakpointsAsync(request.ModuleName, document: null, request.Breakpoints, token);
    }
}

/// <summary>
/// Handles <c>rdcore/session/debug/errorBreak</c>: relays which run-time errors a client wants the program it runs under a debugger to wait at.
/// </summary>
internal sealed class SessionDebugErrorBreakHandler(IProgramDebugService debugging, IPlatformClientCapabilitiesService clientCapabilities)
    : RDCoreRequestHandler<SessionDebugErrorBreakRequest, DebugAck>
{
    protected override async Task<DebugAck> HandleAsync(SessionDebugErrorBreakRequest request, CancellationToken token)
    {
        SessionDebugRelay.RequireCapability(clientCapabilities);
        await debugging.SetErrorBreakAsync(request.Mode, token);
        return new DebugAck();
    }
}

/// <summary>
/// What the debugging relays share: the capability they are gated on.
/// </summary>
internal static class SessionDebugRelay
{
    /// <summary>JSON-RPC 2.0 "Invalid Request".</summary>
    private const int InvalidRequestCode = -32600;

    /// <summary>
    /// Refuses the request unless the client advertised that it debugs programs.
    /// </summary>
    /// <param name="clientCapabilities">What the connected client asked this server for.</param>
    /// <exception cref="RpcErrorException">The client never advertised the capability.</exception>
    public static void RequireCapability(IPlatformClientCapabilitiesService clientCapabilities)
    {
        if (!clientCapabilities.Expects(capabilities => capabilities.ProgramDebugging))
        {
            throw new RpcErrorException(InvalidRequestCode, error: null!,
                $"The client did not advertise the '{nameof(ProgramDebugging)}' platform capability.");
        }
    }
}

/// <summary>
/// Handles <c>rdcore/session/debug/stack</c>: relays a client's request for the activations of the program that waits.
/// </summary>
internal sealed class SessionDebugStackHandler(IProgramDebugService debugging, IPlatformClientCapabilitiesService clientCapabilities)
    : RDCoreRequestHandler<SessionDebugStackRequest, DebugStackResult>
{
    protected override Task<DebugStackResult> HandleAsync(SessionDebugStackRequest request, CancellationToken token)
    {
        SessionDebugRelay.RequireCapability(clientCapabilities);
        return debugging.StackAsync(token);
    }
}

/// <summary>
/// Handles <c>rdcore/session/debug/variables</c>: relays a client's request for the variables of an activation of the program that waits.
/// </summary>
internal sealed class SessionDebugVariablesHandler(IProgramDebugService debugging, IPlatformClientCapabilitiesService clientCapabilities)
    : RDCoreRequestHandler<SessionDebugVariablesRequest, DebugVariablesResult>
{
    protected override Task<DebugVariablesResult> HandleAsync(SessionDebugVariablesRequest request, CancellationToken token)
    {
        SessionDebugRelay.RequireCapability(clientCapabilities);
        return debugging.VariablesAsync(request.FrameId, request.Scope, request.Reference, token);
    }
}

/// <summary>
/// Handles <c>rdcore/session/debug/evaluate</c>: has the component that owns the runtime session evaluate the expression a client wrote in an activation of the program
/// that waits.
/// </summary>
internal sealed class SessionDebugEvaluateHandler(IProgramDebugService debugging, IPlatformClientCapabilitiesService clientCapabilities)
    : RDCoreRequestHandler<SessionDebugEvaluateRequest, DebugEvaluateResult>
{
    protected override Task<DebugEvaluateResult> HandleAsync(SessionDebugEvaluateRequest request, CancellationToken token)
    {
        SessionDebugRelay.RequireCapability(clientCapabilities);
        return debugging.EvaluateAsync(request.FrameId, request.Expression, token);
    }
}

/// <summary>
/// Handles <c>rdcore/session/debug/execute</c>: has the component that owns the runtime session run the statement a client wrote in an activation of the program that
/// waits.
/// </summary>
/// <remarks>A statement typed at the stop may end the program (<c>End</c>): what it does not have of the edits is asked again once it is answered.</remarks>
internal sealed class SessionDebugExecuteHandler(IProgramDebugService debugging, IPlatformClientCapabilitiesService clientCapabilities, IEditStatusMonitor editStatus)
    : RDCoreRequestHandler<SessionDebugExecuteRequest, DebugEvaluateResult>
{
    protected override async Task<DebugEvaluateResult> HandleAsync(SessionDebugExecuteRequest request, CancellationToken token)
    {
        SessionDebugRelay.RequireCapability(clientCapabilities);
        var result = await debugging.ExecuteAsync(request.FrameId, request.Statement, token);

        // the host has answered: a request cancelled now is not one whose answer is lost.
        await editStatus.CheckAsync(CancellationToken.None);
        return result;
    }
}
