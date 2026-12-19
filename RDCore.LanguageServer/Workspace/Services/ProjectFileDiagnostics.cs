using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.LanguageServer.Diagnostics;
using RDCore.LanguageServer.Symbols;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Diagnostics;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using IFile = System.IO.Abstractions.IFile;

namespace RDCore.LanguageServer.Workspace.Services;

/// <summary>
/// What is wrong with the projects of the workspace themselves, said of their <c>.rdproj</c>: each project on a circular reference of projects
/// (RDC31001, <see cref="ProjectReferenceCycles"/>), and what the project analyzers of the extensions find of each project
/// (<see cref="IProjectDiagnosticsProviders"/>), a <c>.rdproj</c> that cannot be read (RDC31003, <see cref="IProjectFileService.Unreadable"/>), and each
/// reference of a project to a library that cannot be loaded (RDC31004, <see cref="IReferencedLibraryService.LibrariesOf"/>), on its text in the file.
/// </summary>
internal sealed class ProjectFileDiagnostics(
    IWorkspaceProjects projects, IDiagnosticsPublisher publisher, IDisabledDiagnostics? disabled = null, IProjectDiagnosticsProviders? providers = null,
    IProjectFileService? projectFile = null, IWorkspaceRefresh? refresh = null, IReferencedLibraryService? libraries = null, ILibrarySource? source = null,
    IFile? files = null)
{
    // core diagnostics the language server reports itself, of a project rather than of a module: the core extension's registry of RDC codes names them
    // CircularProjectReference, ProjectFileUnreadable and ProjectReferenceNotLoaded.
    internal static readonly RDCoreDiagnosticCode CircularProjectReference = new(RDCoreDiagnosticCode.CorePrefix, 31001);
    internal static readonly RDCoreDiagnosticCode ProjectFileUnreadable = new(RDCoreDiagnosticCode.CorePrefix, 31003);
    internal static readonly RDCoreDiagnosticCode ProjectReferenceNotLoaded = new(RDCoreDiagnosticCode.CorePrefix, 31004);

    // the most libraries a reference that cannot be loaded is offered to be replaced by.
    private const int MostNearMisses = 3;

    private readonly IFile _files = files ?? new System.IO.Abstractions.FileSystem().File;

    private static readonly DiagnosticFactory Findings = new();

    private readonly SemaphoreSlim _publishing = new(1, 1);
    private HashSet<DocumentUri> _published = [];
    private string? _unreadable;

    /// <summary>
    /// The finding of a <c>.rdproj</c> that cannot be read, with the reader's reason: an error at the place the reader stopped.
    /// </summary>
    /// <param name="unreadable">The project file and why it cannot be read.</param>
    internal static Diagnostic Of(UnreadableProjectFile unreadable)
        => Findings.FromAnalyzerFinding(new AnalyzerFinding(ProjectFileUnreadable, unreadable.Range, DiagnosticSeverity.Error,
            string.Format(WorkspaceMessages.ProjectFileUnreadable, unreadable.Reason)));

    public async Task<IReadOnlyList<(DocumentUri Uri, IReadOnlyList<Diagnostic> Diagnostics)>> CurrentAsync(CancellationToken token)
    {
        var all = projects.Projects.Where(project => project.Project.ProjectInfo is not null).ToList();
        var disabledCodes = disabled?.Codes ?? new HashSet<RDCoreDiagnosticCode>();
        var cycles = ProjectReferenceCycles.Find(all.Select(project => project.Project.ProjectInfo))
            .Where(_ => !disabledCodes.Contains(CircularProjectReference))
            .ToList();

        var found = new List<(DocumentUri, IReadOnlyList<Diagnostic>)>();
        foreach (var project in all)
        {
            // a cycle never goes through a name two projects have, so the name on a path is the project's.
            var name = project.Project.ProjectInfo.Name;
            var file = Path.Combine(project.Root, ProjectFile.FileName);
            var diagnostics = cycles
                .Where(cycle => cycle.Path.Contains(name, StringComparer.OrdinalIgnoreCase))
                .Select(cycle => Findings.FromAnalyzerFinding(new AnalyzerFinding(CircularProjectReference, SourceRange.Empty, DiagnosticSeverity.Error,
                    string.Format(WorkspaceMessages.CircularProjectReference, name, string.Join(" → ", cycle.Path)))))
                .ToList();

            // a project the workspace has no .rdproj of yet (IsSynthesized) has no file to report what the extensions find against, nor a name its user gave.
            if (providers is not null && !project.Project.IsSynthesized)
            {
                var payload = new DiagnoseProjectPayload(new Uri(file), project.Project.ProjectInfo, NameRangeOf(file)) { DisabledCodes = [.. disabledCodes] };
                diagnostics.AddRange(await providers.DiagnoseAsync(payload, token));
            }

            if (libraries is not null && !project.Project.IsSynthesized && !disabledCodes.Contains(ProjectReferenceNotLoaded))
            {
                diagnostics.AddRange(ReferencesNotLoaded(project, file));
            }

            if (diagnostics.Count > 0)
            {
                found.Add((DocumentUri.FromFileSystemPath(file), diagnostics));
            }
        }

        // a file that cannot be read is the one the workspace has as it was, or none: it is said of the file, whatever else is found of the project.
        if (projectFile?.Unreadable is { } unreadable && !disabledCodes.Contains(ProjectFileUnreadable))
        {
            var uri = DocumentUri.FromFileSystemPath(unreadable.Path);
            var own = found.FindIndex(each => each.Item1 == uri);
            found.Add((uri, own < 0 ? [Of(unreadable)] : [Of(unreadable), .. found[own].Item2]));
            if (own >= 0)
            {
                found.RemoveAt(own);
            }
        }

        return found;
    }

    // for a client that does not pull them; a .rdproj that has none now has the ones published before cleared.
    public async Task PublishAsync(CancellationToken token)
    {
        // the findings of every module of the workspace say why they are of a module alone while the file cannot be read: they change as the file does, and
        // a client that pulls them is asked to.
        var unreadable = projectFile?.Unreadable?.Reason;
        if (Interlocked.Exchange(ref _unreadable, unreadable) != unreadable)
        {
            refresh?.Changed();
        }

        if (!publisher.IsEnabled)
        {
            return;
        }

        await _publishing.WaitAsync(token);
        try
        {
            var current = await CurrentAsync(token);
            foreach (var (uri, diagnostics) in current)
            {
                publisher.Publish(uri.ToUri(), version: null, diagnostics);
            }

            var now = current.Select(each => each.Uri).ToHashSet();
            foreach (var gone in _published.Where(uri => !now.Contains(uri)))
            {
                publisher.Clear(gone.ToUri());
            }

            _published = now;
        }
        finally
        {
            _publishing.Release();
        }
    }

    // where the project file writes the project's name, for an analyzer's finding of the name; none when the file cannot be read.
    private SourceRange? NameRangeOf(string file) => ReadText(file) is { } text ? ProjectFile.NameRangeIn(text) : null;

    // the text of the project file; none when there is none, or it cannot be read.
    private string? ReadText(string file)
    {
        try
        {
            return _files.Exists(file) ? _files.ReadAllText(file) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // each library the project references that cannot be loaded, said on the text of its reference in the project file. A library the file does not
    // list (one a form needs, or one a referenced library depends on) has no text to be said on; a second reference of a name is the loaded library's, and is
    // not said. The fixes change the workspace's own project, so only its file has them.
    private List<Diagnostic> ReferencesNotLoaded(WorkspaceProject project, string file)
    {
        var found = new List<Diagnostic>();
        var fixable = projectFile?.Project is { } workspaceProject && WorkspacePaths.Same(workspaceProject.Uri, project.Root);
        // the workspace's own project is the one the service loaded and told the log of already: its libraries, not a second load of them.
        var problems = (fixable ? libraries!.Libraries : libraries!.LibrariesOf(project.Project.ProjectInfo)).Problems
            .Where(problem => problem.Kind != LibraryProblemKind.DuplicateName)
            .DistinctBy(problem => problem.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (problems.Count == 0 || ReadText(file) is not { } text)
        {
            return found;
        }

        foreach (var problem in problems)
        {
            if (ProjectFile.ReferenceRangeIn(text, problem.Name) is not { } range)
            {
                continue;
            }

            found.Add(Findings.FromAnalyzerFinding(new AnalyzerFinding(ProjectReferenceNotLoaded, range, DiagnosticSeverity.Warning,
                string.Format(WorkspaceMessages.ProjectReferenceNotLoaded, problem.Name, problem.Kind))
            {
                Fixes = fixable ? FixesOf(problem, project.Project) : null,
            }));
        }

        return found;
    }

    // the library of a near name when there is one, then the removal of the reference, which is never the fix a client applies without showing it: the
    // library may be one this machine does not have.
    private DiagnosticFixes FixesOf(LibraryProblem problem, ProjectFile project)
    {
        var uses = NearMissesOf(problem, project)
            .Select(name => new ProjectFix
            {
                Title = string.Format(WorkspaceMessages.UseLibrary, name),
                Changes = [ProjectChange.ReplaceReference(problem.Name, name)],
            })
            .ToList();
        var remove = new ProjectFix
        {
            Title = string.Format(WorkspaceMessages.RemoveProjectReference, problem.Name),
            Changes = [ProjectChange.RemoveReference(problem.Name)],
            ChangesBehavior = true,
        };

        return uses.Count == 0
            ? new DiagnosticFixes { Project = remove }
            : new DiagnosticFixes { Project = uses[0], ProjectAlternatives = [.. uses.Skip(1), remove] };
    }

    // the libraries the platform has that the project does not reference, whose names are near the name of a library that was not found, nearest first.
    private IEnumerable<string> NearMissesOf(LibraryProblem problem, ProjectFile project)
    {
        if (source is null || problem.Kind != LibraryProblemKind.NotFound)
        {
            return [];
        }

        var referenced = project.ProjectInfo.References.Select(reference => reference.Name).Append(RDCoreReference.StandardLibraryName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return NearMisses.Of(problem.Name, source.Names.Where(name => !referenced.Contains(name))).Where(IsLoadable).Take(MostNearMisses);
    }

    // whether the platform can describe the library: a library whose description cannot be read is not offered.
    private bool IsLoadable(string name)
    {
        try
        {
            return source!.TryGet(name, out _);
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}
