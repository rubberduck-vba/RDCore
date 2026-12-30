using RDCore.LanguageServer.Services.Workspace;

namespace RDCore.LanguageServer.Workspace.Services;

internal static class WorkspaceProjectsExtensions
{
    /// <summary>
    /// The project whose folder holds a file or a folder: the closest, where the folder of one project is in another's. It is the project a new file there is
    /// a module of.
    /// </summary>
    /// <param name="projects">The projects of the workspace.</param>
    /// <param name="path">The absolute path.</param>
    /// <returns>The project; <see langword="null"/> when the folder of none holds it.</returns>
    public static WorkspaceProject? ClosestTo(this IWorkspaceProjects projects, string path)
        => projects.Projects.Where(project => WorkspaceFolders.Holds(project.Root, path)).MaxBy(project => project.Root.Length);
}
