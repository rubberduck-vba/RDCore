using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;
using RDCore.Runtime.LanguageCore.Services;
using RDCore.Runtime.LanguageCore.Symbols;

namespace RDCore.Symbols;

/// <summary>
/// A composed workspace: the resolver that binds its names, and the <see cref="ScopeTree"/> that
/// resolver walks — what a semantic pass needs to start evaluating from a given procedure's scope.
/// </summary>
/// <param name="Resolver">Binds a workspace name, falling back to the intrinsic type names.</param>
/// <param name="ScopeTree">The scope tree over the composed workspace's symbols.</param>
/// <param name="Designers">What the designer of each form module of the workspace declares, by the module's <see cref="Uri.AbsoluteUri"/> (a module's Uri
/// differs from its siblings' only in the fragment, which Uri equality ignores).</param>
/// <param name="Symbols">The symbols the scope tree is built over: the workspace's, its project's, and those of the libraries it was composed with.</param>
public readonly record struct WorkspaceComposition(
    ISymbolResolver Resolver, ScopeTree ScopeTree, IReadOnlyDictionary<string, FormDescriptor>? Designers = null, IReadOnlyList<Symbol>? Symbols = null)
{
    /// <summary>
    /// What the designer of the module <paramref name="module"/> declares, or <see langword="null"/> when it is no form module of the workspace.
    /// </summary>
    /// <param name="module">The module's Uri.</param>
    public FormDescriptor? DesignerOf(Uri module) => Designers?.GetValueOrDefault(module.AbsoluteUri);
}

/// <summary>
/// Composes an <see cref="ISymbolResolver"/> over a whole parsed workspace, in two passes. The first
/// extracts every module's declarations with <paramref name="fallback"/> alone (intrinsic type names
/// only) — enough to know which types, classes and enums the workspace declares. The second extracts
/// them again through a resolver over those declarations, so every declared type name — a field's, a
/// local's, a parameter's, a function's return type — binds, in the type binding context
/// (<strong>MS-VBAL §5.6.4</strong>), to the workspace type it names. The resolver returned binds a
/// workspace name — a sibling module's <c>Type</c> or <c>Enum</c>, a <c>Public</c> member — through a
/// <see cref="ScopeTreeSymbolResolver"/> over the second pass's symbols, falling back to
/// <paramref name="fallback"/> for the intrinsics.
/// </summary>
public static class WorkspaceSymbolResolver
{
    /// <summary>
    /// Modules are passed as tuples, not a dictionary: <c>Uri</c> equality ignores the fragment, but a
    /// module uri differs from its siblings only in the fragment (<c>workspace#ModuleName</c>).
    /// <c>ModuleType</c> travels alongside the parse result — the parser is never told a module's kind
    /// and does not derive it (<c>RDCore.SDK.Workspace.ModuleKinds.Of</c> reads it off the project and the
    /// raw source instead).
    /// </summary>
    /// <param name="projectName">
    /// The enclosing project's own name, if known — synthesizes a resolvable <see cref="VBProjectSymbol"/>
    /// so a qualified type reference (<c>Project.ClassName</c>, <strong>MS-VBAL 5.6.4</strong>'s type
    /// binding context) can resolve <c>Project</c> to something. <c>null</c> omits it — same as before
    /// this parameter existed, only unqualified names resolve.
    /// </param>
    /// <param name="libraries">
    /// The symbols of the libraries the project references (<see cref="LibrarySymbolProvider"/>), which the workspace's names are bound among: a type of a
    /// library resolves as the standard library's do, by its own name and qualified by the library's.
    /// </param>
    /// <param name="documentHosts">
    /// What host document each document module is the code of (<c>RDCoreModule.Super</c>), by the module's name: its code names the members of the host's
    /// class (<see cref="VBClassModuleSymbol.HostClass"/>). A document module it does not name is one of no host RD-VBA knows.
    /// </param>
    /// <param name="directives">
    /// The directives of each assembled module (<c>ModuleAssembly</c>), by the module's name. A module it does not name has the directives its
    /// tree states.
    /// </param>
    /// <param name="is64Bit">
    /// The pointer width of the environment the workspace is composed for, which the standard library's declarations are read for: <c>LongPtr</c> is
    /// <c>LongLong</c> in a 64-bit environment and <c>Long</c> in a 32-bit one.
    /// </param>
    public static ISymbolResolver Compose(
        Uri workspaceRoot, IEnumerable<(Uri ModuleUri, ModuleType ModuleType, ModuleParseResult Parse)> modules,
        ISymbolResolver fallback, bool is64Bit, string? projectName = null,
        ImplicitDeclarationScope implicitScope = ImplicitDeclarationScope.Procedure, IReadOnlyList<Symbol>? libraries = null,
        IReadOnlyDictionary<string, DocClassType>? documentHosts = null, IReadOnlyDictionary<string, ModuleDirectives>? directives = null)
        => ComposeWithScopes(workspaceRoot, modules, fallback, is64Bit, projectName, implicitScope, libraries, documentHosts, directives).Resolver;

