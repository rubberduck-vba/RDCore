using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RDCore.LanguageServer.Debugging;
using RDCore.LanguageServer.Runtime;
using RDCore.LanguageServer.Services.Platform;
using RDCore.SDK.Client;
using RDCore.SDK.Client.Connection;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;

namespace RDCore.LanguageServer;

// runsOneProgram: the platform is brought up for one program, as the debug adapter brings it up for a launch; its environment host may call the libraries
// the program's policy trusts in its own process. The language server's own platform takes code from any client, and its host never does.
internal class RDCoreServerProxyFactory(IServiceProvider services, bool runsOneProgram)
{
    public RDCoreServerProxy Create(CoreServerComponent platformComponent, CorePlatformClientCapabilities capabilities,
        Action<IRDCoreLSPHandlerConfigurationBuilder>? configureHandlers = default,
        Action<IServiceCollection>? configureServices = default,
        ExtensionInfo? extensionInfo = default)
        // IChildConnectionFactory resolves a fresh process + transport per proxy.
        => new(services.GetRequiredService<IOptions<SdkAppOptions>>(),
            platformComponent, capabilities,
            Handlers(platformComponent, configureHandlers, extensionInfo),
            Services(platformComponent, configureServices, extensionInfo),
            services.GetRequiredService<IChildConnectionFactory>(),
            services.GetRequiredService<ILogger<RDCoreClientApp>>(),
            extensionInfo,
            // a child is started before its owner's workspace is settled, and initialized once it is.
            services.GetRequiredService<WorkspaceSettled>().WaitAsync)
        {
            AllowsInProcessLibraries = runsOneProgram && platformComponent is CoreServerComponent.EnvironmentHost,
        };

    // what the environment host says of its own accord - the lines a program prints, the dialogs it opens - is heard by the language server, whoever configured the proxy.
    // and what an extension asks of the platform - the runs of its sessions in the environment host, the modules of the workspace - is answered for that
    // extension; what its verbs write, and the notifications of its own protocol, go on to the client.
    private Action<IRDCoreLSPHandlerConfigurationBuilder> Handlers(CoreServerComponent component, Action<IRDCoreLSPHandlerConfigurationBuilder>? configure,
        ExtensionInfo? extension)
        => builder =>
        {
            configure?.Invoke(builder);
            if (component is CoreServerComponent.EnvironmentHost)
            {
                builder.WithHandler<HostOutputHandler>();
                builder.WithHandler<HostMessageBoxHandler>();
                builder.WithHandler<HostInputBoxHandler>();
                builder.WithHandler<HostDebugStoppedHandler>();
            }
            else if (component is CoreServerComponent.Extension && extension is not null)
            {
                builder.WithHandler<ExtensionRunOpenHandler>();
                builder.WithHandler<ExtensionRunExecuteHandler>();
                builder.WithHandler<ExtensionRunConstantValuesHandler>();
                builder.WithHandler<ExtensionRunCloseHandler>();
                builder.WithHandler<ExtensionCliOutputHandler>();
                builder.WithHandler<ExtensionWorkspaceModulesHandler>();
                services.GetRequiredService<ExtensionClientRequestRelay>().ConfigureExtension(builder, extension);
            }
        };

    private Action<IServiceCollection> Services(CoreServerComponent component, Action<IServiceCollection>? configure, ExtensionInfo? extension)
        => collection =>
        {
            configure?.Invoke(collection);
            if (component is CoreServerComponent.EnvironmentHost)
            {
                collection.AddSingleton(_ => services.GetRequiredService<HostOutputRelay>());
                collection.AddSingleton(_ => services.GetRequiredService<IClientInteractionRelay>());
                collection.AddSingleton(_ => services.GetRequiredService<ISessionStopRelay>());
            }
            else if (component is CoreServerComponent.Extension && extension is not null)
            {
                collection.AddSingleton(new ExtensionConnection(extension));
                collection.AddSingleton(_ => services.GetRequiredService<RunSessionBroker>());
                collection.AddSingleton(_ => services.GetRequiredService<CliOutputRelay>());
                collection.AddSingleton(_ => services.GetRequiredService<Diagnostics.IDocumentDiagnosticsService>());
                collection.AddSingleton(_ => services.GetRequiredService<Workspace.Services.IWorkspaceDocumentService>());
                collection.AddSingleton(_ => services.GetRequiredService<Symbols.ISymbolSyncService>());
            }
        };
}
