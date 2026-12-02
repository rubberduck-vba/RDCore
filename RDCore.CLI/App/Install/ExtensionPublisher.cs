using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;
using RDCore.SDK.Server.Configuration;
using System.Diagnostics;
using System.IO.Abstractions;

namespace RDCore.CLI.App.Install;

/// <summary>
/// What <c>rdc publish-ext</c> runs that is not its own: <c>dotnet publish</c>, and the SDK's describe.
/// </summary>
internal interface IExtensionPublisher
{
    /// <summary>
    /// Publishes a project for one system into a folder, framework-dependent.
    /// </summary>
    /// <param name="project">The project, or the folder that holds it.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="runtimeIdentifier">The runtime identifier to publish for.</param>
    /// <param name="output">The folder the published files are written to.</param>
    /// <param name="passThrough">More arguments for <c>dotnet publish</c>, such as <c>-p:</c> properties.</param>
    /// <param name="token">Cancels the publish, and stops it.</param>
    /// <returns>The exit code of <c>dotnet publish</c>.</returns>
    Task<int> PublishAsync(string project, string configuration, string runtimeIdentifier, string output, IReadOnlyList<string> passThrough,
        CancellationToken token);

    /// <summary>
    /// Describes a published extension, as <c>rdc describe-ext</c> does.
    /// </summary>
    /// <param name="extensionsFolder">The folder the extension's folder is in.</param>
    /// <param name="executable">The full path of the extension's executable, in its folder.</param>
    /// <param name="description">A short description; empty for the assembly's.</param>
    /// <param name="runtimeIdentifier">The runtime identifier the extension was published for.</param>
    /// <returns>Its manifest; null when it cannot be described.</returns>
    ExtensionInfo? Describe(string extensionsFolder, string executable, string description, string runtimeIdentifier);
}

internal sealed class DotnetExtensionPublisher(IFileSystem fileSystem) : IExtensionPublisher
{
    public async Task<int> PublishAsync(string project, string configuration, string runtimeIdentifier, string output,
        IReadOnlyList<string> passThrough, CancellationToken token)
    {
        // the build's own output goes to the console rdc writes to.
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        foreach (var argument in (string[])["publish", project, "-c", configuration, "-r", runtimeIdentifier, "--self-contained", "false",
            "-o", output, .. passThrough])
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet");
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return process.ExitCode;
    }

    // the SDK's describe, with the extensions folder the published one: describe takes an extension in a folder of that folder.
    public ExtensionInfo? Describe(string extensionsFolder, string executable, string description, string runtimeIdentifier)
    {
        var settings = new SdkAppOptions();
        settings.Platform.Extensions.Path = extensionsFolder;
        var options = Options.Create(settings);
        var environment = PlatformEnvironment.Default;
        var client = new ExtensionsClient(options, new ExtensionManifestValidationService(options, fileSystem, environment), fileSystem, environment,
            NullLogger<ExtensionsClient>.Instance);
        return client.Describe(executable, description, runtimeIdentifier);
    }
}
