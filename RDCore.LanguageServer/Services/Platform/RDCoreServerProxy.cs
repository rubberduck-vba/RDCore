using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using RDCore.SDK.Client;
using RDCore.SDK.Client.Connection;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;

namespace RDCore.LanguageServer.Services.Platform;

public class RDCoreServerProxy : RDCoreClientApp
{
    private readonly CoreServerComponent _platformComponent;
    private readonly CorePlatformClientCapabilities _capabilities;
    private readonly Action<IRDCoreLSPHandlerConfigurationBuilder> _configureHandlers;
    private readonly Action<IServiceCollection> _configureServices;
    private readonly Func<CancellationToken, Task>? _beforeInitialize;

    public RDCoreServerProxy(
        IOptions<SdkAppOptions> options,
        CoreServerComponent platformComponent,
        CorePlatformClientCapabilities capabilities,
        Action<IRDCoreLSPHandlerConfigurationBuilder> configureHandlers,
        Action<IServiceCollection> configureServices,
        IChildConnectionFactory connectionFactory,
        ILogger<RDCoreClientApp> logger,
        ExtensionInfo? extensionInfo = default,
        Func<CancellationToken, Task>? beforeInitialize = default)
        : base(options, connectionFactory, logger)
    {
        _platformComponent = platformComponent;
        _capabilities = capabilities;
        _configureHandlers = configureHandlers;
        _configureServices = configureServices;
        ExtensionInfo = extensionInfo;
        _beforeInitialize = beforeInitialize;
    }

    public override CoreServerComponent PlatformComponent => _platformComponent;

    // whether the child, an environment host started for one program, may call the libraries its policy trusts in its own process.
    public bool AllowsInProcessLibraries { get; init; }

    protected override RDCoreInitializationOptions CreateInitializationOptions()
        => base.CreateInitializationOptions() with { InProcessLibraries = AllowsInProcessLibraries };

    protected override CorePlatformClientCapabilities GetExpectedCapabilities() => _capabilities;

    protected override void ConfigureHandlers(IRDCoreLSPHandlerConfigurationBuilder builder) => _configureHandlers(builder);

    protected override void ConfigureServices(IServiceCollection services) => _configureServices(services);

    // what the child's initialize names is its owner's settled workspace: the child is started before it is, and waits.
    protected override Task BeforeInitializeAsync(CancellationToken token) => _beforeInitialize is { } wait ? wait(token) : Task.CompletedTask;

    // the owning language server escalates a terminal fault through its own shutdown path
    // (CoreLanguageServerApp.BringUpCoreComponentAsync), so the proxy does nothing here.
    protected override void OnConnectionTerminated() { }
}
