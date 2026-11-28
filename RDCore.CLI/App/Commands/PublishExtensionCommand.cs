using CommandLine;
using Microsoft.Extensions.Options;
using RDCore.CLI.App.Install;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Platform;
using RDCore.SDK.Server.Configuration;
using System.Text.Json;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// The parsed <c>publish-ext</c> verb arguments; what follows <c>--</c> goes to <c>dotnet publish</c>.
/// </summary>
internal sealed class PublishExtensionOptions
{
    [Value(0, MetaName = "project", Required = true, HelpText = nameof(Resources.PublishExtension_ProjectHelp), ResourceType = typeof(Resources))]
    public string Project { get; set; } = string.Empty;

    [Option("title", Required = true, HelpText = nameof(Resources.PublishExtension_TitleHelp), ResourceType = typeof(Resources))]
    public string Title { get; set; } = string.Empty;

    [Option("description", HelpText = nameof(Resources.PublishExtension_DescriptionHelp), ResourceType = typeof(Resources))]
    public string? Description { get; set; }

    [Option("rid", HelpText = nameof(Resources.PublishExtension_RidHelp), ResourceType = typeof(Resources))]
    public string? RuntimeIdentifier { get; set; }

    [Option("configuration", Default = "Release", HelpText = nameof(Resources.PublishExtension_ConfigurationHelp), ResourceType = typeof(Resources))]
    public string Configuration { get; set; } = "Release";

    [Option("output", HelpText = nameof(Resources.PublishExtension_OutputHelp), ResourceType = typeof(Resources))]
    public string? Output { get; set; }

    [Option("install", HelpText = nameof(Resources.PublishExtension_InstallHelp), ResourceType = typeof(Resources))]
    public bool Install { get; set; }

    [Option("force", HelpText = nameof(Resources.PublishExtension_ForceHelp), ResourceType = typeof(Resources))]
    public bool Force { get; set; }
}

