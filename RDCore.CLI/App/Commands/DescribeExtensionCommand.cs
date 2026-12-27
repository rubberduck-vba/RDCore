using CommandLine;
using Microsoft.Extensions.Options;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Extensibility;
using RDCore.SDK.Server.Configuration;
using System.IO.Abstractions;
using System.Text.Json;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// The parsed <c>describe-ext</c> verb arguments.
/// </summary>
internal sealed class DescribeExtensionOptions
{
    [Value(0, MetaName = "extension", Required = true, HelpText = nameof(Resources.DescribeExtension_ExtensionHelp), ResourceType = typeof(Resources))]
    public string Name { get; set; } = string.Empty;

    [Option("description", HelpText = nameof(Resources.DescribeExtension_DescriptionHelp), ResourceType = typeof(Resources))]
    public string? Description { get; set; }

    [Option("overwrite", HelpText = nameof(Resources.DescribeExtension_OverwriteHelp), ResourceType = typeof(Resources))]
    public bool Overwrite { get; set; }

    [Option("unsafe-dev-mode", Hidden = true, HelpText = nameof(Resources.DescribeExtension_UnsafeDevModeHelp), ResourceType = typeof(Resources))]
    public bool UnsafeDevMode { get; set; }

    [Option("rid", HelpText = nameof(Resources.DescribeExtension_RidHelp), ResourceType = typeof(Resources))]
    public string? RuntimeIdentifier { get; set; }
}

/// <summary>
/// Generates an <c>extension.manifest.json</c> for the extension in the current directory by
/// reflecting the advertised capabilities off its executable. Runs only under
/// <c>--unsafe-dev-mode</c>; invoked per extension by <c>PlatformPublish.ps1</c>.
/// </summary>
internal sealed class DescribeExtensionCommand(
    IConsoleMessageWriter writer,
    IFileSystem fileSystem,
    IOptions<SdkAppOptions> options,
    IExtensionsProvider provider) : CliCommand<DescribeExtensionOptions>
{
    public override string Name => CommandNames.DescribeExtensionCommand.Name;
    public override IReadOnlyList<string> Aliases => [CommandNames.DescribeExtensionCommand.Alias];
    public override string Summary => Resources.DescribeExtension_Summary;

    private static string Title => Resources.DescribeExtension_Title;

    protected override Task<int> ExecuteAsync(DescribeExtensionOptions args, CancellationToken token) => Task.FromResult(Execute(args));

    private int Execute(DescribeExtensionOptions args)
    {
        if (!args.UnsafeDevMode && !options.Value.Server.UnsafeDevMode)
        {
            writer.Message(MessageKind.Error, Title, Resources.DescribeExtension_DevModeRequired, args.Name);
            return 1;
        }

        if (fileSystem.Path.GetFileName(args.Name) != args.Name)
        {
            writer.Message(MessageKind.Error, Title, Resources.Command_InvalidArgs, args.Name);
            return 1;
        }

        var manifestFileName = options.Value.Platform.Extensions.Manifest;
        if (!args.Overwrite && fileSystem.File.Exists(manifestFileName))
        {
            writer.Message(MessageKind.Warning, Title, Resources.DescribeExtension_AlreadyExists, args.Name);
            return 0;
        }

        var description = args.Description ?? Resources.Extension_DefaultDescription;
        if (provider.Describe(args.Name, description, args.RuntimeIdentifier) is not ExtensionInfo info)
        {
            writer.Message(MessageKind.Error, Title, Resources.DescribeExtension_Failed, args.Name);
            return 1;
        }

        // a manifest the platform would not load is not written: what a publish replaces stays described as it was.
        var platformSdk = ExtensionManifestValidationService.SdkVersion;
        if (info.SdkVersion is not { } built || !built.IsCompatibleWith(platformSdk))
        {
            writer.Message(MessageKind.Error, Title, string.Format(Resources.Install_ExtensionIncompatibleSdk, info.Title, info.Version,
                info.SdkVersion?.CompatibleRange ?? "?", platformSdk.CompatibleRange), args.Name);
            return 1;
        }

        var json = JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true });
        fileSystem.File.WriteAllText(manifestFileName, json);

        writer.Message(MessageKind.Success, Title,
            string.Format(Resources.DescribeExtension_Written, manifestFileName),
            string.Join(", ", info.Capabilities.Select(capability => capability.Name)));
        return 0;
    }
}
