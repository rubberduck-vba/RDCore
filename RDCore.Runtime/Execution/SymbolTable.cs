using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using RDCore.Runtime.LanguageCore.Services;
using RDCore.Runtime.LanguageCore.Symbols;

namespace RDCore.Runtime.Execution;

/// <summary>
/// The declared symbols of a session, and how a name finds one: the <em>static context</em> that code is evaluated in
/// (<strong>RD-VBAL §2.3.1.2</strong>).
/// </summary>
/// <remarks>
/// <para>
/// Holds what the code declares and nothing that happens when it runs: no storage, no bindings, no objects. That is what lets
/// an evaluation that must not touch the live session's state (an analysis) be given its own state over the same table,
/// instead of a copy of thousands of symbols.
/// </para>
/// <para>
/// Not thread-safe: the scope tree is built on first use after a change, so a table that is shared has to be done changing,
/// and have had its tree built, before anything else reads it.
/// </para>
/// </remarks>
internal sealed class SymbolTable
{
    // one bucket per RD-VBAL §2.3.1.2 heap: global, workspace (module), instance, and the local
    // frame. TryAdd keeps the first symbol of a colliding uri; the scope tree walks all four.
    private readonly Dictionary<SymbolIdentity, Symbol> _globalSymbols = [];
    private readonly Dictionary<SymbolIdentity, Symbol> _workspaceSymbols = [];
    private readonly Dictionary<SymbolIdentity, Symbol> _instanceSymbols = [];
    private readonly Dictionary<SymbolIdentity, Symbol> _localSymbols = [];

    private ScopeTree? _scopeTree;
    private ScopeTree? _typeScopeTree;

    /// <summary>
    /// What makes two definitions the same declaration: the symbol's own semantic identity, plus its
    /// concrete type.
    /// </summary>
    /// <remarks>
    /// Not the symbol itself. A <c>Symbol</c> is a record, so record equality compares every member,
    /// derived ones included — two definitions of the SAME declaration that differ only in what was
    /// known about it (a procedure that gained its locals, a field whose declared type resolved on the
    /// second pass) compare unequal, and the table would hold both. The name would then resolve to
    /// neither of them, since resolution requires exactly one match.
    /// <para>
    /// The concrete type is part of it because a <c>Property</c>'s <c>Get</c>, <c>Let</c> and
    /// <c>Set</c> accessors are three declarations that legitimately share one URI.
    /// </para>
    /// </remarks>
    internal readonly record struct SymbolIdentity(SemanticId Id, Type Declaration)
    {
        public static SymbolIdentity Of(Symbol symbol) => new(symbol.SemanticId, symbol.GetType());
    }

    /// <summary>
    /// Resolves names against the table as it is when the name is looked up.
    /// </summary>
    public ISymbolResolver Names => new LiveScopeResolver(() => ScopeTree);

    /// <summary>
    /// Resolves type names against the table as it is when the name is looked up, as <see cref="Names"/> resolves them as seen from a module.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Its tree is that of the symbols a type name can resolve to (<see cref="ScopeTreeSymbolResolver.IsTypeCandidate"/>), built again only when one of them
    /// changes: the variables and procedures of a module, which are declared with the types they name, are defined without building it again.
    /// </para>
    /// <para>
    /// The type of a class of the workspace keeps this resolver and asks it for the class by the class's address, with <see cref="ScopeKind.Instance"/>
    /// (<see cref="SDK.Model.Types.Complex.VBClassType"/>). That question is answered from the classes composed (<see cref="Publish"/>) and nothing else, so it
    /// can be asked from any thread while the table changes. The resolver holds those and not the table: a type that outlives its session does not keep it.
    /// </para>
    /// </remarks>
    public ISymbolResolver TypeNames => _typeNames ??= new TypeNameResolver(new WeakReference<SymbolTable>(this), _composed);

    private ISymbolResolver? _typeNames;

    private ISymbolResolver TypeTreeNames => _typeTreeNames ??= new LiveScopeResolver(() => TypeScopeTree);

