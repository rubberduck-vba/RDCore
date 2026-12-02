using CommandLine;
using Microsoft.Extensions.Options;
using RDCore.CLI.App.Install;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Client;
using RDCore.SDK.Platform;
using RDCore.SDK.Server.Configuration;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// The parsed <c>install</c> verb arguments.
/// </summary>
internal sealed class InstallOptions
{
    [Option("path-only", HelpText = nameof(Resources.Install_PathOnlyHelp), ResourceType = typeof(Resources), SetName = "path-only")]
    public bool PathOnly { get; set; }

    [Option("no-modify-path", HelpText = nameof(Resources.Install_NoModifyPathHelp), ResourceType = typeof(Resources), SetName = "deploy")]
    public bool NoModifyPath { get; set; }

    [Value(0, MetaName = "package", HelpText = nameof(Resources.Install_PackageHelp), ResourceType = typeof(Resources))]
    public string? Package { get; set; }

    [Option("force", HelpText = nameof(Resources.Install_ForceHelp), ResourceType = typeof(Resources))]
    public bool Force { get; set; }
}

/// <summary>
/// Where <c>rdc install</c> installs from and to.
/// </summary>
/// <param name="Tree">The platform tree <c>rdc</c> runs from: the folder of its <c>rdcore.json</c>.</param>
/// <param name="Root">The shared root the platform is deployed into, for every client of the user.</param>
/// <param name="Home">The user's home folder: <c>~/.local/bin</c> and the login profile are in it, on Linux and macOS.</param>
/// <param name="ProcessPath">The PATH <c>rdc</c> runs with: a shell that starts after has <c>~/.local/bin</c> on it if this has.</param>
/// <param name="WindowsPath">The user's <c>Path</c> on Windows; null elsewhere.</param>
internal sealed record InstallLocations(string Tree, string Root, string Home, string? ProcessPath, IUserPathVariable? WindowsPath)
{
    /// <summary>
    /// This user's: the tree <c>rdc</c> runs from, the shared root, the home folder, and the user's own <c>Path</c>.
    /// </summary>
    // the tree is the one rdc runs from, its own folder, beside its rdcore.json, and never the root --platform-root names: what is installed is the
    // platform this rdc is part of, whole, and a root named for this run (a test's, an IDE launcher's) is not a tree to deploy.
    public static InstallLocations ForThisUser()
        => new(
            Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
            SharedPlatformRoot.ForThisUser,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable("PATH"),
            OperatingSystem.IsWindows() ? new WindowsUserPathVariable() : null);
}

/// <summary>
/// Installs the platform tree <c>rdc</c> runs from for the current user: deploys it into the shared root, which the IDE add-in installs
/// into too, with the extensions of the current version it can run, makes it current unless the current version is newer, and puts the
/// current version's <c>rdc</c> on the user's PATH. Given an extension package, installs the extension into the platform <c>rdc</c> runs
/// from instead.
/// </summary>
/// <param name="writer">Where the messages are written.</param>
/// <param name="options">The platform's settings: its extensions folder, and the extensions it allows.</param>
/// <param name="locations">Where it installs from and to; this user's by default.</param>
internal sealed class InstallCommand(IConsoleMessageWriter writer, IOptions<SdkAppOptions> options, InstallLocations? locations = null) : ICliCommand
{
    private InstallLocations Locations { get; } = locations ?? InstallLocations.ForThisUser();

    private string ExtensionsPath => options.Value.Platform.Extensions.Path;

    public string Name => CommandNames.InstallCommand;
    public IReadOnlyList<string> Aliases => [];
    public string Summary => Resources.Install_Summary;

    public async Task<int> ExecuteAsync(IReadOnlyList<string> args, CancellationToken token)
    {
        var parsed = Parser.Default.ParseArguments<InstallOptions>(args);
        if (parsed.Errors.Any())
        {
            // CommandLine already wrote the usage/errors to stderr.
            return 2;
        }

        var arguments = parsed.Value;
        if (arguments.Package is { } package)
        {
            if (arguments.PathOnly || arguments.NoModifyPath)
            {
                Write(MessageKind.Error, Resources.Install_PackageWithPlatformOptions);
                return 2;
            }

            return await InstallPackageAsync(package, arguments.Force, token);
        }

        var root = new SharedPlatformRoot(Locations.Root);
        PlatformVersion? version = null;
        if (!arguments.PathOnly && !TryReadTree(out version))
        {
            return 1;
        }

        using var held = await root.LockAsync(() => Write(MessageKind.Information, string.Format(Resources.Install_Waiting, root.Root)), token);
        if (version is not null)
        {
            Deploy(root, version);
        }

        if (arguments.NoModifyPath)
        {
            return 0;
        }

        if (root.Current is not { } current)
        {
            Write(MessageKind.Error, string.Format(Resources.Install_NothingCurrent, root.Root));
            return 1;
        }

        return PutOnPath(root, current) ? 0 : 1;
    }

