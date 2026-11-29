using MediatR;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Symbols;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Platform.Commands;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.LanguageServer.Runtime;

// what the verbs of the extensions write, on its way to the client that runs them.
internal interface ICliOutputRelay
{
    void Attach(ILanguageServer server);

    void Relay(CliOutputParams output);
}

internal sealed class CliOutputRelay : ICliOutputRelay
{
    private volatile ILanguageServer? _server;

    public void Attach(ILanguageServer server) => _server = server;

    public void Relay(CliOutputParams output) => _server?.SendNotification(output);
}

// rdcore/cli/output, on an extension's connection: what its verb writes goes to the client as it comes, in the order it came.
[Serial]
internal sealed class ExtensionCliOutputHandler(ICliOutputRelay relay) : IJsonRpcNotificationHandler<CliOutputParams>
{
    public Task<Unit> Handle(CliOutputParams request, CancellationToken cancellationToken)
    {
        relay.Relay(request);
        return Unit.Task;
    }
}

// rdcore/cli/execute, from the client: the verb is run by the extension that declares it, once the workspace the platform was brought up with is defined in
// the host, which is what a verb that runs its procedures needs.
internal sealed class CliVerbExecuteHandler(IPlatformOrchestrationService orchestration, IWorkspaceDocumentService documents, ISymbolSyncService symbols)
    : IJsonRpcRequestHandler<CliExecuteParams, CliExecuteResult>
{
    // LSP "RequestFailed": a refusal whose message reaches the client as it is, where JSON-RPC's own codes are answered with their own.
    private const int RequestFailedCode = -32803;

    public async Task<CliExecuteResult> Handle(CliExecuteParams request, CancellationToken cancellationToken)
    {
        var extension = orchestration.Extensions.FirstOrDefault(extension => extension.ExtensionInfo?.Verbs.Any(verb => verb.IsCalled(request.Verb)) == true)
            ?? throw new RpcErrorException(RequestFailedCode, error: null!, $"No extension of the platform has the verb '{request.Verb}'.");
        if (documents.WorkspaceRoot.Length > 0)
        {
            await symbols.WorkspaceDefinedAsync(cancellationToken);
        }

        await extension.WaitForReadyAsync(cancellationToken);
        try
        {
            return await extension.SendRequestAsync<CliExecuteParams, CliExecuteResult>(request, cancellationToken);
        }
        catch (RequestException refused)
        {
            // the extension's refusal is the client's: the same code, and the same reason.
            throw new RpcErrorException(refused.ErrorCode, error: null!, refused.Message);
        }
    }
}

// rdcore/workspace/modules: the modules of the workspace's projects, as a provider is sent them for the static phase, once the workspace is defined in the
// host; what a verb that runs tests finds them in.
internal sealed class ExtensionWorkspaceModulesHandler(ExtensionConnection connection, IDocumentDiagnosticsService diagnostics,
    IWorkspaceDocumentService documents, ISymbolSyncService symbols)
    : IJsonRpcRequestHandler<WorkspaceModulesParams, PlatformJsonEnvelope>
{
    public async Task<PlatformJsonEnvelope> Handle(WorkspaceModulesParams request, CancellationToken cancellationToken)
    {
        _ = connection.Using<WorkspaceModules>();
        if (documents.WorkspaceRoot.Length > 0)
        {
            await symbols.WorkspaceDefinedAsync(cancellationToken);
        }

        var projects = await diagnostics.ProjectModulesAsync(AnalysisPhase.Static, cancellationToken);
        return PlatformJsonEnvelope.Of(new WorkspaceModulesPayload(projects));
    }
}
