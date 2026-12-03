using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RDCore.CLI;
using RDCore.CLI.App.Console;
using RDCore.CLI.App.Repl;
using RDCore.CLI.ConsoleIO;
using RDCore.External.Interaction;
using RDCore.SDK.Server.Configuration;

namespace RDCore.Tests.Cli.Repl;

/// <summary>
/// A shell as the container makes one: every part the container always supplies is given, with its defaults.
/// </summary>
internal static class ReplShells
{
    /// <summary>
    /// Makes a shell of the program, reading its lines with <paramref name="editor"/>.
    /// </summary>
    public static ReplShell Of(
        ReplProgram program, IReplConsole console, IReplPlatformClient platform, IReplCommandDispatcher dispatcher, IConsoleKeys keys, ConsolePromptEditor editor,
        ReplBlocks? blocks = null, ReplServerQuestions? questions = null)
        => new(
            program, console, platform, new ReplDocument(program, platform), dispatcher, NullLogger<ReplShell>.Instance, questions ?? new ReplServerQuestions(keys), keys,
            Options.Create(new AppOptions()), new ReplSessionStops(), Options.Create(new SdkAppOptions()), editor, blocks: blocks);
}
