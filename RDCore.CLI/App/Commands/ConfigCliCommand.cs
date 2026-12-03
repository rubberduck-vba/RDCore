using RDCore.CLI.App.Configuration;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// <c>rdc config</c>: the shell's <c>CONFIG</c> in command mode (<see cref="ConfigCommand"/>) - what a user who cannot start the shell, or a script, sets and resets
/// the settings with, the platform not started.
/// </summary>
/// <param name="config">The verb.</param>
/// <param name="writer">Where what it says is written.</param>
internal sealed class ConfigCliCommand(ConfigCommand config, IConsoleMessageWriter writer) : ICliCommand
{
    public string Name => CommandNames.ConfigCommand.Name;

    public IReadOnlyList<string> Aliases => [CommandNames.ConfigCommand.Alias];

    public string Summary => Resources.Config_Summary;

    // a value is the rest of the line, as the shell reads it: `rdc config Platform.Extensions.Allowed A, B`.
    public Task<int> ExecuteAsync(IReadOnlyList<string> args, CancellationToken token)
    {
        var failed = false;
        foreach (var output in config.Run(string.Join(' ', args)))
        {
            if (output.Kind is { } kind)
            {
                failed |= kind == MessageKind.Error;
                writer.Message(kind, ConfigCommand.Name, output.Text, output.Detail is { Length: > 0 } detail ? detail : null);
            }
            else
            {
                writer.Message(MessageKind.Trace, null, output.Text);
            }
        }

        return Task.FromResult(failed ? 1 : 0);
    }
}
