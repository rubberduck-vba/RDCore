using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using System.Collections.Immutable;

namespace RDCore.Runtime.LanguageCore.Symbols;

// MS-VBAL §4.1: a project's references are its own. A session that holds the projects its project references holds the libraries each of them references,
// and the project symbol of each library says which of those projects reference it, at what precedence (ReferencedBy): the code of a project sees the names
// of a library its own project references, ranked by its own references' order, and none of a library only another project references.
// A library whose project symbol says nothing of it is seen by every project, at the session's precedence, as in a session of one project.
public static class LibraryReferences
{
    // the projects that reference the library, by name, each with the precedence it gives the library (ReferencedLibraries.Priorities); the session's own
    // project is SessionProject.
    public static readonly SymbolProperty<ImmutableDictionary<string, int>> ReferencedBy = new($"RDCore.{nameof(ReferencedBy)}");

    // the name the session's own project goes by in ReferencedBy: its code is tagged with no library (SymbolProperties.Library).
    public const string SessionProject = "";

    // the precedence of a library that is loaded, and that a project's own references do not give one: it comes after every library they do.
    public const int NoPrecedence = int.MaxValue;

    // the project symbol of a library, saying which projects reference it.
    public static VBProjectSymbol Tagged(VBProjectSymbol library, ImmutableDictionary<string, int> referencedBy)
        => (VBProjectSymbol)library.With(ReferencedBy, referencedBy);
}