    /// <summary>
    /// Composes the workspace like <see cref="Compose"/> and also returns the scope tree the resolver
    /// walks.
    /// </summary>
    public static WorkspaceComposition ComposeWithScopes(
        Uri workspaceRoot, IEnumerable<(Uri ModuleUri, ModuleType ModuleType, ModuleParseResult Parse)> modules,
        ISymbolResolver fallback, bool is64Bit, string? projectName = null,
        ImplicitDeclarationScope implicitScope = ImplicitDeclarationScope.Procedure, IReadOnlyList<Symbol>? libraries = null,
        IReadOnlyDictionary<string, DocClassType>? documentHosts = null, IReadOnlyDictionary<string, ModuleDirectives>? directives = null)
    {
        var parsed = modules.ToList();

        // the discovery pass runs with the intrinsics alone, where no workspace or library name
        // resolves — so it must not do implicit declaration, which would take every reference in every
        // procedure for an undeclared name.
        var declared = BuildSymbols(
            workspaceRoot, parsed, fallback, projectName, is64Bit, withImplicitDeclarations: false, libraries: libraries, documentHosts: documentHosts,
            stated: directives);
        var declaredResolver = new CompositeSymbolResolver(new ScopeTreeSymbolResolver(ProjectVisibility.ScopeTreeOf(declared)), fallback);

        var bound = BuildSymbols(
            workspaceRoot, parsed, declaredResolver, projectName, is64Bit, implicitScope: implicitScope, libraries: libraries, documentHosts: documentHosts,
            stated: directives);
        var scopeTree = ProjectVisibility.ScopeTreeOf(bound);
        var designers = parsed.Where(module => module.Parse.Designer is not null)
            .GroupBy(module => module.ModuleUri.AbsoluteUri)
            .ToDictionary(group => group.Key, group => group.First().Parse.Designer!);
        return new WorkspaceComposition(new CompositeSymbolResolver(new ScopeTreeSymbolResolver(scopeTree), fallback), scopeTree, designers, bound);
    }

