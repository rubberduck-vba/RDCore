using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RDCore.LanguageServer.Server;
using RDCore.SDK.Platform;
using System.IO;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Logging;
using RDCore.Symbols;

namespace RDCore.LanguageServer;

/// <summary>
/// The RDCore <strong>RD-VBA Language Server</strong> application host.
/// </summary>
internal sealed class CoreLanguageServerHost() : RDCorePlatformServerHost<CoreLanguageServerApp>()
{
    protected override void ConfigureAdditionalExternalServices(IServiceCollection services, IConfiguration configuration)
        => services.AddPlatformCoordination(Info.Version ?? new Version(0, 0, 0), runsOneProgram: false);

    protected override RDCore.SDK.Runtime.Libraries.ILibrarySource LibrarySource(IServiceProvider provider, RDCore.SDK.Runtime.Libraries.ILibrarySource symbols)
        => PlatformLibraries.With(symbols);

    protected override string? LogFileName => "RDCore.LanguageServer.log";

    protected override void ConfigureExternalLogging(IServiceCollection services, ILoggingBuilder builder, IConfiguration configuration)
    {
        // forward the same narration to the connected client ($/logTrace + window/logMessage,
        // scrubbed); the file log keeps the unredacted copy.
        builder.Services.AddSingleton<ILoggerProvider>(sp =>
            new ClientTraceLoggerProvider(() => sp.GetRequiredService<CoreLanguageServerApp>()));

        base.ConfigureExternalLogging(services, builder, configuration);
    }
}
