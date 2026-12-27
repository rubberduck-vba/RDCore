using System.Collections.Immutable;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Runtime.LanguageCore.Services;

// MS-VBAL §5.2.4.2
// resolved over the whole set, and again on any change: an interface defined later, or edited since, is otherwise a stale snapshot.
// recursive and memoized by Uri: a flat pass leaves Widget Implements IMiddle Implements IBase looking empty from Widget.
// a name that is no class, the class itself, or a repeat is dropped here: ImplementsSemantics reports it.
// MS-VBAL §4.1, §5.6.4, §5.6.10: a name is a type expression of the implementing class, bound by the resolver from that class's own project scope
// (VBProjectSymbol.ResolveWrittenType), the one rule that every use of an Implements name goes through (MemberRoles, ImplementsSemantics): a class of its
// own project first, then of the libraries by their precedence; the code of a referenced project does not see the session's own classes, nor the session
// a referenced project's class that it does not expose (§5.2.4.1.1).
public static class ImplementedInterfaceResolution
{
    public static IReadOnlyDictionary<string, VBClassModuleSymbol> Resolve(IEnumerable<VBClassModuleSymbol> classModules, ISymbolResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        var all = classModules.ToList();

        VBClassModuleSymbol? Named(string written, VBClassModuleSymbol implementing)
            => VBProjectSymbol.ResolveWrittenType(resolver, written, implementing.Uri).Symbol as VBClassModuleSymbol;

        var resolved = new Dictionary<string, VBClassModuleSymbol>(StringComparer.Ordinal);
        var resolving = new HashSet<string>(StringComparer.Ordinal);

        VBClassModuleSymbol ResolveOne(VBClassModuleSymbol classModule)
        {
            var key = classModule.Uri.AbsoluteUri;
            if (resolved.TryGetValue(key, out var already))
            {
                return already;
            }

            if (!resolving.Add(key))
            {
                // a cycle (MS-VBAL 5.2.3.6 disallows this, not yet validated): stop recursing here rather than looping
                // forever over a malformed workspace.
                return classModule;
            }

            var implemented = ImmutableArray.CreateBuilder<VBClassModuleSymbol>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in classModule.ImplementedInterfaceNames)
            {
                if (Named(name, classModule) is { } found
                    && !string.Equals(found.Uri.AbsoluteUri, key, StringComparison.Ordinal)
                    && seen.Add(found.Uri.AbsoluteUri))
                {
                    implemented.Add(ResolveOne(found));
                }
            }

            var result = classModule with { ImplementedInterfaces = implemented.ToImmutable() };
            resolving.Remove(key);
            resolved[key] = result;
            return result;
        }

        var named = new Dictionary<string, VBClassModuleSymbol>(StringComparer.Ordinal);
        foreach (var classModule in all)
        {
            if (!classModule.ImplementedInterfaceNames.IsEmpty)
            {
                named[classModule.Uri.AbsoluteUri] = ResolveOne(classModule);
            }
        }

        // MS-VBAL §3.4: what a directive of a branch that is not live names is not an interface the class implements: it is kept apart, for who reads the module as
        // written, and resolved after the live ones, which it takes no part in.
        foreach (var classModule in all.Where(module => !module.ExcludedImplementedInterfaceNames.IsEmpty))
        {
            var key = classModule.Uri.AbsoluteUri;
            var live = named.GetValueOrDefault(key) ?? classModule;
            named[key] = live with
            {
                ExcludedImplementedInterfaces = [.. classModule.ExcludedImplementedInterfaceNames
                    .Select(name => Named(name, classModule))
                    .OfType<VBClassModuleSymbol>()
                    .Where(found => found.Uri.AbsoluteUri != key && live.ImplementedInterfaces.All(each => each.Uri.AbsoluteUri != found.Uri.AbsoluteUri))
                    .DistinctBy(found => found.Uri.AbsoluteUri, StringComparer.Ordinal)
                    .Select(ResolveOne)],
            };
        }

        return named;
    }
}