    // one extraction pass: every module symbol and member symbol, with each declared type name bound
    // through typeResolver.
    private static List<Symbol> BuildSymbols(
        Uri workspaceRoot, IReadOnlyList<(Uri ModuleUri, ModuleType ModuleType, ModuleParseResult Parse)> modules,
        ISymbolResolver typeResolver, string? projectName, bool is64Bit, bool withImplicitDeclarations = true,
        ImplicitDeclarationScope implicitScope = ImplicitDeclarationScope.Procedure, IReadOnlyList<Symbol>? libraries = null,
        IReadOnlyDictionary<string, DocClassType>? documentHosts = null, IReadOnlyDictionary<string, ModuleDirectives>? stated = null)
    {
        var symbols = new List<Symbol>();

        // a module named as its project keeps the name: MS-VBA refuses one ("Name conflicts with existing module, project, or object library"), and a project
        // file can still name one so.
        if (projectName is not null
            && !modules.Any(module => string.Equals(SymbolUri.ModuleNameOf(module.ModuleUri), projectName, StringComparison.OrdinalIgnoreCase)))
        {
            symbols.Add(new VBProjectSymbol(workspaceRoot, projectName));
        }

        // the standard library and the globals the environment provides itself, so a reference to one
        // resolves instead of being taken for an undeclared name (MS-VBAL 5.6.10 would then declare it).
        symbols.AddRange(StdLibSymbolProvider.SymbolsUnder(workspaceRoot, is64Bit));

        // and the libraries the project references, which resolve the same way.
        symbols.AddRange(libraries ?? []);

        foreach (var (moduleUri, moduleType, parseResult) in modules)
        {
            // the module symbol itself is the project symbol provider's job at run time; synthesize
            // it here so the scope tree has a module tier to hang the members off (and so a
            // same-module name collision reads as a duplicate declaration, not an ambiguous name).
            var moduleName = SymbolUri.ModuleNameOf(moduleUri);
            // a document module's attributes are what it is, not what its export says (ModuleKinds.DirectivesOf).
            var directives = ModuleKinds.DirectivesOf(moduleType, stated?.TryGetValue(moduleName, out var ofParts) == true
                ? ofParts
                : parseResult.SyntaxTree.GetModuleDirectives());
            var implementedInterfaceNames = parseResult.SyntaxTree?.GetImplementedInterfaceNames() ?? [];
            VBModuleSymbol module = moduleType.IsClass()
                ? (VBModuleSymbol)new VBClassModuleSymbol(workspaceRoot, workspaceRoot, moduleName)
                    {
                        IsDocument = moduleType == ModuleType.DocumentModule,
                        HostClass = moduleType == ModuleType.DocumentModule && documentHosts?.TryGetValue(moduleName, out var super) == true
                            ? ModuleKinds.HostClassOf(super)
                            : null,
                        // a UserControl's, a PropertyPage's or a UserDocument's code names the members of the class its designer block names.
                        BaseClass = parseResult.Designer?.BaseClass,
                        Directives = directives,
                        ImplementedInterfaceNames = implementedInterfaceNames,
                        ImplementedInterfaceLocations = parseResult.SyntaxTree?.GetImplementedInterfaceLocations() ?? [],
                        ExcludedImplementedInterfaceNames = parseResult.SyntaxTree?.GetExcludedImplementedInterfaceNames() ?? [],
                        ExcludedImplementedInterfaceLocations = parseResult.SyntaxTree?.GetExcludedImplementedInterfaceLocations() ?? [],
                    }
                    .With(SymbolProperties.Creatable, directives.Creatable)
                    .With(SymbolProperties.PredeclaredId, directives.PredeclaredId)
                    .With(SymbolProperties.Extensible, directives.Extensible)
                : new VBStandardModuleSymbol(workspaceRoot, workspaceRoot, moduleName) { Directives = directives };
            // what the module says it is (its VB_Description attribute, else its '@ModuleDescription annotation): what a hover and a completion list show.
            if (parseResult.GetModuleDescription() is { } description)
            {
                module = (VBModuleSymbol)module.With(SymbolProperties.DocString, description);
            }

            // members can't ride on the module symbol the way a Type's fields ride on it (built from
            // one AST node's own children) - a module's members are separate top-level declarations,
            // so they're only known once the member provider below has run.
            // (the provider tags each member with its VB_UserMemId, once, so the ownMembers/symbols split below has the same tagged instances.)
            var members = new SyntaxTreeSymbolProvider(workspaceRoot, moduleUri, moduleType, parseResult, typeResolver, withImplicitDeclarations, implicitScope).ProvideSymbols()
                .ToList();
            ImmutableArray<VBTypeMemberSymbol> ownMembers =
                [.. members.Where(member => member.ParentUri.AbsoluteUri == module.Uri.AbsoluteUri).OfType<VBTypeMemberSymbol>()];

            module = module with { Members = ownMembers };
            if (module is VBClassModuleSymbol classModule)
            {
                // the default interface is a pure function of Members, fixed the moment it's known -
                // compute it here, once, so New/As-type/Me never rebuild it at resolution time (see
                // VBClassType.FromClassModule's own remarks).
                module = classModule with { DefaultInterfaceMembers = VBClassType.FromClassModule(classModule).Members };
            }

            symbols.Add(module);
            symbols.AddRange(members);
        }

        ResolveImplementedInterfaces(symbols);

        // MS-VBAL §5.2.4.1.2: a class module with VB_PredeclaredId = True has a default instance variable
        // named after the class. Added once the class modules are final, so the variable's type is the class's
        // own type - with the interfaces it implements.
        foreach (var classModule in symbols.OfType<VBClassModuleSymbol>().Where(module => module.GetProperty(SymbolProperties.PredeclaredId)).ToList())
        {
            symbols.Add(new VBPredeclaredInstanceSymbol(classModule));
        }

        return symbols;
    }

