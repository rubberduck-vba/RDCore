using Microsoft.Extensions.Options;
using RDCore.CLI.App.Install;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Platform;
using RDCore.SDK.Server.Configuration;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// Lists the extensions of the platform <c>rdc</c> runs from: the one it bundles and those installed, each with its version, the RDCore.SDK
/// it was built on, and whether the platform loads it.
/// </summary>
/// <param name="writer">Where the list is written.</param>
/// <param name="options">The platform's settings: its extensions folder.</param>
/// <param name="extensions">The extensions the platform loads, found as the language server finds them.</param>
/// <param name="locations">The platform <c>rdc</c> runs from; this user's by default.</param>
internal sealed class ExtensionsCommand(IConsoleMessageWriter writer, IOptions<SdkAppOptions> options, IExtensionsProvider extensions,
    InstallLocations? locations = null) : ICliCommand
{
    private InstallLocations Locations { get; } = locations ?? InstallLocations.ForThisUser();

    public string Name => CommandNames.ExtensionsCommand;
    public IReadOnlyList<string> Aliases => [];
    public string Summary => Resources.Extensions_Summary;

    public Task<int> ExecuteAsync(IReadOnlyList<string> args, CancellationToken token)
    {
        if (args.Count > 0)
        {
            Write(MessageKind.Error, string.Format(Resources.Command_InvalidArgs, string.Join(' ', args)));
            return Task.FromResult(2);
        }

        if (PlatformTree.Flaw(Locations.Tree) is { } flaw)
        {
            Write(MessageKind.Error, string.Format(Resources.Install_ExtensionNoPlatform, flaw));
            return Task.FromResult(1);
        }

        var target = PlatformExtensions.Of(Locations.Tree, options.Value.Platform.Extensions.Path);
        var found = ExtensionPackage.List(target.ExtensionsFolder);
        if (found.Count == 0)
        {
            Write(MessageKind.Information, string.Format(Resources.Extensions_None, target.ExtensionsFolder));
            return Task.FromResult(0);
        }

        var loaded = extensions.Discover().Select(extension => extension.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (folder, manifest) in found)
        {
            var title = Path.GetFileName(folder);
            if (manifest is null)
            {
                Write(MessageKind.Warning, string.Format(Resources.Extensions_Unreadable, title, Path.Combine(folder, ExtensionPackageManifest.FileName)));
                continue;
            }

            var kind = string.Equals(title, target.CoreExtension, StringComparison.OrdinalIgnoreCase)
                ? Resources.Extensions_Bundled
                : Resources.Extensions_Installed;
            var isLoaded = loaded.Contains(title);
            Write(isLoaded ? MessageKind.Information : MessageKind.Warning, string.Format(
                isLoaded ? Resources.Extensions_Loaded : Resources.Extensions_NotLoaded,
                title, manifest.Version, kind, manifest.SdkVersion?.Text ?? "?"));
        }

        return Task.FromResult(0);
    }

    private void Write(MessageKind kind, string body)
        => writer.WriteMessage(new ConsoleMessageBuilder()
            .WithKind(kind)
            .WithTitle(Resources.Extensions_Title)
            .WithMessageBody(body));
}
