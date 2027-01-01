using RDCore.SDK.Model;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.StdLib;

namespace RDCore.Runtime.LanguageCore.Services;

// MS-VBAL §4.1, §5.6.10
// which of several namesakes of different projects shadows the others, the lowest rank first: a symbol of no library is the workspace's own and outranks any
// library's; then the standard library's, which comes before every reference (the earlier reference has the higher precedence); then each library by the
// precedence of its reference; and a symbol of a library that carries no precedence comes after every one that does, so that it never ties with the standard
// library or the workspace. The code of a referenced project (ownLibrary) ranks its own project's symbols as the workspace's, and each library by the
// precedence its own project's references give it (ownPriorities), when the session says (LibraryReferences.ReferencedBy).
internal static class ReferencePrecedence
{
    // RD-VBAL §6.5: VB and RDForms each have a Screen, in the project's unit and in pixels. The code of an RDForms form means RDForms', whose lengths are in the unit of the
    // form's own, whichever library is referenced first. Every other name of the two libraries is ranked by the references.
    public static bool IsRDFormsInItsForms(string name) => string.Equals(name, "Screen", StringComparison.OrdinalIgnoreCase);

    // the namesakes that the code of an RDForms form sees: VB's is none of them beside RDForms'.
    public static IEnumerable<Symbol> SeenFromAnRDFormsForm(IEnumerable<Symbol> candidates)
    {
        var namesakes = candidates.ToArray();
        return namesakes.Any(symbol => IsOf("RDForms", symbol)) ? namesakes.Where(symbol => !IsOf("VB", symbol)) : namesakes;
    }

    private static bool IsOf(string library, Symbol symbol)
        => string.Equals(symbol.GetProperty(SymbolProperties.Library), library, StringComparison.OrdinalIgnoreCase);

    public static long RankOf(Symbol symbol, string? ownLibrary = null, IReadOnlyDictionary<string, int>? ownPriorities = null)
        => symbol.GetProperty(SymbolProperties.Library) switch
        {
            null => -1,
            var library when string.Equals(library, ownLibrary, StringComparison.Ordinal) => -1,
            StandardLibrary.LibraryName => 0,
            var library when ownPriorities is not null && ownPriorities.TryGetValue(library, out var own) => own,
            _ => symbol.TryGetProperty(SymbolProperties.LibraryPriority, out var priority) ? priority : long.MaxValue,
        };
}