    private ISymbolResolver? _typeTreeNames;

    // the class at each address, as it was last composed: null for one that was taken out. Never a class that has been declared and not yet given its members.
    private readonly ConcurrentDictionary<string, VBClassModuleSymbol?> _composed = new(StringComparer.Ordinal);

    /// <summary>
    /// Makes <paramref name="composed"/>, a class that was just composed, the one the types that name it ask for (<see cref="TypeNames"/>), whether or not it has
    /// members.
    /// </summary>
    /// <remarks>
    /// The class is given and not looked up: another thread that looks a module up while the table changes can leave the older class to be found.
    /// </remarks>
    /// <param name="composed">The class, with its members.</param>
    public void Publish(VBClassModuleSymbol composed) => _composed[composed.Uri.AbsoluteUri] = composed;

    // a class that is defined with its members, or that takes the place of one that was composed, is composed.
    private void PublishIfWhole(Symbol symbol)
    {
        if (symbol is VBClassModuleSymbol module
            && (!module.Members.IsDefaultOrEmpty || _composed.TryGetValue(module.Uri.AbsoluteUri, out var composed) && composed is not null))
        {
            _composed[module.Uri.AbsoluteUri] = module;
        }
    }

    /// <summary>
    /// The symbols declared in the instance tier: the fields of the classes.
    /// </summary>
    public IEnumerable<Symbol> InstanceSymbols => _instanceSymbols.Values;

    /// <summary>
    /// The symbols declared in the global and workspace tiers: the variables and fields that outlive a call.
    /// </summary>
    public IEnumerable<Symbol> ModuleLevelSymbols => _globalSymbols.Values.Concat(_workspaceSymbols.Values);

    /// <summary>
    /// The symbols declared in the local tier: parameters, local variables and what a procedure declares inside.
    /// </summary>
    public IEnumerable<Symbol> LocalSymbols => _localSymbols.Values;

    /// <summary>
    /// Every symbol declared, whichever tier it is in.
    /// </summary>
    /// <remarks>
    /// A snapshot: the caller may define and undefine symbols while enumerating it.
    /// </remarks>
    public IReadOnlyList<Symbol> All()
        => [.. _globalSymbols.Values, .. _workspaceSymbols.Values, .. _instanceSymbols.Values, .. _localSymbols.Values];

    /// <summary>
    /// The scope tree of the symbols as they are now.
    /// </summary>
    public ScopeTree ScopeTree => _scopeTree ??= ProjectVisibility.ScopeTreeOf(All());

    /// <summary>
    /// The scope tree of the symbols a type name can resolve to, as the table holds them (<see cref="TypeNames"/>).
    /// </summary>
    public ScopeTree TypeScopeTree => _typeScopeTree ??= ProjectVisibility.ScopeTreeOf(All().Where(ScopeTreeSymbolResolver.IsTypeCandidate));

    /// <summary>
    /// Finds the module of this name, a standard module or a class module: the project's, or a library's when the project has none of the name.
    /// </summary>
    /// <remarks>
    /// A lookup of the modules themselves, not a binding of the name: what a name means in code - a class's default instance, a variable that shadows a
    /// module - is no concern of it. VBA names are not case sensitive, and neither is the lookup.
    /// </remarks>
    public bool TryGetModule(string name, [NotNullWhen(true)] out VBModuleSymbol? module)
        => (_modules ??= IndexModules()).ByName.TryGetValue(name, out module);

    /// <summary>
    /// Finds the module at this address, of whichever project it is in: a referenced project's module of a name the project also has is found by its own.
    /// </summary>
    /// <remarks>
    /// The address is compared whole, its fragment included, which holds the module's name: <see cref="Uri"/> equality ignores it.
    /// </remarks>
    public bool TryGetModule(Uri uri, [NotNullWhen(true)] out VBModuleSymbol? module)
        => (_modules ??= IndexModules()).ByUri.TryGetValue(uri.AbsoluteUri, out module);

