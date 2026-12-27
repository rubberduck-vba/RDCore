using CommandLine;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// A verb whose arguments are parsed into <typeparamref name="TOptions"/> before it runs. Arguments that do not parse run nothing: the parser has written the
/// usage and the errors to the standard error stream, and the exit code is <c>2</c>.
/// </summary>
/// <typeparam name="TOptions">The verb's options, as the parser reads them.</typeparam>
internal abstract class CliCommand<TOptions> : ICliCommand where TOptions : class
{
    public abstract string Name { get; }

    public virtual IReadOnlyList<string> Aliases => [];

    public abstract string Summary { get; }

    public virtual bool RunsPrograms => false;

    public Task<int> ExecuteAsync(IReadOnlyList<string> args, CancellationToken token)
        => Parse(args) is { } options ? ExecuteAsync(options, token) : Task.FromResult(2);

    /// <summary>
    /// Runs the verb with the options its arguments give.
    /// </summary>
    /// <returns>A process exit code: <c>0</c> on success.</returns>
    protected abstract Task<int> ExecuteAsync(TOptions options, CancellationToken token);

    /// <summary>
    /// The options the arguments give; <see langword="null"/> when they give none, and the parser has written why to the standard error stream. A verb that
    /// passes some of its arguments on, which are not its own, parses its own with it.
    /// </summary>
    internal static TOptions? Parse(IReadOnlyList<string> args)
    {
        var parsed = Parser.Default.ParseArguments<TOptions>(args);
        return parsed.Errors.Any() ? null : parsed.Value;
    }
}
