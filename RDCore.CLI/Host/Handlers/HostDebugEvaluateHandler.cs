using RDCore.Runtime.Execution;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Platform.Components;
using RDCore.Runtime.Semantics;
using SupportResources = RDCore.Runtime.Support.Resources;

namespace RDCore.CLI.Host.Handlers;

/// <summary>
/// Handles <c>rdcore/host/debug/evaluate</c>: the value of an expression in an activation of the program that waits.
/// </summary>
internal sealed class HostDebugEvaluateHandler(IEnvironmentSessionProvider sessionProvider, IErrorDetailsRecorder errorDetails)
    : HostDebugFrameHandler<HostDebugEvaluateParams, ExpressionNode>(sessionProvider, errorDetails)
{
    protected override (int FrameId, string Json) Of(HostDebugEvaluateParams request) => (request.FrameId, request.Json);

    protected override string NoNode => SupportResources.Host_RequestCarriedNoExpression;

    protected override DebugEvaluateResult Run(ProgramExecution execution, RuntimeExecutionPipeline pipeline, int frameId, ExpressionNode node)
        => execution.Evaluate(pipeline, frameId, node);
}
