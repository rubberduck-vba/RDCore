using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Server.Configuration;

namespace RDCore.CLI.ConsoleIO;

public sealed class RDCoreConsoleLoggerProvider(IOptions<SdkServerOptions> options, IConsoleMessageWriter writer) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new RDCoreConsoleLogger(options, writer);

    public void Dispose()
    {
    }
}

public class RDCoreConsoleLogger(IOptions<SdkServerOptions> options, IConsoleMessageWriter writer) : ILogger
{
    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

    public bool IsEnabled(LogLevel logLevel)
        => logLevel != LogLevel.None
           && options.Value.TraceLevel != LogLevel.None
           && logLevel >= options.Value.TraceLevel;

    public void Log(LogLevel level, string title, string message, string verbose)
    {
        if (!IsEnabled(level))
        {
            return;
        }

        var kind = level switch
        {
            LogLevel.Trace or LogLevel.Debug => MessageKind.Trace,
            LogLevel.Information => MessageKind.Information,
            LogLevel.Warning => MessageKind.Warning,
            LogLevel.Error or LogLevel.Critical => MessageKind.Error,
            _ => MessageKind.Trace,
        };

        // ConsoleMessageBuilder is immutable: each With* returns a new instance, so the chain is
        // reassigned. No timestamp — a console line is not a log-file line.
        var builder = new ConsoleMessageBuilder()
            .WithKind(kind)
            .WithTitle(title)
            .WithMessageBody(message);
        if (options.Value.Verbose && verbose.Length > 0)
        {
            builder = builder.WithVerbose(verbose);
        }

        writer.WriteMessage(builder);
    }

    private void Log(Exception exception)
    {
        if (!IsEnabled(LogLevel.Critical))
        {
            return;
        }

        var builder = new ConsoleMessageBuilder()
            .WithKind(MessageKind.Error)
            .WithTitle(exception.GetType().Name)
            .WithMessageBody(exception.Message);
        if (options.Value.Verbose)
        {
            builder = builder.WithStackTrace(exception);
        }

        writer.WriteMessage(builder);
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        if (exception is not null)
        {
            Log(exception);
            return;
        }

        switch (state)
        {
            case string message:
                Log(logLevel, string.Empty, message, string.Empty);
                break;
            default:
                // structured logging: honour the message-template formatter for any other state.
                if (formatter is not null)
                {
                    Log(logLevel, string.Empty, formatter(state, exception), string.Empty);
                }
                break;
        }
    }
}
