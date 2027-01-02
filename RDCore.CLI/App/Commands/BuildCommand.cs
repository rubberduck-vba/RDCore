using CommandLine;
using Microsoft.Extensions.Options;
using RDCore.CLI.App.Bench;
using RDCore.CLI.App.Build;
using RDCore.Runtime.Composer;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Support.Build;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Extensibility.Libraries;
using RDCore.SDK.Platform;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;
using System.IO.Abstractions;
using System.Reflection;
using System.Text;

namespace RDCore.CLI.App.Commands;

internal sealed class BuildCommandOptions
{
    [Value(0, MetaName = "path", Required = false, HelpText = nameof(Resources.Build_PathHelp), ResourceType = typeof(Resources))]
    public string? Path { get; set; }

    [Option('o', "output", Required = false, HelpText = nameof(Resources.Build_OutputHelp), ResourceType = typeof(Resources))]
    public string? Output { get; set; }

    [Option('n', "name", Required = false, HelpText = nameof(Resources.Build_NameHelp), ResourceType = typeof(Resources))]
    public string? Name { get; set; }

    [Option('c', "configuration", Required = false, Default = VBBuildConfiguration.Debug, HelpText = nameof(Resources.Build_ConfigurationHelp),
        ResourceType = typeof(Resources))]
    public VBBuildConfiguration Configuration { get; set; }

    [Option('r', "runtime", Required = false, HelpText = nameof(Resources.Build_RuntimeHelp), ResourceType = typeof(Resources))]
    public string? Runtime { get; set; }
}

