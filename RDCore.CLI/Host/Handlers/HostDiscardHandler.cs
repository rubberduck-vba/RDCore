using Microsoft.Extensions.Logging;
using RDCore.Runtime.Support.Host;
using RDCore.Runtime.Execution;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Platform.Components;

namespace RDCore.CLI.Host.Handlers;

/// <summary>
/// Handles <c>rdcore/host/discard</c>: takes a module out of the runtime session this host owns (what it declared and what it held, and the code and
/// the semantic model that were made of it), or out of the analysis session of the project the request's root names.
/// </summary>
/// <remarks>
/// The module of a shell's program, defined again, keeps every name it no longer declares, with its storage and the value it holds. This is what a
/// client that clears a program asks for, so that the next definition starts from nothing.
/// </remarks>
internal sealed class HostDiscardHandler(
    IEnvironmentSessionProvider sessionProvider,
    IProjectAnalysisSessions analyses,
    ILogger<HostDiscardHandler> logger,
    // the run sessions of the host: one opened after the module goes has none of it.
    RunSessions runs) : RDCoreRequestHandler<HostDiscardParams, DiscardResult>
{
    protected override async Task<DiscardResult> HandleAsync(HostDiscardParams request, CancellationToken token)
    {
        // a project that is analyzed and not run, as DefineSymbolsHandler routes a definition: no program runs in its session, and the module goes at once.
        if (request.WorkspaceRoot is { } root && analyses.TryGet(root, out var analysis))
        {
            var unloaded = new ModuleUnloader(analysis.Session, analysis.Image).Unload(request.ModuleUri);
            analysis.Session.Memory.Reclaim();
            runs.Discarded(analysis.Session, request.ModuleName);
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("🗑️ {module}: {discarded} symbol(s) discarded from the analysis of {root}.", request.ModuleName, unloaded, root);
            }

            return new DiscardResult { Discarded = unloaded };
        }

        if (!sessionProvider.IsComposed)
        {
            return new DiscardResult();
        }

        if (sessionProvider.IsOfAnotherRoot(request.WorkspaceRoot))
        {
            logger.LogWarning("⚠️ {module} is discarded from the runtime session, whose project is at {running}: no session has a project at {root}.",
                request.ModuleName, sessionProvider.WorkspaceRoot, request.WorkspaceRoot);
        }

        // A client that clears its program (NEW, LOAD) ends the one that is running or waits first. Anything else that takes a module out - a document that is
        // closed - leaves it be: the program is not the document's to end, and its code stays until it is over.
        var execution = sessionProvider.Execution;
        if (request.EndProgram)
        {
            _ = await execution.TerminateAsync(wipe: true);
        }

        if (execution.State is not ProgramState.Idle)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("📌 {module}: kept, a program is {state}.", request.ModuleName, execution.State);
            }

            return new DiscardResult();
        }

        var session = sessionProvider.Session;

        // the activations of a program that was stopped belong to code that is going: they would be looking at symbols that are no longer there.
        SessionWipe.Abandon(session);
        var discarded = RepeatedDefinitions.Unload(session, sessionProvider.Image, request.ModuleUri);
        HeldDefinitions.Discarded(session, request.ModuleName);
        runs.Discarded(session, request.ModuleName);

        // what the module held is released, and was allocated after the rest of the program's: the free memory at the end of the space is unused again.
        session.Memory.Reclaim();

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("🗑️ {module}: {discarded} symbol(s) discarded.", request.ModuleName, discarded);
        }

        return new DiscardResult { Discarded = discarded };
    }
}
