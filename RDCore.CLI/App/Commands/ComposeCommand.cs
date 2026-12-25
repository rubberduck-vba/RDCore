using CommandLine;
using Microsoft.Extensions.Logging;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Build;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.Runtime.Composer;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Platform;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using System.Globalization;
using System.IO.Abstractions;

namespace RDCore.CLI.App.Commands;

internal sealed class ComposeCommandOptions
{
    [Value(0, MetaName = "path", Required = false, HelpText = nameof(Resources.Compose_PathHelp), ResourceType = typeof(Resources))]
    public string? Path { get; set; }

    [Option('o', "output", Required = false, HelpText = nameof(Resources.Compose_OutputHelp), ResourceType = typeof(Resources))]
    public string? Output { get; set; }

    [Option('c', "configuration", Required = false, Default = VBBuildConfiguration.Debug, HelpText = nameof(Resources.Compose_ConfigurationHelp),
        ResourceType = typeof(Resources))]
    public VBBuildConfiguration Configuration { get; set; }
}

// rdc compose [path]: the workspace composed as a host composes it from its files, written for a host that has no parser (RDCore.Runtime.Hosting), with
// the descriptions of the libraries its project references in the Symbols folder beside it, where the host reads them. The composition names those of
// them that the platform's extensions provide (extensions), whose code the host that loads it gives.
internal sealed class ComposeCommand(
    IConsoleMessageWriter writer, IFileSystem fileSystem, BenchRunner runner, ILibrarySource libraries, ILoggerFactory loggers, ExtensionLibraries extensions)
    : CliCommand<ComposeCommandOptions>
{
    public override string Name => CommandNames.ComposeCommand.Name;
    public override IReadOnlyList<string> Aliases => [CommandNames.ComposeCommand.Alias];
    public override string Summary => Resources.Compose_Summary;
    public override bool RunsPrograms => true;

    protected override async Task<int> ExecuteAsync(ComposeCommandOptions options, CancellationToken token)
    {
        var composition = new ProgramCompositionOptions
        {
            Environment = runner.Environment with { Configuration = options.Configuration },
            Workspace = runner.Workspace,
            Loggers = loggers,
            ExtensionLibraries = extensions.Factories,
        };
        ProgramCompositionImage image;
        IReadOnlyList<LibraryDescription> referenced;
        string name;
        try
        {
            var composed = await ProgramComposer.ComposeImageAsync(
                options.Path ?? fileSystem.Directory.GetCurrentDirectory(), composition, token, fileSystem, libraries);
            await composed.Loaded.DisposeAsync();
            (image, referenced, name) = (composed.Image, composed.Libraries, composed.ProgramName);
        }
        catch (ProgramCompositionException exception)
        {
            // nothing of the project runs while a module of it does not load (RD-VBAL §2.6.1): no composition is written of it.
            foreach (var problem in exception.Problems)
            {
                writer.Error(problem);
            }

            return 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            writer.Error(exception.Message);
            return 1;
        }

        var root = image.Root.IsFile ? image.Root.LocalPath : fileSystem.Directory.GetCurrentDirectory();
        var own = fileSystem.Path.Combine("bin", options.Configuration.ToString());
        if (options.Output is null
            && (ProgramOutput.RefusalOfName(name, "--output") ?? ProgramOutput.RefusalOfFolder(fileSystem, root, own)) is { } refused)
        {
            writer.Error(refused);
            return 1;
        }

        var file = fileSystem.Path.GetFullPath(options.Output ?? fileSystem.Path.Combine(root, own, name + ProgramCompositionImage.Extension));
        var folder = fileSystem.Path.GetDirectoryName(file)!;
        _ = fileSystem.Directory.CreateDirectory(folder);
        await fileSystem.File.WriteAllTextAsync(file, image.ToJson(), token);
        ProgramOutput.WriteLibraries(fileSystem, fileSystem.Path.Combine(folder, PlatformEnvironment.SymbolsDirectory), referenced);

        writer.Message(MessageKind.Success, null, string.Format(CultureInfo.CurrentCulture, Resources.Compose_Written, name, file));
        return 0;
    }
}
