using Microsoft.Extensions.Logging;
using RDCore.SDK.Workspace;
using System.IO.Abstractions;

namespace RDCore.Symbols;

// RD-VBAL §2.2.3.2: a reference to a project names the one project of the workspace with that name (ProjectReferences), among the folders the .rdworkspace
// lists (WorkspaceFolderList.Read); with no .rdworkspace, the project is the workspace's only one. A reference to the project itself closes a circle of
// references, and gives no names; a project referenced twice is one. The environment host composes its session with them, rdc loads a program with them,
// and the debug adapter opens its workspace with them.
// A reference names a project of the workspace by its name, and a name two projects have refuses the load (ProjectReferences.Resolve): a project's name is
// its identity among the projects of a workspace, which is what the session tags its names with.
public static class ProjectReferenceTree
{
    // the projects of the workspace that the project at root references, each with the name its reference gives it and its folder. A reference that names no
    // project, or more than one, is said in refused, and gives no project; with no refused to say it in, it refuses them all, naming each. A project file that
    // cannot be read refuses them only when a reference names no project: that file may be the project it names, and the failure says what is wrong with it.
    public static async Task<IReadOnlyList<(string Name, string Root, RDCoreProject Project)>> ReferencedAsync(
        IFileSystem fileSystem, IProjectFileLoader projects, string root, RDCoreProject project, CancellationToken token, ICollection<string>? refused = null)
    {
        if (!project.ProjectReferences.Any())
        {
            return [];
        }

        var workspace = new List<(string Root, RDCoreProject Project)>();
        Exception? unreadable = null;
        foreach (var folder in WorkspaceFolderList.Read(fileSystem, root)?.Folders ?? [])
        {
            if (WorkspacePaths.Same(folder.Path, root))
            {
                workspace.Add((root, project));
            }
            else if (projects.TryLocate(folder.Path, out _))
            {
                try
                {
                    workspace.Add((folder.Path, (await projects.LoadAsync(folder.Path, token)).ProjectInfo));
                }
                catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    unreadable ??= exception;
                }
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
            if (unreadable is not null)
            {
                throw new InvalidDataException(unreadable.Message, unreadable);
            }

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

    // the projects a project references, each with the projects it references in turn: the one walk of a project's references that rdc run, the environment
    // host and the debug adapter make. A project that closes a circle (the ones being read) is left out; a reference of a referenced project that names no
    // project, or more than one, is no refusal of the load: the language server says it. refused: where the project's own references that name none are said;
    // with none, they refuse.
    public static async Task<IReadOnlyList<ReferencedNode>> ReferencedTreeAsync(
        IFileSystem fileSystem, IProjectFileLoader projects, string root, RDCoreProject project, CancellationToken token, ICollection<string>? refused = null,
        IReadOnlyList<string>? reading = null)
    {
        reading = [.. reading ?? [], root];
        var each = new List<ReferencedNode>();
        refused ??= reading.Count > 1 ? new List<string>() : null;
        foreach (var (name, folder, info) in await ReferencedAsync(fileSystem, projects, root, project, token, refused))
        {
            if (!reading.Any(path => WorkspacePaths.Same(path, folder)))
            {
                each.Add(new ReferencedNode(name, folder, info, await ReferencedTreeAsync(fileSystem, projects, folder, info, token, null, reading)));
            }
        }

        return each;
    }

    // the projects the environment host composes its session with, the project at root being the one it was launched against: a reference that names no
    // project, or more than one, and a project file that cannot be read, are logged, and give no project. The session is composed all the same, and the
    // language server says what does not bind. Each project's own references are in the session too, at any depth and each once (ReferencedNode.AtAnyDepth):
    // their code runs, and binds against them.
    public static async Task<IReadOnlyList<ReferencedNode>> OfHostAsync(
        IFileSystem fileSystem, IProjectFileLoader projects, string root, RDCoreProject project, ILogger logger, CancellationToken token = default)
    {
        if (!project.ProjectReferences.Any() || !projects.TryLocate(root, out _))
        {
            return [];
        }

        var refused = new List<string>();
        IReadOnlyList<ReferencedNode> referenced;
        try
        {
            referenced = ReferencedNode.AtAnyDepth(await ReferencedTreeAsync(fileSystem, projects, root, project, token, refused));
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

        return referenced;
    }
}

// a project of the workspace that another references (RD-VBAL §2.2.3.2): its name as the reference gives it, its folder and project file, and the projects it
// references in turn.
public sealed record class ReferencedNode(string Name, string Root, RDCoreProject Project, IReadOnlyList<ReferencedNode> References)
{
    // the projects and the ones they reference in turn, at any depth, each once by name: a project's own references first, then each one's.
    public static IReadOnlyList<ReferencedNode> AtAnyDepth(IReadOnlyList<ReferencedNode> nodes)
    {
        var all = new List<ReferencedNode>();
        Add(nodes);
        return all;

        void Add(IReadOnlyList<ReferencedNode> level)
        {
            foreach (var each in level)
            {
                if (!all.Any(known => string.Equals(known.Name, each.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    all.Add(each);
                }
            }

            foreach (var each in level)
            {
                Add(each.References);
            }
        }
    }
}
