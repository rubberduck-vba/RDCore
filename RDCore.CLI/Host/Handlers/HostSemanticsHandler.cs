using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Extensibility.Annotations;
using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.CLI.Host.Handlers;

/// <summary>
/// Handles <c>rdcore/host/semantics</c>: answers with what the semantic analysis pass found out about the code the session holds.
/// </summary>
/// <remarks>
/// The pass runs when a module's code is loaded (<c>ModuleLoader</c>), so this only reads what it left: the model of a module is as of the last time it was
/// defined. The references to a declaration that only the modules of the project can refer to are counted over the models of all of them
/// (<see cref="ProgramImage.ModelsAcrossProject"/>). The host says what is; what is worth saying is for a diagnostics extension.
/// <para>
/// The static facts are there when the module is loaded and are answered at once. The facts that come of evaluating the code take longer, and are waited for only
/// by a request that asks for them (<see cref="HostSemanticsParams.Phase"/>): a request for the static phase does not wait behind them.
/// </para>
/// <para>
/// A module asked for by its address (<see cref="HostSemanticsParams.ModuleUri"/>) is answered from the session of its project: the runtime session's, or the
/// analysis session of a project the host does not run (<see cref="IProjectAnalysisSessions"/>). One asked for by its name is a module of the runtime session.
/// </para>
/// </remarks>
internal sealed class HostSemanticsHandler(
    IEnvironmentSessionProvider sessionProvider, IProjectAnalysisSessions analyses, AnnotationCatalogue? extensionAnnotations = null,
    ILogger<HostSemanticsHandler>? logger = null)
    : RDCoreRequestHandler<HostSemanticsParams, HostSemanticsResult>
{
    protected override async Task<HostSemanticsResult> HandleAsync(HostSemanticsParams request, CancellationToken token)
    {
        if (SessionOf(request) is not ({ } image, { } session))
        {
            // not an error: the session is composed on the LSP initialize handshake, so a request can arrive first; and a project the host was not asked to
            // analyze has no model. It is said all the same: a client is shown no compile error of what is answered so.
            SayWithoutSession(request);
            return new HostSemanticsResult { Json = PlatformJson.Serialize(new SemanticsPayload([])) };
        }

        var store = image.Semantics;
        var asked = Asked(store, request);
        if (request.Phase.HasFlag(AnalysisPhase.Runtime))
        {
            if (request.ModuleUri is null && request.ModuleName.Length == 0)
            {
                await store.WhenAllEvaluatedAsync(token);
            }
            else
            {
                foreach (var module in asked)
                {
                    await store.WhenEvaluatedAsync(module, token);
                }
            }
        }

        // a declaration that only the modules of the project can refer to is counted over all of them, whichever modules are asked for.
        var models = image.ModelsAcrossProject(session, extensionAnnotations, asked)
            .Select(store.WithNativeCalls)
            .Select(model => image.WithTrustedDeclaresKeptExternal(session, model))
            .Select(ModuleSemanticsDto.From);

        return new HostSemanticsResult { Json = PlatformJson.Serialize(new SemanticsPayload([.. models])) };
    }

    // the roots a module was asked for under that no session has: each is said once, as a client asks for its modules over and over.
    private readonly ConcurrentDictionary<Uri, bool> _withoutSession = new(SymbolUri.RootComparer);

    private void SayWithoutSession(HostSemanticsParams request)
    {
        if (logger is not null && sessionProvider.WorkspaceRoot is { } running && request.ModuleUri is { } module
            && SymbolUri.ProjectRootOf(module) is var root && _withoutSession.TryAdd(root, true))
        {
            logger.LogInformation("🔎 No session has a project at {root}: its modules have no semantics. The runtime session's project is at {running}.", root, running);
        }
    }

    // the code of the session the module asked for is in: that of the project its address is under, which the runtime session's root may be too.
    private (ProgramImage Image, IRuntimeSession Session)? SessionOf(HostSemanticsParams request)
    {
        if (request.ModuleUri is { } moduleUri)
        {
            var root = SymbolUri.ProjectRootOf(moduleUri);
            if (analyses.TryGet(root, out var analysis))
            {
                return (analysis.Image, analysis.Session);
            }

            return sessionProvider.IsComposed && sessionProvider.WorkspaceRoot is { } runRoot && SymbolUri.SameRoot(runRoot, root)
                ? (sessionProvider.Image, sessionProvider.Session)
                : null;
        }

        return sessionProvider.IsComposed ? (sessionProvider.Image, sessionProvider.Session) : null;
    }

    // the modules asked for: the one at the address, the ones of the name, or every one the session has a model of, when neither is given. An address may be
    // spelled otherwise than the model's, and the models are searched for it only then.
    private static List<Uri> Asked(SemanticModelStore store, HostSemanticsParams request)
        => request.ModuleUri is { } address && store.TryGet(address, out var found) ? [found.Module] : [.. store.All
            .Where(model => request.ModuleUri is { } moduleUri
                ? SymbolUri.SameRoot(model.Module, moduleUri)
                    && string.Equals(SymbolUri.ModuleNameOf(model.Module), SymbolUri.ModuleNameOf(moduleUri), StringComparison.OrdinalIgnoreCase)
                : request.ModuleName.Length == 0 || string.Equals(SymbolUri.ModuleNameOf(model.Module), request.ModuleName, StringComparison.OrdinalIgnoreCase))
            .Select(model => model.Module)];
}
