using CommandLine;
using OmniSharp.Extensions.LanguageServer.Protocol;
using RDCore.CLI.App.Bench;
using RDCore.CLI.ConsoleIO;
using RDCore.CLI.ConsoleIO.Model;
using RDCore.Runtime.Composer;
using RDCore.SDK.Client;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;
using System.Globalization;
using System.IO.Abstractions;

namespace RDCore.CLI.App.Commands;

/// <summary>
/// The parsed <c>port</c> verb arguments.
/// </summary>
internal sealed class PortCommandOptions
{
    [Value(0, MetaName = "path", Required = true, HelpText = nameof(Resources.Port_PathHelp), ResourceType = typeof(Resources))]
    public string Path { get; set; } = string.Empty;

    [Option("unit", HelpText = nameof(Resources.Port_UnitHelp), ResourceType = typeof(Resources))]
    public string? Unit { get; set; }
}

/// <summary>
/// <c>rdc port &lt;path&gt;</c>: ports a form, or each form of a project in a folder, to RDForms (<see cref="FormPorter"/>), and writes what the port says.
/// </summary>
/// <remarks>
/// The project is bound as <c>rdc build</c> binds it, with nothing loaded or run. Each form is ported whole or not at all, with its entry in the project
/// files that list it, and one that is refused does not keep the next from being ported. The code is written for the unit of <c>VB.Screen</c> in the project
/// (<see cref="FormPortUnit"/>), which <c>--unit</c> chooses for a Visual Basic 6.0 project that has no RDForms form yet.
/// </remarks>
internal sealed class PortCommand(
    IConsoleMessageWriter writer, IFileSystem fileSystem, IProjectFileLoader projects, IProjectFileWriter projectWriter, BenchRunner runner)
    : CliCommand<PortCommandOptions>
{
    private const string FormExtension = ".frm";

    public override string Name => CommandNames.PortCommand.Name;
    public override IReadOnlyList<string> Aliases => [CommandNames.PortCommand.Alias];
    public override string Summary => Resources.Port_Summary;

    private static string Title => Resources.Port_Title;

    protected override async Task<int> ExecuteAsync(PortCommandOptions options, CancellationToken token)
    {
        ProjectScreenUnit? unit = options.Unit?.ToUpperInvariant() switch
        {
            "TWIPS" => ProjectScreenUnit.Twips,
            "PIXELS" => ProjectScreenUnit.Pixels,
            _ => null,
        };
        if (unit is null && options.Unit is { } unknown)
        {
            return Failed(string.Format(CultureInfo.CurrentCulture, Resources.Port_UnknownUnit, unknown));
        }

        var given = fileSystem.Path.GetFullPath(options.Path);

        // a file named by itself is checked before the file system is asked whether it is there: that asks the machine it leads to.
        if (IsProjectFile(given) || string.Equals(fileSystem.Path.GetExtension(given), FormExtension, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                ProjectFilePaths.ThrowIfRefused(fileSystem, fileSystem.Path.GetDirectoryName(given) ?? given, fileSystem.Path.GetFileName(given));
            }
            catch (ProjectFileRefusedException refused)
            {
                return Failed(refused.Message);
            }
        }

        var (folder, file) = fileSystem.Directory.Exists(given) ? (given, null)
            : IsProjectFile(given) ? (fileSystem.Path.GetDirectoryName(given)!, null)
            : (fileSystem.Path.GetDirectoryName(given)!, given);
        if (!fileSystem.File.Exists(given) && !fileSystem.Directory.Exists(given))
        {
            return Failed(string.Format(CultureInfo.CurrentCulture, Resources.Port_NotFound, options.Path));
        }

        var (workspace, failure) = await LoadAsync(ProjectFolderOf(folder), token);
        if (workspace is null)
        {
            return Failed(failure!);
        }

        var forms = workspace.Modules.Where(module => IsGiven(workspace.DocumentOf(module).LocalPath, folder, file)).ToList();
        if (forms.Count == 0)
        {
            return Failed(string.Format(CultureInfo.CurrentCulture, file is null ? Resources.Port_NoForm : Resources.Port_NotAModule, given, workspace.Root));
        }

        // the unit is refused before the first form, so that nothing is ported.
        if (FormPortUnit.Choose(workspace.Project, runner.Environment.Language, unit) is null)
        {
            var refusal = unit == ProjectScreenUnit.Twips ? Resources.Port_UnitIsPixels : Resources.Port_UnitIsTwips;
            return Failed(string.Format(CultureInfo.CurrentCulture, refusal, workspace.Project.Name));
        }

        var ported = 0;
        var warnings = new List<RefactorNotice>();
        foreach (var path in forms.Select(form => workspace.DocumentOf(form).LocalPath).ToList())
        {
            // each form is bound in the project as the port of the one before left it: a port changes other modules too.
            ported += await PortAsync(workspace.Root, path, unit, warnings, token) ? 1 : 0;
        }

        // the port of a form can move the lines a warning of the one before is about: what has a line is written once they all are where they stay.
        foreach (var warning in warnings.Where(FormPortText.HasALine))
        {
            writer.Message(MessageKind.Warning, Title, FormPortText.Placed(warning));
        }

        writer.Message(MessageKind.Information, Title, string.Format(CultureInfo.CurrentCulture, Resources.Port_Done, ported, forms.Count, warnings.Count));
        return ported == forms.Count ? 0 : 1;
    }

    // ports a form, and adds what it warns about to warnings, whose lines are then those of the files as the port leaves them.
    private async Task<bool> PortAsync(string root, string path, ProjectScreenUnit? asked, List<RefactorNotice> warnings, CancellationToken token)
    {
        var (workspace, failure) = await LoadAsync(root, token);
        if (workspace is null)
        {
            Failed(failure!);
            return false;
        }

        var (composed, problems) = runner.Compose(workspace);
        if (problems.Count > 0)
        {
            foreach (var problem in problems)
            {
                Failed(problem);
            }

            return false;
        }

        var language = runner.Environment.Language;
        var unit = FormPortUnit.Of(FormPortUnit.Choose(workspace.Project, language, asked) ?? workspace.Project, language);
        var form = workspace.Modules.First(module => WorkspacePaths.Same(workspace.DocumentOf(module).LocalPath, path));
        var port = FormPorter.Port(
            new FormPortRequest(SymbolUri.Module(workspace.RootUri, form.Name), workspace.DocumentOf(form), form.Source, Unsaved: false,
                uri => FormPorter.IsTaken(fileSystem, uri.LocalPath),
                form.Companion.IsEmpty ? null : form.Companion.ToArray(), form.CompanionProblem, unit, runner.Environment.AnsiCodePage),
            composed.Composition, composed.Own);
        if ((port.Refusal?.Message ?? await ApplyAsync(workspace, path, port, asked, unit.Unit, token)) is { } refused)
        {
            Failed(refused);
            return false;
        }

        writer.Message(MessageKind.Success, Title, string.Format(CultureInfo.CurrentCulture, Resources.Port_Ported, form.RelativePath));
        foreach (var note in port.Notes)
        {
            writer.Message(MessageKind.Information, Title, note.Message);
        }

        // an earlier form's port may have warned about this one's code, which was a .frm then.
        var left = warnings.Select(warning => FormPortText.HasALine(warning) ? port.After(warning) : warning).OfType<RefactorNotice>().ToList();
        warnings.Clear();
        warnings.AddRange(left);
        foreach (var finding in port.Findings)
        {
            if (!FormPortText.HasALine(finding))
            {
                writer.Message(MessageKind.Warning, Title, finding.Message);
                warnings.Add(finding);
            }
            // each form is ported against the whole project, and finds the same line of another module again.
            else if (!warnings.Any(warning => FormPortText.HasALine(warning) && FormPortText.Placed(warning) == FormPortText.Placed(finding)
                && WorkspacePaths.Same(warning.Location!.Value.Uri.LocalPath, finding.Location!.Value.Uri.LocalPath)))
            {
                warnings.Add(finding);
            }
        }

        return true;
    }

    private Task<(ProgramWorkspace? Workspace, string? Failure)> LoadAsync(string folder, CancellationToken token)
        => ProgramWorkspace.TryLoadAsync(fileSystem, projects, folder, token, runner.Environment.AnsiCodePage, inItsProject: false, runner.Workspace);

    private int Failed(string message)
    {
        writer.Message(MessageKind.Error, Title, message);
        return 1;
    }

    private bool IsProjectFile(string path)
        => string.Equals(fileSystem.Path.GetFileName(path), ProjectFile.FileName, StringComparison.OrdinalIgnoreCase) || IsVbp(path);

    private bool IsVbp(string path) => string.Equals(fileSystem.Path.GetExtension(path), ".vbp", StringComparison.OrdinalIgnoreCase);

    // the folder of the project a form is in: the nearest one, from its own up, that has a project file; its own when none has.
    private string ProjectFolderOf(string folder)
    {
        for (var at = folder; at is not null; at = fileSystem.Path.GetDirectoryName(at))
        {
            if (projects.TryLocate(at, out _) || fileSystem.Directory.EnumerateFiles(at).Any(IsVbp))
            {
                return at;
            }
        }

        return folder;
    }

    // the module is the file that was named, or a form in the folder that was.
    private bool IsGiven(string path, string folder, string? file)
        => file is not null
            ? WorkspacePaths.Same(path, file)
            : string.Equals(fileSystem.Path.GetExtension(path), FormExtension, StringComparison.OrdinalIgnoreCase)
                && fileSystem.Path.GetRelativePath(folder, path) is var relative && !WorkspacePaths.Climbs(relative) && !fileSystem.Path.IsPathRooted(relative);

    // the project files that list the form, then the port's edit, which is made whole or not at all; the project files are put back when it is not. Why it
    // was not made, or null.
    private async Task<string?> ApplyAsync(
        ProgramWorkspace workspace, string form, FormPort port, ProjectScreenUnit? asked, ProjectScreenUnit unit, CancellationToken token)
    {
        var deleted = port.Edit.DocumentChanges!.Where(change => change.IsDeleteFile).Select(change => change.DeleteFile!.Uri.GetFileSystemPath()).ToArray();
        var before = new List<(string Path, byte[]? Content)>();
        var applied = false;
        try
        {
            // the one text of the form is right in each project that lists it where they all have one unit.
            var language = runner.Environment.Language;
            var listing = (await ProjectsAsync(workspace, form, token)).Select(each => (each.Folder, each.Project,
                Chosen: FormPortUnit.Choose(each.Project.ProjectInfo, language, asked))).ToList();
            if (listing.FirstOrDefault(each => each.Chosen is null || FormPortUnit.Of(each.Chosen, language).Unit != unit) is { Project: { } other })
            {
                return string.Format(CultureInfo.CurrentCulture, Resources.Port_UnitOfAnotherProject, other.ProjectInfo.Name);
            }

            foreach (var (folder, project, chosen) in listing)
            {
                var path = fileSystem.Path.Combine(folder, ProjectFile.FileName);
                before.Add((path, fileSystem.File.Exists(path) ? await fileSystem.File.ReadAllBytesAsync(path, token) : null));
                await projectWriter.SaveAsync(project with
                {
                    ProjectInfo = project.ProjectInfo with
                    {
                        ScreenUnit = chosen!.ScreenUnit,
                        Modules = [.. project.ProjectInfo.Modules.Select(module => IsAt(folder, module, form)
                            ? module with { RelativeUri = FormDesigner.RDFormsModuleOf(FormDesigner.RDFormsDocumentOf(module.RelativeUri)) }
                            : module)],
                        OtherFiles = [.. project.ProjectInfo.OtherFiles.Where(other => !deleted.Any(path => IsAt(folder, other, path)))],
                    },
                }, token);
            }

            var result = await new WorkspaceEditFiles(fileSystem, runner.Environment.AnsiCodePage).ApplyAsync(port.Edit, _ => null, token);
            applied = result.Applied;
            return result.FailureReason;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return exception.Message;
        }
        finally
        {
            if (!applied)
            {
                before.ForEach(file => PutBack(file.Path, file.Content));
            }
        }
    }

    // the project of the form, and each other project of the workspace that lists its file (RD-VBAL §2.2.3).
    private async Task<IReadOnlyList<(string Folder, ProjectFile Project)>> ProjectsAsync(ProgramWorkspace workspace, string form, CancellationToken token)
    {
        var listing = new List<(string Folder, ProjectFile Project)>
        {
            (workspace.Root, await projects.LoadOrSynthesizeAsync(workspace.Root, SupportedLanguages.RDVBA, token)),
        };
        foreach (var other in WorkspaceFolderList.Read(fileSystem, workspace.Root)?.Folders ?? [])
        {
            if (!WorkspacePaths.Same(other.Path, workspace.Root) && await projects.LoadIfReadableAsync(other.Path, token) is { } project
                && project.ProjectInfo.Modules.Any(module => IsAt(other.Path, module, form)))
            {
                listing.Add((other.Path, project));
            }
        }

        return listing;
    }

    // a listed path that leads to another machine is none of the files that are ported, and is not resolved.
    private bool IsAt(string folder, RDCoreFile listed, string path)
        => !ProjectFilePaths.LeavesTheMachine(fileSystem, folder, listed.RelativeUri)
            && WorkspacePaths.Same(fileSystem.Path.Combine(folder, listed.RelativeUri), path);

    private void PutBack(string path, byte[]? content)
    {
        if (content is null)
        {
            fileSystem.File.Delete(path);
        }
        else if (!fileSystem.File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
        {
            fileSystem.File.WriteAllBytes(path, content);
        }
    }
}
