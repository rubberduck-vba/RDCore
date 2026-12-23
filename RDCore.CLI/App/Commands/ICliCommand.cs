namespace RDCore.CLI.App.Commands;

/// <summary>
/// A verb <c>rdc.exe</c> can dispatch in command mode (no workspace, no LSP connection).
/// </summary>
internal interface ICliCommand
{
    /// <summary>
    /// The primary verb used to invoke the command (e.g. <c>describe-ext</c>).
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Alternate verbs that also invoke the command; none by default.
    /// </summary>
    IReadOnlyList<string> Aliases => [];

    /// <summary>
    /// A one-line description shown in the command listing.
    /// </summary>
    string Summary { get; }

    /// <summary>
    /// Whether the command runs a program, or makes one that is run later: it does neither while the platform's settings file is refused
    /// (<see cref="RDCore.SDK.Runtime.ExecutionPolicy.RefusedSettings"/>).
    /// </summary>
    bool RunsPrograms => false;

    /// <summary>
    /// Runs the command against the verb arguments (everything after the verb).
    /// </summary>
    /// <returns>A process exit code: <c>0</c> on success.</returns>
    Task<int> ExecuteAsync(IReadOnlyList<string> args, CancellationToken token);
}
