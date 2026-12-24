using CommandLine;
using Microsoft.Extensions.Options;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Server.Configuration;
using RDCore.SDK.Workspace;
using System.IO.Abstractions;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// The parsed <c>import</c> verb arguments.
/// </summary>
internal sealed class ImportProjectOptions
{
    [Value(0, MetaName = "path", Required = true, HelpText = nameof(Resources.ImportProject_PathHelp), ResourceType = typeof(Resources))]
    public string Path { get; set; } = string.Empty;

    [Option("force", HelpText = nameof(Resources.ImportProject_ForceHelp), ResourceType = typeof(Resources))]
    public bool Force { get; set; }
}

/// <summary>
/// Makes the <c>.rdproj</c> of a VB6 project (<see cref="VbpProjectImporter"/>), in the folder of its <c>.vbp</c>: what <c>rdcore.importProject</c> does
/// for a client of the language server.
/// </summary>
internal sealed class ImportProjectCommand(
    IConsoleMessageWriter writer,
    IFileSystem fileSystem,
    IProjectFileWriter projectWriter,
    IProjectFileLoader projectLoader,
    ILibrarySource libraries,
    IOptions<SdkAppOptions> options) : CliCommand<ImportProjectOptions>
{
    public override string Name => CommandNames.ImportProjectCommand.Name;
    public override IReadOnlyList<string> Aliases => [CommandNames.ImportProjectCommand.Alias];
    public override string Summary => Resources.ImportProject_Summary;

    private static string Title => Resources.ImportProject_Title;

    protected override async Task<int> ExecuteAsync(ImportProjectOptions args, CancellationToken token)
    {
        var path = fileSystem.Path.GetFullPath(args.Path);
        if (!IsProjectElsewhere(path) && fileSystem.Directory.Exists(path))
        {
            var projects = fileSystem.Directory.EnumerateFiles(path, "*.vbp").Order(StringComparer.OrdinalIgnoreCase).ToList();
            if (projects.Count != 1)
            {
                writer.Message(MessageKind.Error, Title, projects.Count == 0
                    ? string.Format(Resources.ImportProject_NoProject, path)
                    : string.Format(Resources.ImportProject_SeveralProjects, path), string.Join(", ", projects.Select(fileSystem.Path.GetFileName)));
                return 1;
            }

            path = projects[0];
        }

        // the .vbp, and the project file the import would write, are not opened when they lead to another machine.
        var folder = fileSystem.Path.GetDirectoryName(path)!;
        try
        {
            ProjectFilePaths.ThrowIfRefused(fileSystem, folder, fileSystem.Path.GetFileName(path));
            ProjectFilePaths.ThrowIfRefused(fileSystem, folder, ProjectFile.FileName);
        }
        catch (ProjectFileRefusedException refused)
        {
            writer.Message(MessageKind.Error, Title, refused.Message, string.Empty);
            return 1;
        }

        if (!fileSystem.File.Exists(path))
        {
            writer.Message(MessageKind.Error, Title, string.Format(Resources.ImportProject_NotFound, path), string.Empty);
            return 1;
        }

        var rdproj = fileSystem.Path.Combine(folder, ProjectFile.FileName);
        if (fileSystem.File.Exists(rdproj) && !args.Force)
        {
            writer.Message(MessageKind.Warning, Title, Resources.ImportProject_AlreadyExists, folder);
            return 0;
        }

        // VB6 writes its project files in the ANSI code page of the machine.
        var import = VbpProjectImporter.Import(
            ModuleFileText.Decode(await fileSystem.File.ReadAllBytesAsync(path, token), options.Value.Environment.AnsiCodePage).Text,
            fileSystem.Path.GetFileName(path), libraries, folder);

        // what the .vbp does not describe is kept; a project file that cannot be read is replaced whole, as --force says.
        await projectWriter.SaveAsync(import.Into(await projectLoader.LoadIfReadableAsync(folder, token), folder), token);

        foreach (var note in import.Notes)
        {
            writer.Message(MessageKind.Warning, Title, note.ToMessage(), string.Empty);
        }

        writer.Message(MessageKind.Success, Title, string.Format(Resources.ImportProject_Created, import.Project.Name, rdproj),
            string.Format(Resources.ImportProject_Counts, import.Project.Modules.Length, import.Project.References.Length, import.Notes.Count));
        return 0;
    }

    // whether a path names a .vbp that leads to another machine. Whether it is there, or is a folder, is not asked: that asks the machine. Another path is a
    // folder, opened wherever it is: whoever names it chose it.
    private bool IsProjectElsewhere(string path)
        => string.Equals(fileSystem.Path.GetExtension(path), ".vbp", StringComparison.OrdinalIgnoreCase)
            && ProjectFilePaths.LeavesTheMachine(fileSystem, fileSystem.Path.GetDirectoryName(path) ?? path, fileSystem.Path.GetFileName(path));
}
