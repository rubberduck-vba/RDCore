using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.2.4.2, §5.3.1.9: the classes of a scope tree that implement each class, each Implements name bound as ImplementedInterfaceResolution binds it.
// read once for a tree: it is asked about for every Set of every late-bound access.
internal static class Implementers
{
    private static readonly ConditionalWeakTable<ScopeTree, ILookup<SemanticId, SemanticId>> Trees = new();

    public static IEnumerable<SemanticId> Of(ScopeTree tree, ISymbolResolver resolver, SemanticId classModule)
        => Trees.GetValue(tree, each => each.Global.Declarations.OfType<VBClassModuleSymbol>()
            .SelectMany(module => module.ImplementedInterfaceNames
                .Select(name => VBProjectSymbol.ResolveWrittenType(resolver, name, module.Uri).Symbol)
                .OfType<VBClassModuleSymbol>()
                .Where(implemented => implemented.SemanticId != module.SemanticId)
                .Select(implemented => (Implemented: implemented.SemanticId, Implementer: module.SemanticId)))
            .Distinct()
            .ToLookup(pair => pair.Implemented, pair => pair.Implementer))[classModule];
}
