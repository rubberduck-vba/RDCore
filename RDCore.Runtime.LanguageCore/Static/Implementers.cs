using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.2.4.2, §5.3.1.9: which classes of the workspace's projects a class of a scope tree is - those it implements, itself or through an interface that
// does. Read once for a tree: it is asked about for every Set of every late-bound access.
internal static class Implementers
{
    private static readonly ConditionalWeakTable<LexicalScope, IReadOnlyDictionary<string, IReadOnlySet<string>>> Closures = new();

    private static readonly ConditionalWeakTable<LexicalScope, ILookup<string, SemanticId>> Implementing = new();

    // each class module of the workspace's projects, by its address, with the addresses of the classes it is: itself, and those it implements, transitively.
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> ClosuresOf(LexicalScope global)
        => Closures.GetValue(global, static scope => Build(scope.Declarations.OfType<VBClassModuleSymbol>()));

    // the classes of the workspace that implement the class, directly or through another interface.
    public static IEnumerable<SemanticId> Of(ScopeTree tree, SemanticId classModule)
        => Implementing.GetValue(tree.Global, static global =>
        {
            var closures = ClosuresOf(global);
            return global.Declarations.OfType<VBClassModuleSymbol>()
                .Where(module => closures.ContainsKey(module.Uri.AbsoluteUri))
                .SelectMany(module => closures[module.Uri.AbsoluteUri]
                    .Where(implemented => !string.Equals(implemented, module.Uri.AbsoluteUri, StringComparison.Ordinal))
                    .Select(implemented => (Implemented: implemented, Implementer: module.SemanticId)))
                .Distinct()
                .ToLookup(pair => pair.Implemented, pair => pair.Implementer, StringComparer.Ordinal);
        })[classModule.Uri.AbsoluteUri];

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> Build(IEnumerable<VBClassModuleSymbol> classModules)
    {
        var declared = classModules.ToList();
        // an interface is read as the scope declares it: what a class implements carries a stale copy of one that implements it back (ImplementedInterfaceResolution).
        var byAddress = declared.GroupBy(each => each.Uri.AbsoluteUri, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var closures = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var classModule in declared.Where(each => !SymbolProperties.IsOfALibraryProject(each)))
        {
            var key = classModule.Uri.AbsoluteUri;
            if (closures.ContainsKey(key))
            {
                continue;
            }

            var closure = new HashSet<string>(StringComparer.Ordinal);
            Add(classModule, closure, byAddress);
            closures[key] = closure;
        }

        return closures;
    }

    // a cycle stops at a class already seen.
    private static void Add(VBClassModuleSymbol classModule, HashSet<string> closure, IReadOnlyDictionary<string, VBClassModuleSymbol> byAddress)
    {
        var address = classModule.Uri.AbsoluteUri;
        if (closure.Add(address))
        {
            foreach (var implemented in byAddress.GetValueOrDefault(address, classModule).ImplementedInterfaces)
            {
                Add(implemented, closure, byAddress);
            }
        }
    }
}