    // an extension package goes into the platform rdc runs from: the current version for the rdc on PATH, a development tree from one.
    private async Task<int> InstallPackageAsync(string package, bool force, CancellationToken token)
    {
        if (PlatformTree.Flaw(Locations.Tree) is { } flaw)
        {
            Write(MessageKind.Error, string.Format(Resources.Install_ExtensionNoPlatform, flaw));
            return 1;
        }

        var zip = Path.GetFullPath(package);
        if (!File.Exists(zip))
        {
            Write(MessageKind.Error, string.Format(Resources.Install_PackageNotFound, zip));
            return 1;
        }

        try
        {
            if (ExtensionPackage.ReadManifest(zip) is not { } manifest)
            {
                Write(MessageKind.Error, string.Format(Resources.Install_ExtensionNotAPackage, zip));
                return 1;
            }

            // the platform's own list, which the user's settings add to: install refuses what the language server would not load.
            if (!options.Value.Platform.Extensions.Allowed.Contains(manifest.Title))
            {
                Write(MessageKind.Error, string.Format(Resources.Install_ExtensionNotAllowed, manifest.Title));
                return 1;
            }

            var target = PlatformExtensions.Of(Locations.Tree, ExtensionsPath);
            var root = new SharedPlatformRoot(Locations.Root);
            using var held = await root.LockAsync(() => Write(MessageKind.Information, string.Format(Resources.Install_Waiting, root.Root)), token);
            var installed = ExtensionPackage.List(target.ExtensionsFolder)
                .FirstOrDefault(each => string.Equals(Path.GetFileName(each.Folder), manifest.Title, StringComparison.OrdinalIgnoreCase)).Manifest;
            var outcome = ExtensionPackage.Install(zip, target, force);
            Write(outcome is ExtensionInstallOutcome.Installed or ExtensionInstallOutcome.Replaced ? MessageKind.Success : MessageKind.Error,
                MessageOf(outcome, zip, manifest, installed, target));
            return outcome is ExtensionInstallOutcome.Installed or ExtensionInstallOutcome.Replaced ? 0 : 1;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Write(MessageKind.Error, string.Format(Resources.Install_PackageUnreadable, zip, exception.Message));
            return 1;
        }
    }

    private static string MessageOf(ExtensionInstallOutcome outcome, string zip, ExtensionPackageManifest manifest,
        ExtensionPackageManifest? installed, ExtensionTarget target)
    {
        var folder = Path.Combine(target.ExtensionsFolder, manifest.Title);
        return outcome switch
        {
            ExtensionInstallOutcome.Installed => string.Format(Resources.Install_ExtensionInstalled, manifest.Title, manifest.Version, folder),
            ExtensionInstallOutcome.Replaced => string.Format(Resources.Install_ExtensionReplaced, manifest.Title, manifest.Version, folder,
                installed?.Version),
            ExtensionInstallOutcome.NotAPackage => string.Format(Resources.Install_ExtensionNotAPackage, zip),
            ExtensionInstallOutcome.UnsafeEntry => string.Format(Resources.Install_ExtensionUnsafeEntry, zip),
            ExtensionInstallOutcome.NotAFolderName => string.Format(Resources.Install_ExtensionNotAFolderName, zip, manifest.Title),
            ExtensionInstallOutcome.CoreExtension => string.Format(Resources.Install_ExtensionIsTheCoreExtension, manifest.Title),
            ExtensionInstallOutcome.ExecutableMissing => string.Format(Resources.Install_ExtensionExecutableMissing, zip, manifest.Name),
            ExtensionInstallOutcome.FileHashMismatch => string.Format(Resources.Install_ExtensionFileHashMismatch, zip),
            ExtensionInstallOutcome.ContentMismatch => string.Format(Resources.Install_ExtensionContentMismatch, zip),
            ExtensionInstallOutcome.OtherRuntime => string.Format(Resources.Install_ExtensionOtherRuntime, manifest.Title,
                manifest.RuntimeIdentifier ?? "?", target.RuntimeIdentifier),
            ExtensionInstallOutcome.IncompatibleSdk => string.Format(Resources.Install_ExtensionIncompatibleSdk, manifest.Title, manifest.Version,
                manifest.SdkVersion?.CompatibleRange ?? "?", target.Sdk.CompatibleRange),
            ExtensionInstallOutcome.Older => string.Format(Resources.Install_ExtensionOlder, manifest.Title, installed?.Version, manifest.Version),
            ExtensionInstallOutcome.InUse => string.Format(Resources.Install_ExtensionInUse, manifest.Title),
            _ => outcome.ToString(),
        };
    }

