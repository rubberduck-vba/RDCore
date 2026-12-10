using MediatR;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Platform.Components;
using RDCore.Runtime.Semantics;
using SupportResources = RDCore.Runtime.Support.Resources;

namespace RDCore.CLI.Host.Handlers;

/// <summary>
/// Handles a request that runs a node in an activation of the program that waits: what <c>rdcore/host/debug/evaluate</c> and
/// <c>rdcore/host/debug/execute</c> both refuse, and how both run what they carry.
/// </summary>
/// <typeparam name="TRequest">The request.</typeparam>
/// <typeparam name="TNode">The node its JSON is.</typeparam>
internal abstract class HostDebugFrameHandler<TRequest, TNode>(IEnvironmentSessionProvider sessionProvider, IErrorDetailsRecorder errorDetails)
    : RDCoreRequestHandler<TRequest, DebugEvaluateResult>
    where TRequest : IRequest, IRequest<DebugEvaluateResult>
    where TNode : SyntaxNode
{
    // the activation the request names, and the JSON of its node.
    protected abstract (int FrameId, string Json) Of(TRequest request);

    // what a request whose JSON is not a TNode is answered.
    protected abstract string NoNode { get; }

    protected abstract DebugEvaluateResult Run(ProgramExecution execution, RuntimeExecutionPipeline pipeline, int frameId, TNode node);

    protected sealed override Task<DebugEvaluateResult> HandleAsync(TRequest request, CancellationToken token)
    {
        if (!sessionProvider.IsComposed)
        {
            return Task.FromResult(new DebugEvaluateResult { Error = Resources.Host_NoRuntimeSession });
        }

        if (sessionProvider.Execution.State is not ProgramState.Suspended)
        {
            return Task.FromResult(new DebugEvaluateResult
            {
                Error = sessionProvider.Execution.State is ProgramState.Running
                    ? SupportResources.Host_TheProgramIsRunning : SupportResources.Host_NoProgramIsSuspended,
            });
        }

        // nothing of the project runs while a module of it does not load: an expression evaluated at the stop, which can call its code, and a statement
        // typed at the stop either.
        if (HeldDefinitions.FailedToLoad(sessionProvider.Session) is { Count: > 0 } failed)
        {
            return Task.FromResult(new DebugEvaluateResult { Error = string.Join(Environment.NewLine, failed) });
        }

        var (frameId, json) = Of(request);
        TNode node;
        try
        {
            node = PlatformJson.Deserialize<TNode>(json);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            return Task.FromResult(new DebugEvaluateResult { Error = NoNode });
        }

        var pipeline = RuntimeExecutionPipeline.Create(sessionProvider.Session, sessionProvider.Image, errorDetails, outside: sessionProvider.Outside);
        // what it runs may open a dialog that waits for an answer over this very connection: it runs on a thread of its own, and not on the one that reads it.
        return ProgramExecution.OffTheConnectionAsync(() => Run(sessionProvider.Execution, pipeline, frameId, node));
    }
}