/// <summary>
/// Publishes an extension's host project for one system, describes it and packs it into the package <c>rdc install</c> takes:
/// <c>&lt;Title&gt;-&lt;version&gt;-&lt;rid&gt;.zip</c>. With <c>--install</c>, installs the package into the platform <c>rdc</c> runs from.
/// </summary>
/// <param name="writer">Where the messages are written.</param>
/// <param name="options">The platform's settings, for <c>--install</c>.</param>
/// <param name="publisher">Runs <c>dotnet publish</c>, and describes what it published.</param>
/// <param name="locations">The platform <c>--install</c> installs into; this user's by default.</param>
/// <param name="stagingRoot">The folder each run publishes into a folder of; <c>rdc-publish-ext</c> in the temporary folder by default.</param>
internal sealed class PublishExtensionCommand(IConsoleMessageWriter writer, IOptions<SdkAppOptions> options, IExtensionPublisher publisher,
    InstallLocations? locations = null, string? stagingRoot = null) : ICliCommand
{
    private const string PassThroughMarker = "--";

    private string StagingRoot { get; } = stagingRoot ?? Path.Combine(Path.GetTempPath(), "rdc-publish-ext");

    public string Name => CommandNames.PublishExtensionCommand;
    public IReadOnlyList<string> Aliases => [];
    public string Summary => Resources.PublishExtension_Summary;

    public async Task<int> ExecuteAsync(IReadOnlyList<string> args, CancellationToken token)
    {
        var marker = args.ToList().IndexOf(PassThroughMarker);
        IReadOnlyList<string> own = marker < 0 ? args : [.. args.Take(marker)];
        string[] passThrough = marker < 0 ? [] : [.. args.Skip(marker + 1)];
        var parsed = Parser.Default.ParseArguments<PublishExtensionOptions>(own);
        if (parsed.Errors.Any())
        {
            // CommandLine already wrote the usage/errors to stderr.
            return 2;
        }

        var arguments = parsed.Value;
        if (arguments.Force && !arguments.Install)
        {
            Write(MessageKind.Error, Resources.PublishExtension_ForceWithoutInstall);
            return 2;
        }

        if (!IsTitle(arguments.Title))
        {
            Write(MessageKind.Error, string.Format(Resources.PublishExtension_NotATitle, arguments.Title));
            return 2;
        }

        var project = Path.GetFullPath(arguments.Project);
        if (!File.Exists(project) && !Directory.Exists(project))
        {
            Write(MessageKind.Error, string.Format(Resources.PublishExtension_ProjectNotFound, project));
            return 1;
        }

        var zip = await PackAsync(arguments, project, passThrough, token);
        if (zip is null || !arguments.Install)
        {
            return zip is null ? 1 : 0;
        }

        string[] install = arguments.Force ? [zip, "--force"] : [zip];
        return await new InstallCommand(writer, options, locations).ExecuteAsync(install, token);
    }

    // publish into a folder named by the title, in a folder of its own, describe it there, and pack it: the package, or null.
    private async Task<string?> PackAsync(PublishExtensionOptions arguments, string project, IReadOnlyList<string> passThrough,
        CancellationToken token)
    {
        var rid = arguments.RuntimeIdentifier ?? PlatformManifest.MachineRuntimeIdentifier;
        var staging = Path.Combine(StagingRoot, Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(staging, arguments.Title);
        try
        {
            var exitCode = await publisher.PublishAsync(project, arguments.Configuration, rid, folder, passThrough, token);
            if (exitCode != 0)
            {
                Write(MessageKind.Error, string.Format(Resources.PublishExtension_PublishFailed, project, exitCode));
                return null;
            }

            if (ExecutableOf(folder, rid) is not { } executable)
            {
                Write(MessageKind.Error, string.Format(Resources.PublishExtension_NoExecutable, folder));
                return null;
            }

            if (publisher.Describe(staging, executable, arguments.Description ?? string.Empty, rid) is not { } info)
            {
                Write(MessageKind.Error, string.Format(Resources.PublishExtension_DescribeFailed, executable));
                return null;
            }

            File.WriteAllText(Path.Combine(folder, ExtensionPackageManifest.FileName),
                JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
            var output = Path.GetFullPath(arguments.Output ?? Directory.GetCurrentDirectory());
            Directory.CreateDirectory(output);
            var zip = Path.Combine(output, $"{arguments.Title}-{info.Version}-{rid}.zip");
            if (ExtensionPackage.Pack(folder, zip) is var outcome and not ExtensionPackOutcome.Packed)
            {
                Write(MessageKind.Error, string.Format(Resources.PublishExtension_PackFailed, arguments.Title, outcome));
                return null;
            }

            Write(MessageKind.Success, string.Format(Resources.PublishExtension_Packed, arguments.Title, info.Version, rid, zip));
            return zip;
        }
        finally
        {
            // describe leaves no file of the folder open.
            try
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // a folder of the temporary folder; left for the system to clean.
            }
        }
    }

    // the application dotnet publish wrote: the one assembly with a runtimeconfig.json, started by its apphost.
    private static string? ExecutableOf(string folder, string rid)
    {
        var applications = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.runtimeconfig.json") : [];
        if (applications.Length != 1)
        {
            return null;
        }

        var stem = Path.GetFileName(applications[0])[..^".runtimeconfig.json".Length];
        var executable = Path.Combine(folder, stem + (rid.StartsWith("win", StringComparison.OrdinalIgnoreCase) ? ".exe" : string.Empty));
        return File.Exists(executable) ? executable : null;
    }

    private static bool IsTitle(string title)
        => title.Length > 0 && title is not ("." or "..") && Path.GetFileName(title) == title
            && title.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && title.IndexOfAny(['/', '\\']) < 0;

    private void Write(MessageKind kind, string body)
        => writer.WriteMessage(new ConsoleMessageBuilder()
            .WithKind(kind)
            .WithTitle(Resources.PublishExtension_Title)
            .WithMessageBody(body));
}
