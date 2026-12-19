using RDCore.SDK.Model.Errors.Abstract;
using Microsoft.Extensions.Logging;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Execution;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Platform.Components;
using RDCore.Runtime.Semantics;
using SupportResources = RDCore.Runtime.Support.Resources;

namespace RDCore.CLI.Host.Handlers;

/// <summary>
/// Handles <c>rdcore/host/execute</c>: loads the procedures of a parsed module into the session's code and runs one of
/// them in this host's runtime session, answering with everything it printed.
/// </summary>
/// <remarks>
/// The language server has already parsed the module and defined its symbols by the time this
/// arrives, so each procedure's body is keyed by the session symbol it belongs to — the same
/// <c>SemanticId</c> the invoker looks a callee up by, which is what lets one procedure of the module
/// call another, and one of another module that was loaded before it.
/// <para>
/// The request's cancellation token reaches the interpreter's own fetch-decode loop, so cancelling
/// the request stops a program that would otherwise never stop on its own.
/// </para>
/// </remarks>
internal sealed class HostExecuteHandler(
    IEnvironmentSessionProvider sessionProvider,
    IErrorDetailsRecorder errorDetails,
    ILogger<HostExecuteHandler> logger) : RDCoreRequestHandler<HostExecuteParams, ExecuteResult>
{
    protected override async Task<ExecuteResult> HandleAsync(HostExecuteParams request, CancellationToken token)
    {
        if (!sessionProvider.IsComposed)
        {
            return NotFound(Resources.Host_NoRuntimeSessionToRunIn);
        }

        // a statement typed at a stop runs in an activation of the program that waits (rdcore/host/debug/execute). A run of its own would end the program
        // that waits.
        if (request.Immediate)
        {
            return new ExecuteResult { Outcome = ExecutionOutcome.Refused, ErrorMessage = Resources.Host_StatementAtAStopRunsInAFrame };
        }

        // a program that is running owns the session: nothing of it is loaded, composed or redefined under it.
        if (sessionProvider.Execution.State is ProgramState.Running)
        {
            return new ExecuteResult { Outcome = ExecutionOutcome.Refused, ErrorMessage = SupportResources.Host_AProgramIsRunning };
        }

        var payload = PlatformJson.Deserialize<HostExecutePayload>(request.Json);
        if (payload?.ParseResult.SyntaxTree is null)
        {
            return NotFound(Resources.Host_RequestCarriedNoParsedModule);
        }

        var session = sessionProvider.Session;
        if (!session.Symbols.TryGetModule(request.ModuleName, out var module))
        {
            return NotFound(string.Format(Resources.Host_ModuleIsNotDefined, request.ModuleName));
        }

        // a run of the program while the one that waits holds a variable as it was is a run of the code as edited, which the held definition is part of:
        // the program that waits is ended first, as the run would end it, and what it held is applied - so that the module is lowered against the
        // variable as it is declared now.
        if (sessionProvider.Execution.State is ProgramState.Suspended && session.Symbols.HeldDefinitions.Count > 0)
        {
            _ = await sessionProvider.Execution.TerminateAsync(wipe: false);
            if (!session.Symbols.TryGetModule(request.ModuleName, out module))
            {
                return NotFound(string.Format(Resources.Host_ModuleIsNotDefined, request.ModuleName));
            }
        }

        // every procedure of the module, lowered and loaded into the session's code under the symbol it belongs to, so a
        // call from one to another - or from one module to another - resolves through the invoker like any other.
        var errors = new ModuleLoader(session, sessionProvider.Image, errorDetails).Load(module, payload.ParseResult);
        if (errors.Length == 0)
        {
            HeldDefinitions.Loaded(session, request.ModuleName);
            sessionProvider.Execution.ApplyBreakpointsAskedBeforeDefinition(request.ModuleName);
        }

        // a module that failed to load - a syntax error in it, or code that no longer compiled once what a program held was applied - has none of its code, or
        // the code it had: the run is refused rather than running without it, as MS-VBA refuses to run anything, a statement typed at a prompt too, while the
        // project does not compile. What is wrong with the other modules is said first: what is wrong with this one may follow from it (a member of one of
        // them that is not found, its declarations not being read).
        var failed = HeldDefinitions.FailedToLoad(session, except: request.ModuleName);
        if (failed.Count > 0 || errors.Length > 0)
        {
            return new ExecuteResult
            {
                Outcome = ExecutionOutcome.SyntaxError,
                Diagnostics = [.. failed, .. errors],
            };
        }

        if (!session.Symbols.TryResolveValue(request.EntryPoint, module, out var entry) || entry is not VBTypeMemberSymbol entryPoint)
        {
            return NotFound(string.Format(Resources.Host_NotAProcedureOfTheModule, request.ModuleName, request.EntryPoint));
        }

        return await RunAsync(session, entryPoint, request, token);
    }

    private async Task<ExecuteResult> RunAsync(IRuntimeSession session, VBTypeMemberSymbol entryPoint, HostExecuteParams request, CancellationToken token)
    {
        // the pipeline is composed per run, with the run's own cancellation, which the owner of the program gives: the request's, or for a program under a
        // debugger, where a cancellation of the request is a break, what the debugger's End cancels.
        var result = await sessionProvider.Execution.RunAsync(
            cancellation => RuntimeExecutionPipeline.Create(session, sessionProvider.Image, errorDetails, cancellation, outside: sessionProvider.Outside),
            entryPoint, request.Debug, token, request.StreamOutput, request.Unattended);

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("▶️ {module}.{entryPoint}: {outcome}, {lines} line(s) of output.",
                request.ModuleName, request.EntryPoint, result.Outcome, result.Output.Count);
        }

        return result;
    }

    private static ExecuteResult NotFound(string reason)
        => new() { Outcome = ExecutionOutcome.NotFound, ErrorMessage = reason };
}
