using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace.Forms;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.2.4.2, §5.3.1.9: which classes of the workspace's projects a class of a scope tree is - those it implements, itself or through an interface that
// does - and which of them an object held as a class may be of. Read once for a tree: it is asked about for every Set of every late-bound access.
internal static class Implementers
{
    private static readonly ConditionalWeakTable<LexicalScope, IReadOnlyDictionary<string, IReadOnlySet<string>>> Closures = new();

    private static readonly ConditionalWeakTable<LexicalScope, ILookup<string, SemanticId>> Implementing = new();

    private static readonly ConditionalWeakTable<ScopeTree, Hosted> HostedClasses = new();

    // the classes of the libraries that the workspace's documents and forms are objects of.
    private sealed record Hosted(ILookup<SemanticId, SemanticId> Documents, IReadOnlyList<(SemanticId Form, IReadOnlySet<string> Members)> Forms);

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

    // the classes of the workspace, other than the class itself, that an object held as the class may be of: those that implement it, and, for a library's
    // class, the document modules of a host's document of it and the forms made with it, which the run takes for it too.
    public static IEnumerable<SemanticId> HeldAs(ScopeTree tree, ISymbolResolver resolver, VBClassModuleSymbol declared)
    {
        var implementers = Of(tree, declared.SemanticId);
        if (!SymbolProperties.IsOfALibraryProject(declared))
        {
            return implementers;
        }

        var hosted = HostedClasses.GetValue(tree, each => HostedIn(each, resolver));
        var members = NamesOfMembers(declared);
        // a form holds no member of the class it is made with but as its own (SymbolBuilder.BuildFormMembers): it has a member of each of their names.
        var forms = declared.Name is "UserForm" or "Form" && members.Count > 0
            ? hosted.Forms.Where(form => members.IsSubsetOf(form.Members)).Select(form => form.Form)
            : [];
        return implementers.Concat(hosted.Documents[declared.SemanticId]).Concat(forms).Distinct();
    }

    private static Hosted HostedIn(ScopeTree tree, ISymbolResolver resolver)
    {
        var own = tree.Global.Declarations.OfType<VBClassModuleSymbol>().Where(module => !SymbolProperties.IsOfALibraryProject(module)).ToList();
        return new(
            own.Select(module => (Host: VBProjectSymbol.ResolveHostClass(resolver, module), Document: module.SemanticId))
                .Where(each => each.Host is not null)
                .ToLookup(each => each.Host!.SemanticId, each => each.Document),
            [.. own.Where(FormObject.IsFormClass).Select(form => (form.SemanticId, (IReadOnlySet<string>)NamesOfMembers(form)))]);
    }

    private static HashSet<string> NamesOfMembers(VBClassModuleSymbol classModule)
        => classModule.Members.Where(member => member is not VBEventMemberSymbol)
            .Select(member => member.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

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