    // the tree rdc runs from: a whole platform, whose rdcore.json names its version.
    private bool TryReadTree(out PlatformVersion? version)
    {
        version = null;
        if (PlatformTree.Flaw(Locations.Tree) is { } flaw)
        {
            Write(MessageKind.Error, string.Format(Resources.Install_NotATree, flaw));
            return false;
        }

        var text = RDCoreLanguageServerLaunch.ReadManifest(Locations.Tree).PlatformVersion;
        if (!PlatformVersion.TryParse(text, out version))
        {
            Write(MessageKind.Error, string.Format(Resources.Install_NoVersion, Path.Combine(Locations.Tree, PlatformManifest.FileName), text));
            return false;
        }

        return true;
    }

    private void Deploy(SharedPlatformRoot root, PlatformVersion version)
    {
        var folder = root.VersionRoot(version);
        var fromTheRoot = string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Locations.Tree)), Path.GetFullPath(folder),
            PlatformTree.PathComparison);
        CarriedExtensions? carried = null;
        if (fromTheRoot || !PlatformTree.Deploy(root, Locations.Tree, version, ExtensionsPath, out carried))
        {
            Write(MessageKind.Information, string.Format(Resources.Install_AlreadyDeployed, version, folder));
        }
        else
        {
            Write(MessageKind.Success, string.Format(Resources.Install_Deployed, version, folder));
        }

        foreach (var extension in carried?.Carried ?? [])
        {
            Write(MessageKind.Success, string.Format(Resources.Install_ExtensionCarried, extension.Title, extension.Version, version));
        }

        foreach (var extension in carried?.LeftBehind ?? [])
        {
            Write(MessageKind.Warning, string.Format(Resources.Install_ExtensionLeftBehind, extension.Title, extension.Version, version,
                extension.SdkVersion?.CompatibleRange ?? "?", extension.RuntimeIdentifier ?? "?"));
        }

        var before = root.Current;
        if (root.MakeCurrentUnlessOlder(version))
        {
            if (before?.Version != version)
            {
                Write(MessageKind.Success, string.Format(Resources.Install_MadeCurrent, version));
            }
        }
        else
        {
            Write(MessageKind.Warning, string.Format(Resources.Install_NewerIsCurrent, version, before!.Version));
        }
    }

    private bool PutOnPath(SharedPlatformRoot root, DeployedPlatform current)
    {
        var rdc = RdcOf(current);
        var paths = new UserPath(root, Locations.Home, Locations.ProcessPath, Locations.WindowsPath);
        if (OperatingSystem.IsWindows())
        {
            var folder = Path.GetDirectoryName(rdc)!;
            Write(MessageKind.Success, string.Format(
                paths.OnWindowsPath(rdc) == PathChange.Changed ? Resources.Install_AddedToPath : Resources.Install_AlreadyOnPath, folder));
            return true;
        }

        var report = new List<string>();
        if (paths.OnUnixPath(rdc, report) is null)
        {
            Write(MessageKind.Error, string.Format(Resources.Install_LinkTaken, paths.Link));
            return false;
        }

        foreach (var line in report)
        {
            Write(MessageKind.Success, line);
        }

        return true;
    }

    // the current version's rdc, where its rdcore.json names it: the environment host is rdc, at the root.
    private static string RdcOf(DeployedPlatform platform)
    {
        var named = RDCoreLanguageServerLaunch.ReadManifest(platform.Root).HostService;
        var host = string.IsNullOrWhiteSpace(named) ? "rdc" : named;
        var path = Path.GetFullPath(Path.Combine(platform.Root, host.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar)));
        return OperatingSystem.IsWindows() || File.Exists(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path : path[..^4];
    }

    private void Write(MessageKind kind, string body)
        => writer.WriteMessage(new ConsoleMessageBuilder()
            .WithKind(kind)
            .WithTitle(Resources.Install_Title)
            .WithMessageBody(body));
}
