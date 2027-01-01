using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.Symbols;

namespace RDCore.LanguageServer.Refactoring;

/// <summary>
/// The projects of the workspace as the editor's requests last composed them (<see cref="RenameService.ComposeAsync"/>), for as long as nothing they are made
/// of is another: a lens, a hover or a rename that no change came before reads no module again.
/// </summary>
/// <remarks>
/// Each is kept with its composition in the <see cref="WorkspaceCompositionCache"/>, and let go of with it: it holds the trees and symbols of a whole project.
/// </remarks>
internal sealed class KeptProjects(
    IWorkspaceDocumentService documents, IParsingClientService parsing, OpenFormDocuments openForms, IWorkspaceProjects projects, WorkspaceCompositionCache compositions)
{
    /// <summary>
    /// The workspace as it is now. It is asked for <em>before</em> the documents are read, as the count of a <see cref="Workspace.CountedMap{TKey, TValue}"/>
    /// is: a change made meanwhile is then another state to the next request.
    /// </summary>
    public WorkspaceState Now()
        => new(compositions, (documents.Changes, parsing.Changes, openForms.Changes, documents.WorkspaceRoot), projects.Projects);
}

/// <summary>
/// The workspace in one state, which is all that its projects are composed of: the documents, their parses, the text of the forms' open documents, and the
/// project files. A project file is another object once it changed: its name, its references, its conditional compilation constants or the files it lists.
/// </summary>
internal sealed class WorkspaceState(
    WorkspaceCompositionCache compositions, (long Documents, long Parses, long Forms, string WorkspaceRoot) counts, IReadOnlyList<WorkspaceProject> projects)
{
    private sealed record class Kept(WorkspaceState State, RenameWorkspace.ProjectPart Part);

    /// <summary>
    /// The project of a folder as it was composed in this state; <see langword="null"/> when it was not, or is no longer kept.
    /// </summary>
    public RenameWorkspace.ProjectPart? ProjectAt(string root) => compositions.Find<Kept>(kept => kept.Part.Root == root && kept.State.IsThatOf(this))?.Part;

    /// <summary>
    /// Keeps a project that was composed in this state.
    /// </summary>
    public void Keep(RenameWorkspace.ProjectPart part)
    {
        if (part.Composed is { } composed)
        {
            compositions.KeepWith(composed.Composition, new Kept(this, part));
        }
    }

    private bool IsThatOf(WorkspaceState other) => _counts == other._counts && _projects.SequenceEqual(other._projects, ReferenceEqualityComparer.Instance);

    private readonly (long Documents, long Parses, long Forms, string WorkspaceRoot) _counts = counts;
    private readonly IReadOnlyList<WorkspaceProject> _projects = projects;
}
