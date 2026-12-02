using RDCore.CLI.App.Commands;
using RDCore.SDK.Server.Configuration;
using System.IO.Abstractions;

namespace RDCore.CLI.App.Mcp;

// rdc mcp --workspace <path> [options]: the platform brought up against the workspace, and its tools served over standard input and output to an assistant's
// host. The options are a client's, as the shell takes them (--language vb6).
internal sealed class McpCommand(IFileSystem fileSystem, TextWriter? error = null) : ICliCommand
{
    // what the command exits with when its command line is not one it runs.
    public const int Refused = 2;

    private TextWriter Error => error ?? global::System.Console.Error;

    public string Name => CommandNames.McpCommand;
    public IReadOnlyList<string> Aliases => [];
    public string Summary => Resources.Mcp_Summary;

    public async Task<int> ExecuteAsync(IReadOnlyList<string> args, CancellationToken token)
    {
        if (WorkspaceOf(args) is not { } path)
        {
            await Error.WriteLineAsync(Resources.Mcp_Usage);
            return Refused;
        }

        var workspace = fileSystem.Path.GetFullPath(path);
        if (!fileSystem.Directory.Exists(workspace))
        {
            await Error.WriteLineAsync(string.Format(Resources.Mcp_NoSuchWorkspace, workspace));
            return Refused;
        }

        // the host reads the same command line, its options with the workspace.
        using var host = new RDCoreMcpClientHost(workspace, McpStandardStreams.Input, McpStandardStreams.Output);
        return await host.RunAsync([.. args]);
    }

    // the workspace of a client's command line (SdkCommandLine), which the command needs; null when it names none or does not parse.
    internal static string? WorkspaceOf(IReadOnlyList<string> args)
        => SdkCommandLine.Parse([.. args]) is { WorkspaceUri: { Length: > 0 } workspace } ? workspace : null;
}
