using CommandLine;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.IO.Abstractions;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// The parsed <c>new</c> verb arguments.
/// </summary>
internal sealed class NewWorkspaceOptions
{
    [Value(0, MetaName = "path", Required = true, HelpText = nameof(Resources.NewWorkspace_PathHelp), ResourceType = typeof(Resources))]
    public string Path { get; set; } = string.Empty;

    [Option("name", HelpText = nameof(Resources.NewWorkspace_NameHelp), ResourceType = typeof(Resources))]
    public string? Name { get; set; }

    [Option("empty", HelpText = nameof(Resources.NewWorkspace_EmptyHelp), ResourceType = typeof(Resources))]
    public bool Empty { get; set; }

    [Option("force", HelpText = nameof(Resources.NewWorkspace_ForceHelp), ResourceType = typeof(Resources))]
    public bool Force { get; set; }
}

/// <summary>
/// Scaffolds a <c>.rdproj</c> workspace at the given path. By default it walks the directory and adds
/// every VBA module file as a module and everything else as a project file.
/// </summary>
internal sealed class NewWorkspaceCommand(
    IConsoleMessageWriter writer,
    IFileSystem fileSystem,
    IProjectFileWriter projectWriter) : CliCommand<NewWorkspaceOptions>
{
    // the files of a workspace written in the language are its modules, and the rest are OtherFiles.
    private static readonly SupportedLanguage Language = SupportedLanguages.RDVBA;

    public override string Name => CommandNames.NewWorkspaceCommand.Name;
    public override IReadOnlyList<string> Aliases => [CommandNames.NewWorkspaceCommand.Alias];
    public override string Summary => Resources.NewWorkspace_Summary;

    private const string AssetsFolder = "assets";

    private static string Title => Resources.NewWorkspace_Title;

    protected override async Task<int> ExecuteAsync(NewWorkspaceOptions args, CancellationToken token)
    {
        var root = fileSystem.Path.GetFullPath(args.Path);
        if (fileSystem.File.Exists(root))
        {
            writer.Message(MessageKind.Error, Title, Resources.NewWorkspace_InvalidPath, args.Path);
            return 1;
        }

        fileSystem.Directory.CreateDirectory(root);

        var rdproj = fileSystem.Path.Combine(root, ProjectFile.FileName);
        if (fileSystem.File.Exists(rdproj) && !args.Force)
        {
            writer.Message(MessageKind.Warning, Title, Resources.NewWorkspace_AlreadyExists, root);
            return 0;
        }

        var projectName = string.IsNullOrWhiteSpace(args.Name)
            ? fileSystem.Path.GetFileName(root.TrimEnd('/', '\\'))
            : args.Name.Trim();

        var project = args.Empty ? new RDCoreProject { Name = projectName } : Scan(root, projectName);
        await projectWriter.SaveAsync(new ProjectFile(root, project), token);

        // where the files the project's forms name are recommended to be (Icon="assets/app.ico"), next to its sources.
        fileSystem.Directory.CreateDirectory(fileSystem.Path.Combine(root, AssetsFolder));

        writer.Message(MessageKind.Success, Title,
            string.Format(Resources.NewWorkspace_Created, projectName, rdproj),
            string.Format(Resources.NewWorkspace_Counts, project.Modules.Length, project.OtherFiles.Length));
        return 0;
    }

    private RDCoreProject Scan(string root, string projectName)
    {
        var modules = new List<RDCoreModule>();
        var otherFiles = new List<RDCoreFile>();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in fileSystem.Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = fileSystem.Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative == ProjectFile.FileName || IsIgnored(relative))
            {
                continue;
            }

            if (Language.IsModuleFile(file))
            {
                modules.Add(new RDCoreModule { RelativeUri = relative });
            }
            else
            {
                otherFiles.Add(new RDCoreFile { RelativeUri = relative });
            }

            var folder = fileSystem.Path.GetDirectoryName(relative)?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(folder))
            {
                folders.Add(folder);
            }
        }

        return new RDCoreProject
        {
            Name = projectName,
            Modules = [.. modules.OrderBy(module => module.RelativeUri, StringComparer.OrdinalIgnoreCase)],
            OtherFiles = [.. otherFiles.OrderBy(other => other.RelativeUri, StringComparer.OrdinalIgnoreCase)],
            Folders = [.. folders.OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase)],
            // a UserForm is an MSForms form: the VBA editor adds the reference when a UserForm is inserted. A Visual Basic 6.0 form has no use of it.
            References = modules.Any(module => IsUserForm(fileSystem.Path.Combine(root, module.RelativeUri)))
                ? [new RDCoreReference { Name = "MSForms" }]
                : [],
        };
    }

    // whether the module is a UserForm: the designer its header names, by the platform's rule.
    private bool IsUserForm(string path)
        => FormDesigner.KindOf(fileSystem.File.ReadAllText(path)) == FormDesignerKind.MSForms;

    // skip dot-files and build output.
    private static bool IsIgnored(string relativeUri)
        => relativeUri.Split('/').Any(segment => segment.StartsWith('.') || segment is "bin" or "obj");
}
