using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OmniSharp.Extensions.LanguageServer.Protocol;
using RDCore.SDK.Platform;
using RDCore.SDK.Server;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using System.IO.Abstractions;

namespace RDCore.LanguageServer.Debugging;

/// <summary>
/// The RDCore <strong>debug adapter</strong> application host: the platform, on a protocol a debugger client speaks.
/// </summary>
/// <remarks>
/// 👉 <strong>Standard output is the protocol.</strong> Nothing but the adapter writes to it, and so every other writer to the console is sent to standard error (see
/// <see cref="DebugAdapterEntry"/>), and the processes this one starts are given no console (<see cref="SdkServerOptions.CaptureChildOutput"/>).
/// </remarks>
/// <param name="transport">What the client is talked to over.</param>
internal sealed class DebugAdapterHost(DebugAdapterTransport transport) : AppHost<DebugAdapterApp>
{
    protected override bool WritesToConsole => false;

    protected override string? LogFileName => "RDCore.DebugAdapter.log";

    // the workspace is composed here as the language server composes it: with the libraries RDForms describes (VB, which a VB6 form's class is built on).
    protected override RDCore.SDK.Runtime.Libraries.ILibrarySource LibrarySource(IServiceProvider provider, RDCore.SDK.Runtime.Libraries.ILibrarySource symbols)
        => RDCore.Symbols.PlatformLibraries.With(symbols);

    // the workspace of an adapter started on no folder, deleted with the host.
    private ScratchWorkspace? _scratch;

    protected override void Configure(IConfigurationBuilder configuration, IServiceCollection services, string[] args)
    {
        configuration.AddInMemoryCollection(Arguments(args, () => (_scratch ??= ScratchWorkspace.Create(new FileSystem())).Root).ToConfigurationOverrides());
        configuration.AddInMemoryCollection([new("Configuration:Server:CaptureChildOutput", bool.TrueString)]);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _scratch?.Dispose();
            _scratch = null;
        }
    }

    // the command line as the platform's applications parse it: a relative workspace is read against the current directory, where whoever started the
    // adapter is.
    internal static SdkAppCommandLineArgs Arguments(string[] args, Func<string> scratch)
    {
        var parsed = SdkCommandLine.Parse(args)
            ?? throw new ArgumentException($"Could not parse command-line arguments: {string.Join(" ", args)}");

        // every component reads its workspace from a folder: an adapter started on none, as a client with no folder open starts it to run a file, is started on
        // a scratch workspace, as a server is.
        var workspace = string.IsNullOrEmpty(parsed.WorkspaceUri) ? scratch() : parsed.WorkspaceUri;

        // the components of the platform are told the workspace as a URI, which writes the drive of a path in lower case; and every symbol is addressed by the root it
        // was defined under. The root is said once, the way they will all say it.
        return parsed with { WorkspaceUri = ((DocumentUri)workspace).GetFileSystemPath() };
    }

    protected override void ConfigureAdditionalExternalServices(IServiceCollection services, IConfiguration configuration)
        => services
            .AddPlatformCoordination(Info.Version ?? new Version(0, 0, 0))
            .AddSingleton(transport)
            .AddSingleton<WorkspacePrograms>()
            .AddSingleton<IDebugWorkspace, PlatformDebugWorkspace>()
            .AddSingleton<ProgramDebugAdapter>();
}

/// <summary>
/// Starts the language server's executable as a debug adapter: <c>RDCore.LanguageServer --dap --workspace &lt;uri&gt;</c>, or with no workspace, to run a file
/// outside any.
/// </summary>
internal static class DebugAdapterEntry
{
    /// <summary>The switch that selects the debug adapter, as a client that prepares its start passes it.</summary>
    public const string Switch = RDCore.SDK.Client.RDCoreDebugAdapterLaunch.Switch;

    /// <summary>
    /// Whether the command line asks for the debug adapter.
    /// </summary>
    /// <param name="args">The command-line arguments as received.</param>
    public static bool IsRequested(string[] args) => args.Contains(Switch, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Runs the debug adapter over the standard input and output of the process.
    /// </summary>
    /// <param name="args">The command-line arguments as received.</param>
    /// <returns>The exit code of the process.</returns>
    public static async Task<int> RunAsync(string[] args)
    {
        // the streams are taken before anything else can write to the console: from here on the console is the error stream, and the output stream is the adapter's.
        var transport = new DebugAdapterTransport(Console.OpenStandardInput(), Console.OpenStandardOutput());
        Console.SetOut(Console.Error);

        var rest = args.Where(arg => !string.Equals(arg, Switch, StringComparison.OrdinalIgnoreCase)).ToArray();
        using var host = new DebugAdapterHost(transport);
        return await host.RunAsync(rest);
    }
}