    /// <summary>
    /// Resolves each class module's <see cref="VBClassModuleSymbol.ImplementedInterfaceNames"/>
    /// (<strong>MS-VBAL §5.2.4.2</strong>) to the sibling class it names, mutating <paramref name="symbols"/>
    /// in place. This has to be its own pass, after every module's own symbol already exists in
    /// <paramref name="symbols"/> — unlike <see cref="VBClassModuleSymbol.DefaultInterfaceMembers"/>,
    /// which only ever needs the current module's own already-known <c>Members</c> and so can be
    /// computed inline in the per-module loop above.
    /// </summary>
    /// <remarks>
    /// A name is bound by the type names of the symbols composed, from the implementing class's own project
    /// (<see cref="ImplementedInterfaceResolution"/>). A name that doesn't resolve to a class
    /// in this composition, or that resolves back to the same class, is silently dropped rather than
    /// reported: full MS-VBAL §5.2.4.2/§5.3.1.9 validity checking (self-reference, duplicate interfaces,
    /// name collisions, member-shape matching) is not modeled yet.
    /// <para>
    /// Resolution is recursive and memoized by <c>Uri</c>, not a flat single pass over
    /// <paramref name="symbols"/>: a flat pass would only ever assign each class's <c>ImplementedInterfaces</c>
    /// from the <em>pre-resolution</em> snapshot in <c>classModulesByName</c>, so a transitive chain
    /// (<c>Widget Implements IMiddle</c>, <c>IMiddle Implements IBase</c>) would leave <c>IMiddle</c>'s
    /// own <c>ImplementedInterfaces</c> looking empty from <c>Widget</c>'s side, regardless of which
    /// order the two classes happen to appear in <paramref name="symbols"/>. Recursing into (and
    /// caching) each interface's own fully-resolved symbol before returning it is what makes
    /// <see cref="VBClassType.FromClassModule(VBClassModuleSymbol)"/>'s own recursion see the whole
    /// chain from any entry point.
    /// </para>
    /// </remarks>
    private static void ResolveImplementedInterfaces(List<Symbol> symbols)
    {
        // shared with the environment host, which composes class modules from what it is sent one at a time.
        var typeNames = new ScopeTreeSymbolResolver(ProjectVisibility.ScopeTreeOf(symbols.Where(ScopeTreeSymbolResolver.IsTypeCandidate)));
        var resolved = ImplementedInterfaceResolution.Resolve(symbols.OfType<VBClassModuleSymbol>(), typeNames);
        for (var i = 0; i < symbols.Count; i++)
        {
            if (symbols[i] is VBClassModuleSymbol classModule && resolved.TryGetValue(classModule.Uri.AbsoluteUri, out var composed))
            {
                symbols[i] = composed;
            }
        }
    }
}
