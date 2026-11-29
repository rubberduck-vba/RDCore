using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OmniSharp.Extensions.JsonRpc;
using OmniSharp.Extensions.JsonRpc.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using RDCore.SDK.Client;
using RDCore.SDK.Client.Connection;
using RDCore.SDK.Extensibility.Commands;
using RDCore.SDK.Platform.Commands;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using System.Globalization;
using System.IO.Abstractions;

namespace RDCore.CLI.App.Commands;

// a verb an extension contributes, as rdc runs it: the platform is brought up with the verb's workspace, the language server has the extension run the verb,
// what the verb writes is written as it comes, and rdc ends with the verb's exit code.
internal sealed class ExtensionVerbCommand(ExtensionVerb verb, IFileSystem fileSystem, TextWriter output, TextWriter error) : ICliCommand
{
    // the exit code of a command line that is refused before the verb runs: its arguments are not what the verb takes.
    public const int Refused = 2;

    private readonly SDK.Platform.Commands.VerbDescriptor _descriptor = verb.Describe(CultureInfo.CurrentUICulture);

    public string Name => _descriptor.Name;

    public IReadOnlyList<string> Aliases => _descriptor.Aliases;

    public string Summary => _descriptor.Summary;

    public async Task<int> ExecuteAsync(IReadOnlyList<string> args, CancellationToken token)
    {
        string workspace;
        if (verb.Workspace is CliVerbWorkspace.FirstArgument)
        {
            if (args is not [var first, ..] || first.StartsWith('-'))
            {
                await error.WriteLineAsync(string.Format(Resources.ExtensionVerb_Usage, verb.Name));
                return Refused;
            }

            workspace = fileSystem.Path.GetFullPath(first);
        }
        else
        {
            workspace = fileSystem.Directory.GetCurrentDirectory();
        }

        if (!fileSystem.Directory.Exists(workspace))
        {
            await error.WriteLineAsync(string.Format(Resources.ExtensionVerb_NoSuchWorkspace, workspace));
            return Refused;
        }

        var run = new CliExecuteParams
        {
            RunId = Guid.NewGuid().ToString("N"),
            Verb = verb.Name,
            Arguments = args,
            Workspace = workspace,
            WorkingFolder = fileSystem.Directory.GetCurrentDirectory(),
        };
        using var host = new RDCoreVerbClientHost(run, output, error);
        return await host.RunAsync(["--workspace", workspace]);
    }
}

// rdc under an extension's verb: an LSP client of the platform, like the shell, for the one request that runs the verb; the platform is torn down after it.
internal sealed class RDCoreVerbClientHost(CliExecuteParams run, TextWriter output, TextWriter error)
    : RDCoreLanguageClientHost<RDCoreVerbClientApp>()
{
    private int _exitCode;

    public override int ExitCode => _exitCode;

    // the console is the verb's: nothing is written to it but what the verb writes.
    protected override bool WritesToConsole => false;

    protected override string? LogFileName => "RDCore.CLI-verb.log";

    protected override void ConfigureAdditionalExternalServices(IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        base.ConfigureAdditionalExternalServices(services, configuration);
        services.AddSingleton(new VerbOutput(output, error));
    }

    // the base waits for Ctrl+C; this run lasts as long as the verb does, then shuts the platform down.
    protected override async Task AfterAppRunAsync(IServiceProvider provider)
    {
        var lifetime = provider.GetRequiredService<IHostApplicationLifetime>();
        var app = provider.GetRequiredService<RDCoreVerbClientApp>();
        try
        {
            await app.WaitForReadyAsync(lifetime.ApplicationStopping);
            var ran = await app.SendRequestAsync<CliExecuteParams, CliExecuteResult>(run, lifetime.ApplicationStopping);

            // the answer can be handled before what the verb wrote ahead of it: the run ends once all of that is written.
            await provider.GetRequiredService<VerbOutput>().WrittenAsync(ran.Outputs, lifetime.ApplicationStopping);
            _exitCode = ran.ExitCode;
        }
        catch (RequestException refused)
        {
            await error.WriteLineAsync(refused.Message);
            _exitCode = 1;
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            // Ctrl+C: the verb was cancelled with its request.
            _exitCode = 1;
        }
        finally
        {
            await output.FlushAsync();
            await error.FlushAsync();
            lifetime.StopApplication();
            await app.ShutdownAsync();
        }
    }
}

// where what the verb writes is written, and how much of it is.
internal sealed class VerbOutput(TextWriter output, TextWriter error)
{
    private readonly SemaphoreSlim _written = new(0);

    public async Task WriteAsync(CliOutputParams said, CancellationToken token)
    {
        var writer = said.IsError ? error : output;
        await writer.WriteAsync(said.Text);
        await writer.FlushAsync(token);
        _ = _written.Release();
    }

    // until count notifications of the run are written.
    public async Task WrittenAsync(int count, CancellationToken token)
    {
        for (var written = 0; written < count; written++)
        {
            await _written.WaitAsync(token);
        }
    }

}

internal sealed class RDCoreVerbClientApp(IOptions<SdkAppOptions> options, IChildConnectionFactory connectionFactory, VerbOutput verbOutput,
    ILogger<RDCoreVerbClientApp> logger)
    : RDCoreClientApp(options, connectionFactory, logger)
{
    public override CoreServerComponent PlatformComponent => CoreServerComponent.ClientApp;

    // a verb runs unattended: nobody answers a dialog of the program it runs, which fails the run.
    protected override CorePlatformClientCapabilities GetExpectedCapabilities() => new()
    {
        LanguageServer = new LanguageServerCapabilities
        {
            Unattended = new Unattended(true),
        },
    };

    protected override void ConfigureServices(IServiceCollection services)
        => services.AddSingleton(verbOutput);

    // the verb's client edits nothing and opens no document: the capabilities are the defaults.
    protected override ClientCapabilities ConfigureClientCapabilities(ClientCapabilities capabilities) => capabilities;

    protected override void ConfigureHandlers(IRDCoreLSPHandlerConfigurationBuilder builder)
        => builder.WithHandler<VerbOutputHandler>();

    protected override void Dispose(bool disposing)
    {
    }
}

// rdcore/cli/output: what the verb writes, written as it comes, in the order it came, to standard output or error as the verb wrote it.
[Serial]
internal sealed class VerbOutputHandler(VerbOutput output) : IJsonRpcNotificationHandler<CliOutputParams>
{
    public async Task<Unit> Handle(CliOutputParams request, CancellationToken cancellationToken)
    {
        await output.WriteAsync(request, cancellationToken);
        return Unit.Value;
    }
}
