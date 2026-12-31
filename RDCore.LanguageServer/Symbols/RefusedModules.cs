using RDCore.LanguageServer.Parsing;
using RDCore.LanguageServer.Workspace.Services;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Workspace;
using System.Collections.Concurrent;

namespace RDCore.LanguageServer.Symbols;

/// <summary>
/// The errors of the invalid modules of each project (<see cref="ProjectModules.Refused"/>), found once for each state of the workspace: a pull asks for them for
/// every module it analyzes, and finding them reads every module of the project.
/// </summary>
internal sealed class RefusedModules(IWorkspaceDocumentService documents, IParsingClientService parsing)
{
    // what was found, by the root of the project, and the state it was found in. All of it goes when the workspace is in another state, so a project that was
    // closed leaves nothing here.
    private sealed record class Kept(long Documents, long Parses)
    {
        public ConcurrentDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<(string ModuleName, VBCompileErrorInfo Error)>>> ByRoot { get; }
            = new(WorkspacePaths.Comparer);
    }

    private volatile Kept _kept = new(-1, -1);

    /// <summary>
    /// The errors of each invalid module of a project, by the address of the document each error is in; none when every module is valid.
    /// </summary>
    /// <param name="projectRoot">The folder of the project.</param>
    /// <param name="token">A token that cancels the request.</param>
    public IReadOnlyDictionary<string, IReadOnlyList<(string ModuleName, VBCompileErrorInfo Error)>> Of(string projectRoot, CancellationToken token)
    {
        // the state is read before the modules are (CountedMap): one that changes meanwhile is another state to the next request.
        var (changes, parses) = (documents.Changes, parsing.Changes);
        var kept = _kept;
        if (kept.Documents != changes || kept.Parses != parses)
        {
            _kept = kept = new Kept(changes, parses);
        }

        return kept.ByRoot.TryGetValue(projectRoot, out var refused)
            ? refused
            : kept.ByRoot[projectRoot] = ProjectModules.Refused(documents, parsing, projectRoot, token);
    }
}
