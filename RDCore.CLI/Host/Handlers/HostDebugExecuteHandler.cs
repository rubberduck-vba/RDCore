using RDCore.Runtime.Execution;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Platform.Components;
using RDCore.Runtime.Semantics;

namespace RDCore.CLI.Host.Handlers;

/// <summary>
/// Handles <c>rdcore/host/debug/execute</c>: runs a statement in an activation of the program that waits.
/// </summary>
internal sealed class HostDebugExecuteHandler(IEnvironmentSessionProvider sessionProvider, IErrorDetailsRecorder errorDetails)
    : HostDebugFrameHandler<HostDebugExecuteParams, SyntaxNode>(sessionProvider, errorDetails)
{
    protected override (int FrameId, string Json) Of(HostDebugExecuteParams request) => (request.FrameId, request.Json);

    protected override string NoNode => Resources.Host_RequestCarriedNoStatement;

    protected override DebugEvaluateResult Run(ProgramExecution execution, RuntimeExecutionPipeline pipeline, int frameId, SyntaxNode node)
        => execution.Execute(pipeline, frameId, node);
}
