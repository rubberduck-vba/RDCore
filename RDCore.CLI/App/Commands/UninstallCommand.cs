using CommandLine;
using Microsoft.Extensions.Options;
using RDCore.CLI.App.Install;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Platform;
using RDCore.SDK.Server.Configuration;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// The parsed <c>uninstall</c> verb arguments.
/// </summary>
internal sealed class UninstallOptions
{
    [Value(0, MetaName = "title", Required = true, HelpText = nameof(Resources.Uninstall_TitleHelp), ResourceType = typeof(Resources))]
    public string Title { get; set; } = string.Empty;
}

/// <summary>
/// Removes an installed extension from the platform <c>rdc</c> runs from. The extension the platform bundles is not removed.
/// </summary>
/// <param name="writer">Where the messages are written.</param>
/// <param name="options">The platform's settings: its extensions folder.</param>
/// <param name="locations">The platform <c>rdc</c> runs from, and the shared root whose lock is held; this user's by default.</param>
internal sealed class UninstallCommand(IConsoleMessageWriter writer, IOptions<SdkAppOptions> options, InstallLocations? locations = null)
    : CliCommand<UninstallOptions>
{
    private InstallLocations Locations { get; } = locations ?? InstallLocations.ForThisUser();

    public override string Name => CommandNames.UninstallCommand;
    public override string Summary => Resources.Uninstall_Summary;

    private static string Title => Resources.Uninstall_Title;

    protected override async Task<int> ExecuteAsync(UninstallOptions arguments, CancellationToken token)
    {
        if (PlatformTree.Flaw(Locations.Tree) is { } flaw)
        {
            writer.Message(MessageKind.Error, Title, string.Format(Resources.Install_ExtensionNoPlatform, flaw));
            return 1;
        }

        var title = arguments.Title;
        var target = PlatformExtensions.Of(Locations.Tree, options.Value.Platform.Extensions.Path);
        var root = new SharedPlatformRoot(Locations.Root);
        using var held = await root.LockAsync(
            () => writer.Message(MessageKind.Information, Title, string.Format(Resources.Install_Waiting, root.Root)), token);
        var outcome = ExtensionPackage.Remove(target, title);
        var message = outcome switch
        {
            ExtensionRemoveOutcome.Removed => string.Format(Resources.Uninstall_Removed, title, target.ExtensionsFolder),
            ExtensionRemoveOutcome.NotInstalled => string.Format(Resources.Uninstall_NotInstalled, title, target.ExtensionsFolder),
            ExtensionRemoveOutcome.CoreExtension => string.Format(Resources.Uninstall_CoreExtension, title),
            ExtensionRemoveOutcome.InUse => string.Format(Resources.Install_ExtensionInUse, title),
            _ => outcome.ToString(),
        };

        writer.Message(outcome == ExtensionRemoveOutcome.Removed ? MessageKind.Success : MessageKind.Error, Title, message);
        return outcome == ExtensionRemoveOutcome.Removed ? 0 : 1;
    }
}
