using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform.Components;

namespace RDCore.LanguageServer.Runtime;

// the extension at the other end of a connection: the one its requests are made for.
internal sealed record class ExtensionConnection(ExtensionInfo Extension)
{
    // the extension, when its manifest says it uses the service; a request to a service it does not declare is refused.
    public ExtensionInfo Using<TService>() where TService : PlatformService
        => Extension.Uses<TService>()
            ? Extension
            : throw new RpcErrorException(ErrorCodes.RequestFailed, error: null!,
                $"The extension '{Extension.Title}' does not declare the '{PlatformService.NameOf<TService>()}' platform service.");
}

internal sealed class ExtensionRunOpenHandler(ExtensionConnection connection, RunSessionBroker broker)
    : IJsonRpcRequestHandler<RunOpenParams, HostRunSessionOpenResult>
{
    public Task<HostRunSessionOpenResult> Handle(RunOpenParams request, CancellationToken cancellationToken)
        => broker.OpenAsync(connection.Using<RunProcedures>(), new HostRunSessionOpenParams { ProjectUri = request.ProjectUri }, cancellationToken);
}

internal sealed class ExtensionRunExecuteHandler(ExtensionConnection connection, RunSessionBroker broker)
    : IJsonRpcRequestHandler<RunExecuteParams, HostRunSessionExecuteResult>
{
    public Task<HostRunSessionExecuteResult> Handle(RunExecuteParams request, CancellationToken cancellationToken)
        => broker.ExecuteAsync(connection.Using<RunProcedures>(), new HostRunSessionExecuteParams
        {
            SessionId = request.SessionId,
            ModuleName = request.ModuleName,
            EntryPoint = request.EntryPoint,
            Arguments = request.Arguments,
            Fakes = request.Fakes,
        }, cancellationToken);
}

internal sealed class ExtensionRunConstantValuesHandler(ExtensionConnection connection, RunSessionBroker broker)
    : IJsonRpcRequestHandler<RunConstantValuesParams, HostRunSessionConstantValuesResult>
{
    public Task<HostRunSessionConstantValuesResult> Handle(RunConstantValuesParams request, CancellationToken cancellationToken)
        => broker.ConstantValuesAsync(connection.Using<RunProcedures>(), new HostRunSessionConstantValuesParams
        {
            SessionId = request.SessionId,
            ModuleName = request.ModuleName,
            Expressions = request.Expressions,
            DeclaredType = request.DeclaredType,
        }, cancellationToken);
}

internal sealed class ExtensionRunCloseHandler(ExtensionConnection connection, RunSessionBroker broker)
    : IJsonRpcRequestHandler<RunCloseParams, HostRunSessionCloseResult>
{
    public Task<HostRunSessionCloseResult> Handle(RunCloseParams request, CancellationToken cancellationToken)
        => broker.CloseAsync(connection.Using<RunProcedures>(), new HostRunSessionCloseParams { SessionId = request.SessionId }, cancellationToken);
}
