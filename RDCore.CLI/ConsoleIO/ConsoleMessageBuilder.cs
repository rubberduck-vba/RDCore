using RDCore.CLI.ConsoleIO.Model;
using System.Collections.Immutable;

namespace RDCore.CLI.ConsoleIO;

public record class ConsoleMessageBuilder
{
    public MessageKind Kind { get; init; } = MessageKind.Trace;

    public ImmutableArray<ConsoleMessagePart> Parts { get; init; } = [];

    public bool IsWithLineBreak { get; init; }

    public ConsoleMessageBuilder WithLineBreak(bool withLineBreak = true) => this with { IsWithLineBreak = withLineBreak };

    public ConsoleMessageBuilder WithKind(MessageKind kind) => this with { Kind = kind };

    public ConsoleMessageBuilder WithTitle(string title) => WithUniquePart(ConsoleMessageTitlePartFactory.CreateTitlePart(title));

    public ConsoleMessageBuilder WithMessageBody(string body) => WithUniquePart(ConsoleMessageBodyPartFactory.CreateMessageBodyPart(body));

    public ConsoleMessageBuilder WithVerbose(string verbose) => WithUniquePart(ConsoleMessageVerbosePartFactory.CreateVerbosePart(verbose));

    public ConsoleMessageBuilder WithStackTrace(Exception exception) => WithUniquePart(ConsoleMessageStackTracePartFactory.CreateStackTracePart(exception));

    public ConsoleMessageBuilder WithPlaceholder(string placeholder, string value) => WithPart(ConsoleMessageMetricPartFactory.CreatePlaceholderPart($"{{${placeholder}}}", value));

    public ConsoleMessageBuilder WithPlaceholder(string placeholder, string value, ConsoleRgbColor color)
        => WithPart(ConsoleMessageMetricPartFactory.CreatePlaceholderPart($"{{${placeholder}}}", value, color));

    public ConsoleMessageBuilder WithPart(ConsoleMessagePart part) => this with { Parts = [.. Parts, part] };

    // one part of each role: the first one written is kept, not the last.
    private ConsoleMessageBuilder WithUniquePart<TPart>(TPart part) where TPart : ConsoleMessagePart
        => Parts.Any(existing => existing.Part == part.Part) ? this : WithPart(part);

    public string Title => Parts.LastOrDefault(part => part.Part == MessagePart.Title)?.Value ?? string.Empty;

    public string Body => Parts.LastOrDefault(part => part.Part == MessagePart.Body)?.Value ?? string.Empty;

    public string Verbose => Parts.LastOrDefault(part => part.Part == MessagePart.Verbose)?.Value ?? string.Empty;

    public string StackTrace => Parts.LastOrDefault(part => part.Part == MessagePart.StackTrace)?.Value ?? string.Empty;
}
