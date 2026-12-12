using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using System.Collections.Immutable;

namespace RDCore.Runtime.Support.Host;

/// <summary>
/// A project of the workspace that the session's project references (MS-VBAL §4.1), as the session is composed with it: its name as the reference gives
/// it, and its project file, whose references are its own.
/// </summary>
/// <param name="Name">The name the reference gives the project.</param>
/// <param name="Project">The project's <c>.rdproj</c> project structure.</param>
public sealed record class ReferencedProject(string Name, RDCoreProject Project);

// MS-VBAL §4.1: the libraries of a session whose project references other projects of its workspace, each of which binds against its own references. The
// session holds the libraries its own project references and every library a referenced project references; the project symbol of each says which projects
// reference it, at what precedence (LibraryReferences.ReferencedBy), so that the code of each project sees its own project's libraries only.
internal static class ReferencedProjectLibraries
{
    // the libraries of the session (own: its own project's), and their symbols; a library that a referenced project names by a name the session's project
    // references already is the session's library of that name: a session has one library of a name.
    public static (ReferencedLibraries All, ISymbolProvider Symbols) Of(
        ILibrarySource source, RDCoreProject project, ReferencedLibraries own, IReadOnlyList<ReferencedProject> referenced, SupportedLanguage language,
        Uri workspaceRoot, bool is64Bit)
    {
        var seen = new Dictionary<string, ReferencedLibraries>(StringComparer.Ordinal) { [LibraryReferences.SessionProject] = own };
        foreach (var each in referenced)
        {
            seen.TryAdd(each.Name, LibrarySymbolProvider.Load(source, each.Project, language));
        }

        // what the referenced projects load and the session's project does not, in the order they load it: a library a project lists, as it lists it.
        var loaded = own.Libraries.Select(library => library.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<RDCoreReference>();
        foreach (var each in referenced)
        {
            foreach (var library in seen[each.Name].Libraries.Where(library => loaded.Add(library.Name)))
            {
                added.Add(each.Project.References.FirstOrDefault(reference => !reference.IsProject
                    && string.Equals(reference.Name, library.Name, StringComparison.OrdinalIgnoreCase)) ?? new RDCoreReference { Name = library.Name });
            }
        }

        var all = added.Count == 0 ? own : LibrarySymbolProvider.Load(source, project with { References = [.. project.References, .. added] }, language);
        var referencedBy = all.Libraries.ToDictionary(
            library => library.Name,
            library => seen.Where(each => each.Value.Libraries.Any(loadedBy => string.Equals(loadedBy.Name, library.Name, StringComparison.OrdinalIgnoreCase)))
                .ToImmutableDictionary(each => each.Key, each => each.Value.Priorities.GetValueOrDefault(library.Name, LibraryReferences.NoPrecedence),
                    StringComparer.Ordinal),
            StringComparer.OrdinalIgnoreCase);

        var symbols = new LibrarySymbolProvider(workspaceRoot, all, is64Bit).ProvideSymbols()
            .Select(symbol => symbol is VBProjectSymbol library && library.GetProperty(SymbolProperties.Library) is { } name
                && referencedBy.TryGetValue(name, out var by)
                    ? LibraryReferences.Tagged(library, by)
                    : symbol)
            .Concat(ProjectSymbols(project, own, referenced, seen, workspaceRoot))
            .ToArray();
        return (all, new Provided(symbols));
    }

    // MS-VBAL §4.1: the project symbol of each project of the workspace the session holds, saying which projects reference it: the session's own project
    // when its references name it, and each referenced project whose references do. The code of a project sees the names of the projects its own references
    // name, and none of a project only another one references. The session defines the project's modules under the symbol (DefineSymbolsParams.Library).
    private static IEnumerable<Symbol> ProjectSymbols(
        RDCoreProject project, ReferencedLibraries own, IReadOnlyList<ReferencedProject> referenced, Dictionary<string, ReferencedLibraries> seen,
        Uri workspaceRoot)
    {
        (string Name, RDCoreProject Project)[] referencing =
            [(LibraryReferences.SessionProject, project), .. referenced.Select(each => (each.Name, each.Project))];
        foreach (var each in referenced)
        {
            var by = referencing
                .Where(other => !string.Equals(other.Name, each.Name, StringComparison.OrdinalIgnoreCase) && other.Project.References.Any(
                    reference => reference.IsProject && string.Equals(reference.Name, each.Name, StringComparison.OrdinalIgnoreCase)))
                .ToImmutableDictionary(other => other.Name, other => seen[other.Name].Priorities.GetValueOrDefault(each.Name, LibraryReferences.NoPrecedence),
                    StringComparer.Ordinal);
            if (ReferencedProjectSymbols.Defined(workspaceRoot, each.Name, [], own.Priorities.GetValueOrDefault(each.Name, LibraryReferences.NoPrecedence))
                .OfType<VBProjectSymbol>().FirstOrDefault() is { } symbol)
            {
                yield return LibraryReferences.Tagged(symbol, by);
            }
        }
    }

    private sealed class Provided(IReadOnlyList<Symbol> symbols) : ISymbolProvider
    {
        public IEnumerable<Symbol> ProvideSymbols() => symbols;
    }
}