    // the modules by name and by address, built when one is asked for after the table changed: by name, a project's module before a library's of the same
    // name.
    private ModuleIndex IndexModules()
    {
        var byName = new Dictionary<string, VBModuleSymbol>(StringComparer.OrdinalIgnoreCase);
        var byUri = new Dictionary<string, VBModuleSymbol>(StringComparer.Ordinal);
        foreach (var module in All().OfType<VBModuleSymbol>().OrderBy(module => module.GetProperty(SymbolProperties.Library) is null ? 0 : 1))
        {
            byName.TryAdd(module.Name, module);
            byUri.TryAdd(module.Uri.AbsoluteUri, module);
        }

        return new ModuleIndex(byName, byUri);
    }

    private sealed record class ModuleIndex(Dictionary<string, VBModuleSymbol> ByName, Dictionary<string, VBModuleSymbol> ByUri);

    private ModuleIndex? _modules;

    /// <summary>
    /// The members a module declares: every member whose parent is at this address, in the order of <see cref="All"/>; none for an address nothing is under.
    /// </summary>
    /// <remarks>
    /// The address is compared whole, its fragment included, which holds the module's name. The list is the same one until the table changes.
    /// </remarks>
    public IReadOnlyList<VBTypeMemberSymbol> MembersOf(Uri moduleUri)
    {
        // the version is read before the members are: an index made while another thread changes the table has the number from before the change, and is
        // made again.
        var version = Version;
        if (_members is not { } index || index.Version != version)
        {
            _members = index = new MemberIndex(version, All().OfType<VBTypeMemberSymbol>()
                .GroupBy(member => member.ParentUri.AbsoluteUri, StringComparer.Ordinal)
                .ToDictionary(members => members.Key, members => members.ToArray(), StringComparer.Ordinal));
        }

        return index.ByModule.TryGetValue(moduleUri.AbsoluteUri, out var found) ? found : [];
    }

    private sealed record class MemberIndex(int Version, Dictionary<string, VBTypeMemberSymbol[]> ByModule);

    private MemberIndex? _members;

    /// <summary>
    /// A copy of the table as it is now, which nothing that is done to this one reaches, and so is safe to read from another thread.
    /// </summary>
    /// <remarks>
    /// The symbols are immutable and are not copied, only the tiers that hold them; the scope tree is built once and not changed after it is built (a table that
    /// changes builds another), so the copy shares it. This is taken by whoever owns the table, on the thread that changes it: the copy is consistent as of that call.
    /// </remarks>
    public SymbolTable Snapshot()
    {
        var snapshot = new SymbolTable();
        foreach (var (tier, copy) in new[]
        {
            (_globalSymbols, snapshot._globalSymbols), (_workspaceSymbols, snapshot._workspaceSymbols),
            (_instanceSymbols, snapshot._instanceSymbols), (_localSymbols, snapshot._localSymbols),
        })
        {
            foreach (var (identity, symbol) in tier)
            {
                copy.Add(identity, symbol);
            }
        }

        foreach (var (address, composed) in _composed)
        {
            snapshot._composed[address] = composed;
        }

        snapshot._scopeTree = ScopeTree;
        return snapshot;
    }

    /// <summary>
    /// Adds <paramref name="symbol"/> to the tier its scope belongs to.
    /// </summary>
    /// <returns><see langword="false"/> if that tier already holds the declaration: the first one wins.</returns>
    public bool TryAdd(Symbol symbol, ScopeKind scope)
    {
        var added = TableFor(scope).TryAdd(SymbolIdentity.Of(symbol), symbol);
        if (added)
        {
            _scopeTree = null;
            ForgetModulesOf(symbol);
            PublishIfWhole(symbol);
            Version++;
            ForgetTypeScopeTreeOf(symbol);
        }

        return added;
    }