// rdc build [path]: the workspace loaded as rdc bench loads it, each procedure compiled as its first call would compile it, and the load itself kept in the
// assembly, which the program replays when it runs: a built program runs with no parser. The libraries of the platform's extensions (extensions) that the
// project references run in the program as they run in the platform: their extensions' folders, under the platform's (platform, platformSettings), are
// copied into the program's, which the program loads them from.
internal sealed class BuildCommand(IConsoleMessageWriter writer, IFileSystem fileSystem, IProjectFileLoader projects, BenchRunner runner,
    IOptions<AppOptions> settings, ExtensionLibraries extensions, IPlatformEnvironment platform, IOptions<SdkAppOptions> platformSettings,
    ProgramOutput? output = null, Func<string, string?>? hosts = null) : CliCommand<BuildCommandOptions>
{
    private ProgramOutput Output
        => output
            ?? new ProgramOutput(fileSystem, ProgramOutput.RuntimeFolderOf(fileSystem, AppContext.BaseDirectory), AppContext.BaseDirectory);

    public override string Name => CommandNames.BuildCommand.Name;
    public override IReadOnlyList<string> Aliases => [CommandNames.BuildCommand.Alias];
    public override string Summary => Resources.Build_Summary;
    public override bool RunsPrograms => true;

    protected override async Task<int> ExecuteAsync(BuildCommandOptions options, CancellationToken token)
    {
        var (workspace, failure) = await ProgramWorkspace.TryLoadAsync(fileSystem, projects, options.Path ?? fileSystem.Directory.GetCurrentDirectory(), token,
            runner.Environment.AnsiCodePage, inItsProject: true, runner.Workspace);
        if (workspace is null)
        {
            writer.Error(failure!);
            return 1;
        }

        if (options.Name is null && ProgramOutput.RefusalOfName(workspace.ProgramName, "--name") is { } unnamed)
        {
            writer.Error(unnamed);
            return 1;
        }

        var name = options.Name ?? workspace.ProgramName;
        if (string.IsNullOrWhiteSpace(name) || Output.IsTaken(name))
        {
            writer.Error(string.Format(CultureInfo.CurrentCulture, Resources.Build_NameTaken, name));
            return 1;
        }

        var runtime = options.Runtime ?? AppHost.CurrentRuntime;
        var own = fileSystem.Path.Combine("bin", options.Configuration.ToString(), runtime);
        if (options.Output is null && ProgramOutput.RefusalOfFolder(fileSystem, workspace.Root, own) is { } elsewhere)
        {
            writer.Error(elsewhere);
            return 1;
        }

        var profile = runner.Environment with { Configuration = options.Configuration };
        var builder = new ProgramAssemblyBuilder(new AssemblyName(name));
        foreach (var module in workspace.Modules)
        {
            // the address each module is parsed with: what its instructions say they are written in.
            builder.AddSource(workspace.DocumentOf(module), module.Source);
        }

        var built = await runner.BuildAsync(workspace, builder, profile, token);
        using var session = built.Provider;

        // nothing of the project runs while a module of it does not load (RD-VBAL 2.6.1): neither does a program built of it.
        if (built.Problems.Count > 0)
        {
            foreach (var problem in built.Problems)
            {
                writer.Error(problem);
            }

            return 1;
        }

        if (ProgramRunner.EntryPointOf(built.Provider.Session, built.Modules, workspace.Project.Build, out var refusal, workspace.Given?.Name)
            is not { } entryPoint)
        {
            writer.Error(refusal!);
            return 1;
        }

        // the program carries the pictures its forms name by the path of their files: it is not built without one of them.
        var pictures = ProgramPictures.Of(fileSystem, built.Provider.Image, out var missing);
        if (missing.Count > 0)
        {
            foreach (var problem in missing)
            {
                writer.Error(problem);
            }

            return 1;
        }

        var loaded = extensions.Factories;
        var called = ProgramServices.ExtensionLibrariesOf(built.Libraries, loaded);
        string[] copied = [.. loaded.Where(extension => called.Contains(extension.Library.Name, StringComparer.OrdinalIgnoreCase))
            .Select(extension => extension.Extension).Distinct(StringComparer.OrdinalIgnoreCase)];
        builder.DefineEntryPoint(typeof(BuiltProgram).GetMethod(nameof(BuiltProgram.Run))!);
        var image = new BuiltProgramImage(workspace.Project, workspace.RootUri, BuiltEnvironment.Of(built.Environment), entryPoint.Module,
            entryPoint.Procedure.Name, built.Definitions, workspace.BuiltModules, NativeDialogs: settings.Value.NativeDialogs)
        {
            ReferencedProjects = built.Provider.Composed?.ReferencedProjects ?? [],
            Extensions = copied,
            ExtensionLibraries = called,
            Pictures = pictures,
        };
        builder.AddResource(BuiltProgramImage.ResourceName, Encoding.UTF8.GetBytes(PlatformJson.Serialize(image)));

        using var assembly = new MemoryStream();
        using var pdb = new MemoryStream();
        builder.Save(assembly, pdb, $"{name}.pdb");
        var folder = options.Output ?? fileSystem.Path.Combine(workspace.Root, own);
        var (executable, lacking) = Output.Write(folder, name, assembly.ToArray(), pdb.ToArray(), (hosts ?? (rid => AppHost.Find(rid)))(runtime), runtime,
            built.Libraries, hostsForms: built.Provider.Image.Forms.Values.Any(form => form.HasVisualBasic6FormModel));

        // the program's folder is its platform root, and its extensions folder is where a platform's is by default.
        var installed = copied.Length == 0
            ? string.Empty
            : platform.Resolve(platformSettings.Value.Platform.Extensions.Path);
        Output.WriteExtensions(fileSystem.Path.Combine(folder, new SdkAppOptions().Platform.Extensions.Path), installed, copied);

        if (executable is null)
        {
            writer.Message(MessageKind.Warning, null, string.Format(CultureInfo.CurrentCulture, Resources.Build_NoAppHost, runtime, $"{name}.dll"));
        }

        if (lacking.Count > 0)
        {
            writer.Message(MessageKind.Warning, null, string.Format(CultureInfo.CurrentCulture, Resources.Build_NoticesLacking, string.Join(", ", lacking)));
        }

        writer.Message(MessageKind.Success, null, string.Format(CultureInfo.CurrentCulture, Resources.Build_Built, name, folder));
        writer.Message(MessageKind.Information, null, string.Format(CultureInfo.CurrentCulture, Resources.Compilation_Count,
            built.Procedures.Count(procedure => procedure.Compilation.IsCompiled), built.Procedures.Count));
        return 0;
    }
}
