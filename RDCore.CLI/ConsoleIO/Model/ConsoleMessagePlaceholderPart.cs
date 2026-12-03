namespace RDCore.CLI.ConsoleIO.Model;

public record class ConsoleMessageStringLiteralPlaceholderPart(string Placeholder, string StringValue)
    : ConsoleMessagePart(MessagePart.Metric, StringValue);

// a glyph whose colour is part of what it means, whatever the theme (the slogan's red heart): not styled as a metric.
public record class ConsoleMessageColoredPlaceholderPart(string Placeholder, string StringValue, ConsoleRgbColor Color)
    : ConsoleMessageStringLiteralPlaceholderPart(Placeholder, StringValue);

public static class ConsoleMessageMetricPartFactory
{
    public static ConsoleMessagePart CreatePlaceholderPart(string placeholder, string value, ConsoleRgbColor color)
        => new ConsoleMessageColoredPlaceholderPart(placeholder, value, color);

    public static ConsoleMessagePart CreatePlaceholderPart(string placeholder, string value)
        => new ConsoleMessageStringLiteralPlaceholderPart(placeholder, value);
}