    /// <summary>
    /// The number of changes made to the table: a symbol added, removed, or defined again in place.
    /// </summary>
    /// <remarks>
    /// While the number is unchanged, a lookup finds what it found when the number was read, so the result of a lookup can be kept against the number
    /// (<see cref="ObjectInstance.ClassModule"/>). A copy (<see cref="Snapshot"/>) counts its own changes, starting from zero.
    /// <para>
    /// It goes up once the change is made and the scope tree of before it is let go of, so a thread that reads a number reads the changes it counts.
    /// </para>
    /// </remarks>
    public int Version
    {
        get => Volatile.Read(ref _version);
        private set => Volatile.Write(ref _version, value);
    }

    private int _version;

    /// <summary>
    /// Removes the declaration <paramref name="symbol"/> is from the tier its scope belongs to.
    /// </summary>
    /// <returns><see langword="false"/> if there was none.</returns>
    public bool Remove(Symbol symbol, ScopeKind scope)
    {
        var removed = TableFor(scope).Remove(SymbolIdentity.Of(symbol));
        if (removed)
        {
            if (symbol is VBClassModuleSymbol taken && _composed.ContainsKey(taken.Uri.AbsoluteUri))
            {
                _composed[taken.Uri.AbsoluteUri] = null;
            }

            _scopeTree = null;
            ForgetModulesOf(symbol);
            Version++;
            ForgetTypeScopeTreeOf(symbol);
        }

        return removed;
    }

    // the modules are indexed again when one of them changes, and not for each member of one: a symbol's identity includes its concrete type, so what takes the
    // place of a module is a module.
    private void ForgetModulesOf(Symbol symbol)
    {
        if (symbol is VBModuleSymbol)
        {
            _modules = null;
        }
    }

    // the type scope tree is built again when a symbol of it changes: a symbol's identity includes its concrete type, so a newer definition is of it when the
    // one it replaces is.
    private void ForgetTypeScopeTreeOf(Symbol symbol)
    {
        if (ScopeTreeSymbolResolver.IsTypeCandidate(symbol))
        {
            _typeScopeTree = null;
        }
    }

    /// <summary>
    /// Gets the declaration that <paramref name="symbol"/> is a newer definition of.
    /// </summary>
    public bool TryGet(Symbol symbol, ScopeKind scope, [NotNullWhen(true)][MaybeNullWhen(false)] out Symbol? existing)
        => TableFor(scope).TryGetValue(SymbolIdentity.Of(symbol), out existing);

    /// <summary>
    /// Replaces a declaration with a newer definition of it, in place.
    /// </summary>
    public void Replace(Symbol symbol, ScopeKind scope)
    {
        TableFor(scope)[SymbolIdentity.Of(symbol)] = symbol;
        PublishIfWhole(symbol);
        _scopeTree = null;
        ForgetModulesOf(symbol);
        Version++;
        ForgetTypeScopeTreeOf(symbol);
    }

    /// <summary>
    /// Gives the table back the scope tree it had before symbols were removed from it, now that it holds the same ones again.
    /// </summary>
    /// <remarks>
    /// What is kept against a tree, as compiled code is, is then of the table as it is now. The number of changes goes on (<see cref="Version"/>): each change
    /// was one.
    /// </remarks>
    /// <param name="scopes">The tree made of the very symbols the table holds.</param>
    public void Restore(ScopeTree scopes) => _scopeTree = scopes;

    // one bucket per RD-VBAL §2.3.1.2 heap tier; every scope maps onto exactly one.
    private Dictionary<SymbolIdentity, Symbol> TableFor(ScopeKind scope) => scope switch
    {
        ScopeKind.Module => _workspaceSymbols,
        ScopeKind.Instance => _instanceSymbols,
        ScopeKind.Local or ScopeKind.External => _localSymbols,
        _ => _globalSymbols,
    };

    // what a type that names a class holds: the composed classes, and the table only while something else holds it.
    private sealed class TypeNameResolver(WeakReference<SymbolTable> table, ConcurrentDictionary<string, VBClassModuleSymbol?> composed) : ISymbolResolver
    {
        private ISymbolResolver? Names => table.TryGetTarget(out var declared) ? declared.TypeTreeNames : null;

