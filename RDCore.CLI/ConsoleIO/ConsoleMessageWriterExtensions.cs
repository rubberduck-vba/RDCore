using RDCore.CLI.ConsoleIO.Model;

namespace RDCore.CLI.ConsoleIO;

/// <summary>
/// The messages a command writes, each one built here and written with <see cref="IConsoleMessageWriter.WriteMessage"/>. They are extension methods and not
/// members of the interface with a body, which a substitute of the interface would answer itself: every message reaches <c>WriteMessage</c>.
/// </summary>
public static class ConsoleMessageWriterExtensions
{
    /// <summary>
    /// Writes a message of the kind given: its title, if it has one, its body, and its detail, if it has one.
    /// </summary>
    public static IConsoleMessageWriter Message(this IConsoleMessageWriter writer, MessageKind kind, string? title, string body, string? verbose = null)
    {
        var builder = new ConsoleMessageBuilder().WithKind(kind);
        builder = title is null ? builder : builder.WithTitle(title);
        builder = builder.WithMessageBody(body);
        return writer.WriteMessage(verbose is null ? builder : builder.WithVerbose(verbose));
    }

    /// <summary>
    /// Writes an error that has no title.
    /// </summary>
    public static IConsoleMessageWriter Error(this IConsoleMessageWriter writer, string body) => writer.Message(MessageKind.Error, null, body);
}
