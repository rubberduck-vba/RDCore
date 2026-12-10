using Microsoft.Extensions.Logging;
using RDCore.Runtime.Semantics;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.Runtime.Support.Host.Handlers;

/// <summary>
/// Handles <c>rdcore/host/symbols/dead-branches</c>: the branches a module's directives make dead (MS-VBAL §3.4), as the define of the module evaluates them.
/// </summary>
/// <remarks>
/// It evaluates with the define's own code, and its evaluations are held per session, as the define's are: the define that follows reads the answer held.
/// </remarks>
internal sealed class DeadBranchesHandler(
    IEnvironmentSessionProvider sessionProvider,
    IProjectAnalysisSessions analyses,
    IErrorDetailsRecorder errorDetails,
    ILogger<DefineSymbolsHandler> logger) : RDCoreRequestHandler<DeadBranchesParams, DeadBranchesResult>
{
    protected override Task<DeadBranchesResult> HandleAsync(DeadBranchesParams request, CancellationToken token)
        => Task.FromResult(new DefineSymbolsHandler(sessionProvider, analyses, errorDetails, logger).DeadBranchesOf(request));
}
