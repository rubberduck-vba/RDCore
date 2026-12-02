using Microsoft.Extensions.Logging;
using RDCore.SDK.Workspace;
using System.IO.Abstractions;

namespace RDCore.Runtime.Support.Host;

// RD-VBAL §2.2.3.2: a reference to a project names the one project of the workspace with that name (ProjectReferences), among the folders the .rdworkspace
// lists (WorkspaceFolderList.Read); with no .rdworkspace, the project is the workspace's only one. A reference to the project itself closes a circle of
// references, and gives no names; a project referenced twice is one. The environment host composes its session with them, and rdc loads a program with them.
internal static class WorkspaceProjects
{
    // the projects of the workspace that the project at root references, each with the name its reference gives it and its folder. A reference that names no
    // project, or more than one, is said in refused, and gives no project; with no refused to say it in, it refuses them all, naming each.
    public static async Task<IReadOnlyList<(string Name, string Root, RDCoreProject Project)>> ReferencedAsync(
        IFileSystem fileSystem, IProjectFileLoader projects, string root, RDCoreProject project, CancellationToken token, ICollection<string>? refused = null)
    {
        if (!project.ProjectReferences.Any())
        {
            return [];
        }

        var workspace = new List<(string Root, RDCoreProject Project)>();
        foreach (var folder in WorkspaceFolderList.Read(fileSystem, root)?.Folders ?? [])
        {
            if (WorkspacePaths.Same(folder.Path, root))
            {
                workspace.Add((root, project));
            }
            else if (projects.TryLocate(folder.Path, out _))
            {
                workspace.Add((folder.Path, (await projects.LoadAsync(folder.Path, token)).ProjectInfo));
            }
        }

        if (!workspace.Any(each => WorkspacePaths.Same(each.Root, root)))
        {
            workspace.Insert(0, (root, project));
        }

        var resolutions = ProjectReferences.Of(project, [.. workspace.Select(each => each.Project)]);
        var unresolved = resolutions.Where(resolution => !resolution.IsResolved).Select(resolution => resolution.ToMessage(project.Name)).OfType<string>()
            .ToArray();
        if (unresolved.Length > 0)
        {
            if (refused is null)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, unresolved));
            }

            foreach (var message in unresolved)
            {
                refused.Add(message);
            }
        }

        var referenced = new List<(string Name, string Root, RDCoreProject Project)>();
        foreach (var resolution in resolutions.Where(resolution => resolution.IsResolved))
        {
            var (folder, info) = workspace[resolution.Index];
            var again = referenced.Any(each => string.Equals(each.Name, resolution.Reference.Name, StringComparison.OrdinalIgnoreCase));
            if (WorkspacePaths.Same(folder, root) || again)
            {
                continue;
            }

            referenced.Add((resolution.Reference.Name, folder, info));
        }

        return referenced;
    }

    // the projects the environment host composes its session with, the project at root being the one it was launched against: a reference that names no
    // project, or more than one, and a project file that cannot be read, are logged, and give no project. The session is composed all the same, and the
    // language server says what does not bind.
    public static async Task<IReadOnlyList<ReferencedProject>> OfHostAsync(
        IFileSystem fileSystem, IProjectFileLoader projects, string root, RDCoreProject project, ILogger logger, CancellationToken token = default)
    {
        if (!project.ProjectReferences.Any() || !projects.TryLocate(root, out _))
        {
            return [];
        }

        var refused = new List<string>();
        IReadOnlyList<(string Name, string Root, RDCoreProject Project)> referenced;
        try
        {
            referenced = await ReferencedAsync(fileSystem, projects, root, project, token, refused);
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "⚠️ The projects the project references could not be read; the session is composed without them.");
            return [];
        }

        foreach (var message in refused)
        {
            logger.LogWarning("⚠️ {refusal}", message);
        }

        return [.. referenced.Select(each => new ReferencedProject(each.Name, each.Project))];
    }
}