        public SymbolResolutionResult ResolveType(string name, ScopeKind scope, Uri handle)
            => scope is ScopeKind.Instance
                ? composed.TryGetValue(handle.AbsoluteUri, out var found) && found is not null
                    ? SymbolResolutionResult.Resolved(found)
                    : SymbolResolutionResult.Unbound
                : Names?.ResolveType(name, scope, handle) ?? SymbolResolutionResult.Unbound;

        public SymbolResolutionResult ResolveValue(string name, ScopeKind scope, Uri handle)
            => Names?.ResolveValue(name, scope, handle) ?? SymbolResolutionResult.Unbound;

        public SymbolResolutionResult ResolveValueWithout(Symbol declared, Uri handle)
            => Names?.ResolveValueWithout(declared, handle) ?? SymbolResolutionResult.Unbound;

        public SymbolResolutionResult ResolveQualifier(string name, ScopeKind scope, Uri handle)
            => Names?.ResolveQualifier(name, scope, handle) ?? SymbolResolutionResult.Unbound;

        public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name)
            => Names?.ResolveProjectType(project, name) ?? SymbolResolutionResult.Unbound;

        public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name, Uri handle)
            => Names?.ResolveProjectType(project, name, handle) ?? SymbolResolutionResult.Unbound;

        public SymbolResolutionResult ResolveConditionalConstant(string name, ScopeKind scope, Uri handle)
            => Names?.ResolveConditionalConstant(name, scope, handle) ?? SymbolResolutionResult.Unbound;

        public SymbolResolutionResult ResolveMember(Symbol qualifier, string name, Uri handle)
            => Names?.ResolveMember(qualifier, name, handle) ?? SymbolResolutionResult.Unbound;
    }

    /// <summary>
    /// The name-lookup half of a session's resolver: a <see cref="ScopeTreeSymbolResolver"/> over one of the table's always-current scope trees.
    /// </summary>
    /// <remarks>
    /// A resolver holds nothing but its tree, so the one made for a tree resolves every name looked up in it, until a declaration changes and the table
    /// builds another tree. The tree and its resolver are kept together, so a thread that reads them while another replaces them reads a pair.
    /// </remarks>
    private sealed class LiveScopeResolver(Func<ScopeTree> treeOf) : ISymbolResolver
    {
        private sealed record class TreeResolver(ScopeTree Tree, ScopeTreeSymbolResolver Resolver);

        private TreeResolver? _current;

        private ScopeTreeSymbolResolver Resolver
        {
            get
            {
                var tree = treeOf();
                if (_current is not { } current || !ReferenceEquals(current.Tree, tree))
                {
                    _current = current = new TreeResolver(tree, new ScopeTreeSymbolResolver(tree));
                }

                return current.Resolver;
            }
        }

        public SymbolResolutionResult ResolveValue(string name, ScopeKind scope, Uri handle)
            => Resolver.ResolveValue(name, scope, handle);

        public SymbolResolutionResult ResolveValueWithout(Symbol declared, Uri handle)
            => Resolver.ResolveValueWithout(declared, handle);

        public SymbolResolutionResult ResolveType(string name, ScopeKind scope, Uri handle)
            => Resolver.ResolveType(name, scope, handle);

        public SymbolResolutionResult ResolveQualifier(string name, ScopeKind scope, Uri handle)
            => Resolver.ResolveQualifier(name, scope, handle);

        public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name)
            => Resolver.ResolveProjectType(project, name);

        public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name, Uri handle)
            => Resolver.ResolveProjectType(project, name, handle);

        public SymbolResolutionResult ResolveConditionalConstant(string name, ScopeKind scope, Uri handle)
            => Resolver.ResolveConditionalConstant(name, scope, handle);

        public SymbolResolutionResult ResolveMember(Symbol qualifier, string name, Uri handle)
            => Resolver.ResolveMember(qualifier, name, handle);
    }
}
