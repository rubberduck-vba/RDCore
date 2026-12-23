using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.Runtime.Support.Build;
using RDCore.SDK.Runtime;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// Resolves a verb against every registered <see cref="ICliCommandProvider"/> and runs it.
/// </summary>
/// <param name="providers">The verbs, the native ones first.</param>
/// <param name="writer">Where the dispatcher's own messages are written.</param>
/// <param name="environment">The environment programs run in, whose policy says whether any does.</param>
/// <param name="error">Where a refusal to run is written; the standard error stream unless said otherwise.</param>
internal sealed class CliCommandDispatcher(
    IEnumerable<ICliCommandProvider> providers, IConsoleMessageWriter writer, RuntimeEnvironmentProfile environment, TextWriter? error = null)
{
    public async Task<int> DispatchAsync(string verb, IReadOnlyList<string> args, CancellationToken token)
    {
        // provider order is registration order: the native provider is first and wins collisions.
        var commands = providers.SelectMany(provider => provider.GetCommands()).ToArray();

        var match = commands.FirstOrDefault(command =>
            string.Equals(command.Name, verb, StringComparison.OrdinalIgnoreCase)
            || command.Aliases.Any(alias => string.Equals(alias, verb, StringComparison.OrdinalIgnoreCase)));

        // said before the command reads a workspace: nothing it would find there changes the answer. A verb nobody has may be one of an extension the
        // refused file allows, which didn't load.
        if (match is not { RunsPrograms: false } && environment.ExecutionPolicy.RefusedSettings is { } refusal)
        {
            await (error ?? global::System.Console.Error).WriteLineAsync(refusal.Message);
            return ProgramRunner.Refused;
        }

        if (match is null)
        {
            WriteUnknownVerb(verb, commands);
            return 2;
        }

        try
        {
            return await match.ExecuteAsync(args, token);
        }
        catch (Exception exception)
        {
            writer.WriteException(exception);
            return 1;
        }
    }

    private void WriteUnknownVerb(string verb, IReadOnlyList<ICliCommand> commands)
    {
        writer.WriteMessage(new ConsoleMessageBuilder()
            .WithKind(MessageKind.Error)
            .WithTitle(Resources.Command_Unknown)
            .WithMessageBody(verb));

        var listing = string.Join(
            Environment.NewLine,
            commands
                .OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase)
                .Select(command => $"  {command.Name,-16} {command.Summary}"));

        writer.WriteMessage(new ConsoleMessageBuilder()
            .WithKind(MessageKind.Information)
            .WithTitle(Resources.Command_Available)
            .WithMessageBody(listing));
    }
}
