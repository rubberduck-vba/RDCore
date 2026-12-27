using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using RDCore.External.Native;
using RDCore.External.Protocol;
using RDCore.SDK.Client;
using RDCore.SDK.Platform.Channels;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Server.Services;
using RDCore.SDK.Server.Services.States;

namespace RDCore.External.Hosting;

/// <summary>
/// The external host: the process that makes the calls an environment host's program makes to the outside world.
/// </summary>
/// <remarks>
/// <para>
/// What a program reaches outside the platform - the objects of an automation server, the functions of a native library - runs code the platform did not write, in the
/// process that calls it. A failure of that code takes the process down with it, so it is not the process that owns the session: the environment host starts this one
/// when its program can reach out, and a program whose call took it down is told so, as an error it can handle, by a session that is still there.
/// </para>
/// <para>
/// The connection the environment host started this process with is the platform's, as any component's is, and says no more than that it is up. The calls themselves
/// go over a channel of their own (<see cref="CallChannel"/>), on a pipe this process opens before it is connected to.
/// </para>
/// <para>
/// Nothing here is particular to a platform: the servers and the libraries it reaches are the ones the process was composed with
/// (<see cref="ExternalAutomationService"/>, <see cref="NativeCallService"/>).
/// </para>
/// </remarks>
public sealed class ExternalHostApp(
    IOptions<SdkAppOptions> options,
    IServerStateProvider serverStateProvider,
    IHealthCheckService<ExternalHostApp> healthCheckService,
    ILanguageServerProtocolTransportLayer transportLayer,
    ExternalAutomationService automation,
    NativeCallService libraries,
    ILogger<ExternalHostApp> logger)
    : RDCoreServerApp(options, serverStateProvider, healthCheckService, transportLayer, logger)
{
    // the options the base is given too: the pipe the calls go over is named after the platform's, once the process runs.
    private readonly IOptions<SdkAppOptions> _options = options;

    // within the time the environment host gives this process to stop (ExternalHost.Dispose).
    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(2);

    private CallChannel? _calls;

    /// <inheritdoc/>
    public override CoreServerComponent PlatformComponent => CoreServerComponent.ExternalHost;

    /// <inheritdoc/>
    protected override void ConfigureHandlers(IRDCoreLSPHandlerConfigurationBuilder builder)
    {
    }

    /// <inheritdoc/>
    protected override void RegisterServerCapabilities(ILanguageServer server, ClientCapabilities clientCapabilities)
    {
    }

    // the pipes the calls go over are there before the environment host is told this process is up, which is when it connects to them.
    /// <inheritdoc/>
    protected override Task BeforeRunAsync(string[] args)
    {
        _ = AcceptCallsAsync(CallChannel.ListenAsync(ExternalProtocol.CallsPipeName(_options.Value.Platform.Transport.PipeConfig.PipeName)));
        return base.BeforeRunAsync(args);
    }

    private async Task AcceptCallsAsync(Task<CallChannel> accepting)
    {
        try
        {
            _calls = await accepting;
        }
        catch (Exception exception)
        {
            // whatever failed the wait closed the pipes: the environment host finds no calls channel, and says so.
            LogIfEnabled(LogLevel.Warning, $"🔌 The environment host did not connect to the calls pipes: {exception.Message}");
            return;
        }

        automation.ServeOn(_calls);
        libraries.ServeOn(_calls);
        _calls.Start();
        LogIfEnabled(LogLevel.Information, "🔌 The calls channel is up.");
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        _calls?.Dispose();
        automation.ReleaseAll(ReleaseTimeout);
    }
}
