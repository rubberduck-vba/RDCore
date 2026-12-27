using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Workspace;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Symbols;

namespace RDCore.Runtime.LanguageCore.Services;

// MS-VBAL §5.6.10, §5.6.4, §4.1; RD-VBAL §2.3.1.2
public sealed class ScopeTreeSymbolResolver(ScopeTree scopeTree) : ISymbolResolver
{
    // what each name means as a value, where it was looked up from, kept for each tree, as long as the tree lives. The resolution of a name is a function of
    // the tree, which does not change once it is built: a symbol table that changes builds another tree, whose resolutions are its own, and begin empty.
    // Nothing is ever taken out, and nothing has to be: what a tree resolved is true of that tree, whichever resolver of it resolved it.
    private static readonly ConditionalWeakTable<ScopeTree, ConcurrentDictionary<ValueResolutionKey, SymbolResolutionResult>> Resolutions = new();

    private readonly ConcurrentDictionary<ValueResolutionKey, SymbolResolutionResult> _valueResolutions = ValueResolutionsOf(scopeTree);

    // what the code of each project of the tree sees of the others'.
    private readonly ScopeTreeProjects _projects = ScopeTreeProjects.Of(scopeTree);

    // the resolutions of a tree, made empty the first time a resolver of it is made.
    internal static ConcurrentDictionary<ValueResolutionKey, SymbolResolutionResult> ValueResolutionsOf(ScopeTree tree) => Resolutions.GetOrCreateValue(tree);

    // a name, and where it was looked up from: a name is the same name in any case (MS-VBAL §3.3.5.1), as the tree declares it.
    internal readonly record struct ValueResolutionKey(string Name, ScopeKind Scope, string Handle)
    {
        public bool Equals(ValueResolutionKey other)
            => Scope == other.Scope && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase) && string.Equals(Handle, other.Handle, StringComparison.Ordinal);

        public override int GetHashCode() => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Name), Scope, StringComparer.Ordinal.GetHashCode(Handle));
    }

    // MS-VBAL §5.6.10
    // each resolution is the tree's: a variable read a million times is resolved once.
    public SymbolResolutionResult ResolveValue(string name, ScopeKind scope, Uri handle)
        => _valueResolutions.GetOrAdd(new ValueResolutionKey(name, scope, handle.AbsoluteUri),
            static (_, lookup) => lookup.Resolver.ResolveValueOnce(lookup.Name, lookup.Handle, null), (Resolver: this, Name: name, Handle: handle));

    // MS-VBAL §5.6.10: what the name of a declaration means from where it is looked up, had that declaration not been made (the other accessors of a property
    // are the same declaration). It is not kept: it is asked for a declaration that shadows another, and for a Left that a call with 2 arguments discards.
    public SymbolResolutionResult ResolveValueWithout(Symbol declared, Uri handle)
        => ResolveValueOnce(declared.Name, handle, candidate => candidate.SemanticId == declared.SemanticId || IsAccessorOfTheSameProperty(candidate, declared));

    private static bool IsAccessorOfTheSameProperty(Symbol candidate, Symbol declared)
        => candidate is VBPropertyGetMemberSymbol or VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol
            && declared is VBPropertyGetMemberSymbol or VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol
            && string.Equals(candidate.Name, declared.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.ParentUri.AbsoluteUri, declared.ParentUri.AbsoluteUri, StringComparison.Ordinal);

    private SymbolResolutionResult ResolveValueOnce(string name, Uri handle, Func<Symbol, bool>? isLeftOut)
    {
        var origin = scopeTree.ScopeFor(handle).SelfAndAncestors().ToArray();
        IEnumerable<Symbol> DeclaredAs(LexicalScope lexicalScope) => isLeftOut is null ? lexicalScope.DeclaredAs(name) : lexicalScope.DeclaredAs(name).Where(symbol => !isLeftOut(symbol));

        // the procedure and the enclosing module: the tree's own order, innermost first.
        foreach (var lexicalScope in origin.TakeWhile(lexicalScope => lexicalScope.Kind is not (LexicalScopeKind.Project or LexicalScopeKind.Global)))
        {
            if (SelectTier(lexicalScope, ValuesOverEnums(DeclaredAs(lexicalScope).Where(symbol => IsValueDeclaration(symbol) && !IsAddition(symbol)))) is { } result)
            {
                return result;
            }

            if (ResultVariableOf(lexicalScope, name) is { } function)
            {
                return SymbolResolutionResult.Resolved(function);
            }
        }

        var global = origin.FirstOrDefault(lexicalScope => lexicalScope.Kind == LexicalScopeKind.Global);

        // a document module's code names the members of its host's class as its own (MS-VBAL §4.2.1), after them: an unqualified Range in a worksheet's. A
        // UserControl's, a PropertyPage's and a UserDocument's name those of their base class: an unqualified BackColor in a UserControl's.
        if (InheritedMembersOf(origin, global, name, additions: false) is { } inheritedMember)
        {
            return inheritedMember;
        }

        // the code of a referenced project ranks its own project's names as the session's code ranks the session's, and sees what it can of the others'.
        var project = origin.FirstOrDefault(lexicalScope => lexicalScope.Kind == LexicalScopeKind.Project);
        var from = _projects.OriginOf(origin);
        bool IsOwn(Symbol symbol) => ScopeTreeProjects.IsOwn(symbol, from);
        (LexicalScope? Tier, Func<Symbol, bool> IsCandidate, bool Referenced)[] tiers =
        [
            (global, symbol => symbol is VBProjectSymbol || symbol is VBStandardModuleSymbol && IsOwn(symbol), false),
            (project, symbol => IsValueDeclaration(symbol) && IsOwn(symbol), false),
            (global, symbol => symbol is VBStandardModuleSymbol && !IsOwn(symbol), false),
            (project, symbol => IsValueDeclaration(symbol) && !IsOwn(symbol), true),
            (global, symbol => IsValueDeclaration(symbol) && !IsProjectOrProceduralModule(symbol), false),
        ];

        foreach (var (tier, isCandidate, referenced) in tiers)
        {
            if (tier is null)
            {
                continue;
            }

            var declared = referenced
                ? DeclaredAs(tier).Concat(ReferencedProjectsDeclaredAs(tier, name).Where(symbol => isLeftOut is null || !isLeftOut(symbol)))
                : DeclaredAs(tier);
            var seen = SeenFrom(origin, name, declared.Where(symbol => isCandidate(symbol) && _projects.IsSeen(symbol, from)));
            if (SelectTier(tier, ValuesOverEnumsOfEachModule(seen), from) is { } result)
            {
                return result;
            }
        }

        // RD-VBAL §2.3.1.3: a member RD-VBA adds to the class of a form's designer, which the code of a VB6 project can't have meant where it declares
        // the name itself. Me.ScrollTop is that member whatever the project declares.
        var module = origin.FirstOrDefault(lexicalScope => lexicalScope.Kind == LexicalScopeKind.Module);
        return (module is null ? null : SelectTier(module, DeclaredAs(module).Where(IsAddition)))
            ?? InheritedMembersOf(origin, global, name, additions: true)
            ?? SymbolResolutionResult.Unbound;
    }

    // the candidates of a name, for the code of the module the lookup is from: Screen means RDForms' in an RDForms form, a module that is written in a .rdform.
    private static IEnumerable<Symbol> SeenFrom(LexicalScope[] origin, string name, IEnumerable<Symbol> candidates)
        => ReferencePrecedence.IsRDFormsInItsForms(name)
            && origin.FirstOrDefault(lexicalScope => lexicalScope.Kind == LexicalScopeKind.Module) is { } module
            && module.Declarations.OfType<WorkspaceSymbol>().Any(symbol => ProjectModuleKinds.IsRDFormsModule(symbol.DocumentUri?.AbsolutePath))
                ? ReferencePrecedence.SeenFromAnRDFormsForm(candidates)
                : candidates;

    // a module's member that is one is looked up after every other scope: what ranks names by their scopes ranks it so too (RenameBinding.ChainIndex).
    internal static bool IsAddition(Symbol symbol) => symbol.GetProperty(SymbolProperties.LibraryAddition);

    // MS-VBAL §5.6.10: each project is a namespace of its own (ScopeTree.Projects). A lookup's project tier is its own project's scope; what another project
    // gives it (a referenced project, whose names are of a library) is in that project's scope, read with the type libraries' at the library tier.
    private IEnumerable<Symbol> ReferencedProjectsDeclaredAs(LexicalScope? project, string name)
        => scopeTree.Projects.Where(other => !ReferenceEquals(other, project)).SelectMany(other => other.DeclaredAs(name).Where(IsOfALibrary));

    // MS-VBAL §5.6.4, §5.6.10
    public SymbolResolutionResult ResolveType(string name, ScopeKind scope, Uri handle) => ResolveType(name, handle, _ => true);

    // MS-VBAL §5.6.12
    public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name) => ResolveProjectType(project, name, from: null);

    // MS-VBAL §5.6.12, §5.2.4.1.1: the code of a referenced project names its project's types from its own project scope, the classes it does not expose
    // among them.
    public SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name, Uri handle)
        => ResolveProjectType(project, name, _projects.OriginOf(scopeTree.ScopeFor(handle).SelfAndAncestors()));

    // the types of another project are looked up from where its project symbol is, and what is seen of them is what the code that names them sees: a type
    // library that the code's own project references (MS-VBAL §4.1). With no code that names it (a class found again by its library and its name), a type
    // of a referenced project is found as its own project's code finds it: a class it does not expose is still that project's class.
    private SymbolResolutionResult ResolveProjectType(VBProjectSymbol project, string name, ProjectOrigin? from)
    {
        var library = project.GetProperty(SymbolProperties.Library) ?? string.Empty;
        if (from is not { Project: not null } && library.Length > 0)
        {
            from = _projects.OriginOfProject(library) ?? from;
        }

        var own = from is { Project: { } ownProject, Library: { } ownLibrary } && string.Equals(ownLibrary, library, StringComparison.Ordinal)
            ? ownProject
            : null;
        return ResolveType(name, own ?? project.WorkspaceRoot,
            symbol => string.Equals(symbol.GetProperty(SymbolProperties.Library) ?? string.Empty, library, StringComparison.Ordinal),
            own is null ? from : null);
    }

    // seenFrom: the code that names the type, when it is not at handle; what it sees of the candidates is what is seen.
    private SymbolResolutionResult ResolveType(string name, Uri handle, Func<Symbol, bool> isOfProject, ProjectOrigin? seenFrom = null)
    {
        var origin = scopeTree.ScopeFor(handle).SelfAndAncestors().ToArray();
        var global = origin.FirstOrDefault(lexicalScope => lexicalScope.Kind == LexicalScopeKind.Global);
        var project = origin.FirstOrDefault(lexicalScope => lexicalScope.Kind == LexicalScopeKind.Project);
        var from = _projects.OriginOf(origin);
        var viewer = seenFrom ?? from;
        bool IsAnotherProjectsProceduralModule(Symbol symbol) => symbol is VBStandardModuleSymbol && !ScopeTreeProjects.IsOwn(symbol, from);
        (LexicalScope? Tier, Func<Symbol, bool> IsCandidate, bool Referenced)[] tiers =
        [
            (origin.FirstOrDefault(lexicalScope => lexicalScope.Kind == LexicalScopeKind.Module), IsTypeDeclaration, false),
            (global, symbol => IsProjectOrModule(symbol) && !IsAnotherProjectsProceduralModule(symbol), false),
            (project, symbol => IsTypeDeclaration(symbol) && ScopeTreeProjects.IsOwn(symbol, from), false),
            (global, IsAnotherProjectsProceduralModule, false),
            (project, symbol => IsTypeDeclaration(symbol) && !ScopeTreeProjects.IsOwn(symbol, from), true),
        ];

        foreach (var (tier, isCandidate, referenced) in tiers)
        {
            if (tier is null)
            {
                continue;
            }

            var declared = referenced ? tier.DeclaredAs(name).Concat(ReferencedProjectsDeclaredAs(tier, name)) : tier.DeclaredAs(name);
            var seen = SeenFrom(origin, name, declared.Where(symbol => isCandidate(symbol) && isOfProject(symbol) && _projects.IsSeen(symbol, viewer)));
            if (SelectTier(tier, seen, viewer) is { } result)
            {
                return result;
            }
        }

        return SymbolResolutionResult.Unbound;
    }

    public SymbolResolutionResult ResolveQualifier(string name, ScopeKind scope, Uri handle)
    {
        var origin = scopeTree.ScopeFor(handle).SelfAndAncestors().ToArray();
        var global = origin.FirstOrDefault(lexicalScope => lexicalScope.Kind == LexicalScopeKind.Global);
        var from = _projects.OriginOf(origin);
        if (global is null)
        {
            return SymbolResolutionResult.Unbound;
        }

        // MS-VBAL §5.6.10's type binding tiers: a project, the enclosing one or a referenced one, and a module of the enclosing project, ahead of a module
        // of a referenced project. A library whose class is named like the library itself (Windows Script Host's IHost) is the library, as a qualifier.
        var seen = global.DeclaredAs(name).Where(symbol => IsProjectOrModule(symbol) && _projects.IsSeen(symbol, from)).ToArray();
        bool IsOfTheEnclosingProjectTier(Symbol symbol) => symbol is VBProjectSymbol || ScopeTreeProjects.IsOwn(symbol, from);
        return SelectTier(global, seen.Where(IsOfTheEnclosingProjectTier), from)
            ?? SelectTier(global, seen.Where(symbol => !IsOfTheEnclosingProjectTier(symbol)), from)
            ?? SymbolResolutionResult.Unbound;
    }

    // MS-VBAL §5.6.12
    public SymbolResolutionResult ResolveMember(Symbol owner, string name, Uri handle)
    {
        var origin = scopeTree.ScopeFor(handle).SelfAndAncestors().ToArray();
        return owner switch
        {
            VBProjectSymbol project => ResolveProjectMember(project, name, origin),
            VBStandardModuleSymbol module => ResolveModuleMember(module, name, origin),
            VBClassModuleSymbol named => ResolveBaseClassMember(named, name, origin),
            _ => SymbolResolutionResult.Unbound,
        };
    }

    // a class qualifies its members where its name is a value name: in the code of the module built on it (InheritedMembersOf). Each is the base class's,
    // whatever the module declares by that name, and the ones RD-VBA adds are among them, as they are an object's. Where the class has none, it is
    // a control of the module's own designer, and nothing else the module declares (RD-VBAL §5.6.12).
    private SymbolResolutionResult ResolveBaseClassMember(VBClassModuleSymbol named, string name, LexicalScope[] origin)
        => InheritedClassOf(origin, origin.FirstOrDefault(scope => scope.Kind == LexicalScopeKind.Global)) is { IsBase: true } inherited
            && inherited.Class.Uri.AbsoluteUri == named.Uri.AbsoluteUri
            && (SelectTier(inherited.Module, MembersNamed(inherited.Class, name))
                ?? SelectTier(inherited.Module,
                    inherited.Module.DeclaredAs(name).Where(symbol => symbol.GetProperty(SymbolProperties.DesignerControl)))) is { } member
                ? member
                : SymbolResolutionResult.Unbound;

    private SymbolResolutionResult ResolveModuleMember(VBStandardModuleSymbol module, string name, LexicalScope[] origin)
    {
        var moduleScope = scopeTree.ScopeFor(module.Uri);
        if (moduleScope.Kind != LexicalScopeKind.Module)
        {
            return SymbolResolutionResult.Unbound;
        }

        // a lookup from inside the module sees what is private to it, as an unqualified one does.
        var fromWithin = origin.Any(scope => scope.Kind == LexicalScopeKind.Module && scope.Uri.AbsoluteUri == module.Uri.AbsoluteUri);
        var from = _projects.OriginOf(origin);
        bool IsSeen(Symbol candidate) => fromWithin || _projects.IsSeen(candidate, module, from);

        return SelectTier(moduleScope, ValuesOverEnums(moduleScope.DeclaredAs(name).Where(candidate => IsValueDeclaration(candidate) && IsSeen(candidate))))
            ?? SymbolResolutionResult.Unbound;
    }

    private SymbolResolutionResult ResolveProjectMember(VBProjectSymbol project, string name, LexicalScope[] origin)
    {
        var global = origin.FirstOrDefault(scope => scope.Kind == LexicalScopeKind.Global);
        var projectScope = origin.FirstOrDefault(scope => scope.Kind == LexicalScopeKind.Project);
        var from = _projects.OriginOf(origin);

        // the tier shares its modules between the enclosing project and the library, so a candidate is the project's
        // own only when it names the same library - or, for the enclosing project, none. What the origin's project sees of it is a candidate.
        var library = project.GetProperty(SymbolProperties.Library);
        bool InProject(Symbol symbol)
            => string.Equals(symbol.GetProperty(SymbolProperties.Library) ?? string.Empty, library ?? string.Empty, StringComparison.Ordinal)
                && _projects.IsSeen(symbol, from);

        // 1. the enclosing project names the projects it can see.
        if (library is null && global is not null
            && SelectTier(global, global.DeclaredAs(name).Where(candidate => candidate is VBProjectSymbol && _projects.IsSeen(candidate, from)), from)
                is { } referenced)
        {
            return referenced;
        }

        // 2. a procedural module of the project.
        if (global is not null
            && SelectTier(global, global.DeclaredAs(name).Where(candidate => candidate is VBStandardModuleSymbol && InProject(candidate)), from)
                is { } module)
        {
            return module;
        }

        // 3. otherwise the member exactly one of its procedural modules has - a class's default instance variable among them, which §5.2.4.1.2 declares
        // as if at module level, under the class's name (MVVM.AppContext.Create), and which the global scope holds as it does for the name unqualified.
        // a referenced project's members are in its own project's scope.
        IEnumerable<Symbol> declared = projectScope is null ? []
            : library is null ? projectScope.DeclaredAs(name)
            : projectScope.DeclaredAs(name).Concat(ReferencedProjectsDeclaredAs(projectScope, name));
        if (projectScope is not null
            && SelectTier(projectScope, ValuesOverEnumsOfEachModule(declared.Where(candidate => IsValueDeclaration(candidate) && InProject(candidate))),
                from) is { } member)
        {
            return member;
        }

        return global is not null
            && SelectTier(global,
                global.DeclaredAs(name).Where(candidate => IsValueDeclaration(candidate) && !IsProjectOrProceduralModule(candidate) && InProject(candidate)),
                from) is { } instance
                ? instance
                : SymbolResolutionResult.Unbound;
    }

    // MS-VBAL §3.4.1
    public SymbolResolutionResult ResolveConditionalConstant(string name, ScopeKind scope, Uri handle)
    {
        var origin = scopeTree.ScopeFor(handle).SelfAndAncestors().ToArray();
        (LexicalScope? Tier, Func<Symbol, bool> IsCandidate)[] tiers =
        [
            (origin.FirstOrDefault(lexicalScope => lexicalScope.Kind == LexicalScopeKind.Module), IsConditionalConstant),
            (origin.FirstOrDefault(lexicalScope => lexicalScope.Kind == LexicalScopeKind.Global), IsConditionalConstant),
        ];

        foreach (var (tier, isCandidate) in tiers)
        {
            if (tier is not null && SelectTier(tier, tier.DeclaredAs(name).Where(isCandidate)) is { } result)
            {
                return result;
            }
        }

        return SymbolResolutionResult.Unbound;
    }

    // what a name is of the library's class whose members the module's code names as its own: its host's class, when the lookup is from a document module,
    // or its base class, from a UserControl, a PropertyPage or a UserDocument. The members are not the module's: no scope maps them, and Me does not reach a
    // base class's. A base class's own name is the class, which qualifies its members (UserControl.BackColor).
    // additions: the members RD-VBA adds to that class, or those its library declares.
    private SymbolResolutionResult? InheritedMembersOf(LexicalScope[] origin, LexicalScope? global, string name, bool additions)
    {
        if (InheritedClassOf(origin, global) is not { } inherited)
        {
            return null;
        }

        return !additions && inherited.IsBase && string.Equals(inherited.Class.Name, name, StringComparison.OrdinalIgnoreCase)
            ? SymbolResolutionResult.Resolved(inherited.Class)
            : SelectTier(inherited.Module, MembersNamed(inherited.Class, name).Where(member => IsAddition(member) == additions));
    }

    // the class whose members the code the lookup is from names as its own: its module's host class (VBClassModuleSymbol.HostClass) or base class
    // (VBClassModuleSymbol.BaseClass), found by its names. The code of any other module has none.
    private (LexicalScope Module, VBClassModuleSymbol Class, bool IsBase)? InheritedClassOf(LexicalScope[] origin, LexicalScope? global)
    {
        if (global is null || origin.FirstOrDefault(lexicalScope => lexicalScope.Kind == LexicalScopeKind.Module) is not { } moduleScope)
        {
            return null;
        }

        var module = global.DeclaredAs(SymbolUri.ModuleNameOf(moduleScope.Uri)).OfType<VBClassModuleSymbol>()
            .FirstOrDefault(candidate => (candidate.HostClass is not null || candidate.BaseClass is not null)
                && candidate.Uri.AbsoluteUri == moduleScope.Uri.AbsoluteUri);
        if (module is null)
        {
            return null;
        }

        var host = VBProjectSymbol.ResolveHostClass(this, module);
        return (host ?? VBProjectSymbol.ResolveBaseClass(this, module)) is { } inherited ? (moduleScope, inherited, host is null) : null;
    }

    // the members of a class that a name reaches: an event is none.
    private static IEnumerable<Symbol> MembersNamed(VBClassModuleSymbol type, string name)
        => type.DefaultInterfaceMembers.Where(member => member is not VBEventMemberSymbol
            && string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase));

    // MS-VBAL §5.3.1: a Function declares a local of its own name, its result variable, and a Property Get returns its value the same way, so in the
    // body the name is bound in the procedure's tier, and a namesake of the module (an Enum of the name: `Property Get PlayerType() As PlayerType`) is
    // no candidate. The procedure stands for its result variable, as it does when the name is bound in the module's tier.
    private static Symbol? ResultVariableOf(LexicalScope lexicalScope, string name)
        => lexicalScope is { Kind: LexicalScopeKind.Procedure, Parent: { } module }
            ? module.DeclaredAs(name).FirstOrDefault(declared => declared is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol
                && declared.Uri.AbsoluteUri == lexicalScope.Uri.AbsoluteUri)
            : null;

    // the first tier with at least one candidate is the selected tier (MS-VBAL §5.6.10): null when this
    // tier has none, so the caller moves on to the next one.
    // the library of the code the lookup is from (ProjectOrigin.Library) ranks as the workspace's own: none for the session's own project's. The other
    // libraries rank as that code's own project's references rank them (ProjectOrigin.Priorities).
    private static SymbolResolutionResult? SelectTier(LexicalScope lexicalScope, IEnumerable<Symbol> candidates, ProjectOrigin? from = null)
    {
        var matches = candidates.ToArray();
        if (matches.Length == 0)
        {
            return null;
        }

        // at the project and global tiers the candidates are of different projects - the workspace's own and each library's - and a name that several of them
        // declare means the one that shadows the others: the workspace's declaration shadows every library's, the standard library's every referenced library's,
        // and a library that is referenced earlier one that is referenced later (MS-VBAL §4.1, RD-VBAL §2.3.1.3). Candidates of one rank are still a collision.
        if (matches.Length > 1 && lexicalScope.Kind is LexicalScopeKind.Project or LexicalScopeKind.Global)
        {
            matches = Shadowing(matches, from);
        }

        // checked ahead of the single-match fast path too: a lone Property Let/Set with no parameters
        // at all is invalid on its own (VBC09321), not only when it collides with other accessors.
        if (TryResolvePropertyAccessors(matches) is { } propertyResult)
        {
            return propertyResult;
        }

        if (matches.Length == 1)
        {
            return SymbolResolutionResult.Resolved(matches[0]);
        }

        // a collision inside one module or procedure is a duplicate declaration; one at the
        // project or global tier — members promoted from different modules or references —
        // is an ambiguous name the reference must qualify (VBC09303 vs VBC09301).
        return lexicalScope.Kind is LexicalScopeKind.Project or LexicalScopeKind.Global
            ? SymbolResolutionResult.Ambiguous(matches)
            : SymbolResolutionResult.Duplicate(matches);
    }

    // what shadows: the candidates of the highest reference precedence (ReferencePrecedence), as the code of the origin's project ranks them.
    private static Symbol[] Shadowing(Symbol[] candidates, ProjectOrigin? from)
    {
        var highest = candidates.Min(candidate => ReferencePrecedence.RankOf(candidate, from?.Library, from?.Priorities));
        return [.. candidates.Where(candidate => ReferencePrecedence.RankOf(candidate, from?.Library, from?.Priorities) == highest)];
    }

    // the project tier holds the names every module declares: the namesakes of one module are decided among themselves as they are inside it, and two
    // modules' declarations of the name are still an ambiguous name. Seen from another module, an Enum and a Function of one module is the Function, an Enum
    // and a variable the Enum; an Enum and a Function of two modules, ambiguous (observed in Excel). A module is told by its
    // address, and not by a candidate's parent: the parent of an Enum's constant is the Enum.
    private static IEnumerable<Symbol> ValuesOverEnumsOfEachModule(IEnumerable<Symbol> candidates)
        => candidates.GroupBy(candidate => (Root: candidate.Uri.GetLeftPart(UriPartial.Query), Module: SymbolUri.ModuleNameOf(candidate.Uri))).SelectMany(ValuesOverEnums);

    // an Enum and a procedure of one name in one module: in a value the name is the procedure, even where it qualifies a member of the Enum
    // (`Other = PlayerType.ComputerControlled` beside `Property Get PlayerType() As PlayerType` is an invalid qualifier), and the Enum is a type only. An Enum
    // and a variable or a constant of one name: the name is the Enum, whichever is declared first and whatever their access (`V = 5` is "Expected variable or
    // procedure, not enum type"). Observed in Excel.
    private static IEnumerable<Symbol> ValuesOverEnums(IEnumerable<Symbol> candidates)
    {
        var matches = candidates.ToArray();
        if (!matches.Any(candidate => candidate is VBEnumMemberSymbol))
        {
            return matches;
        }

        return matches.Any(IsProcedure)
            ? matches.Where(candidate => candidate is not VBEnumMemberSymbol)
            : matches.Where(candidate => candidate is VBEnumMemberSymbol);
    }

    internal static bool IsProcedure(Symbol symbol) => symbol is VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol;

    // MS-VBAL §5.6.10 lists no user-defined type, no class module and no event among the default binding context's
    // candidates: a class is a name there only through its predeclared instance (5.2.4.1.2), and an event is only ever raised
    // (RaiseEvent finds it in its class), so an Event and a Sub of one name are no collision (observed in Excel).
    // MS-VBAL §3.4.1: a conditional compilation constant is accessible to cc-expressions only, so it is
    // never a candidate here however the name ranks - `x = Win64` in ordinary source binds nothing.
    private static bool IsValueDeclaration(Symbol symbol)
        => symbol is not (VBUserDefinedTypeMemberSymbol or VBClassModuleSymbol or VBEventMemberSymbol or PrecompilerConstantSymbol);

    private static bool IsConditionalConstant(Symbol symbol) => symbol is PrecompilerConstantSymbol;

    private static bool IsProjectOrProceduralModule(Symbol symbol) => symbol is VBProjectSymbol or VBStandardModuleSymbol;

    // a library's symbol says which library it is of; the enclosing project's say none, as Shadowing reads them.
    private static bool IsOfALibrary(Symbol symbol) => symbol.GetProperty(SymbolProperties.Library) is not null;

    private static bool IsTypeDeclaration(Symbol symbol) => symbol is VBUserDefinedTypeMemberSymbol or VBEnumMemberSymbol;

    private static bool IsProjectOrModule(Symbol symbol) => symbol is VBProjectSymbol or VBModuleSymbol || symbol.Kind is SymbolKindExt.TypeDescriptor;

    // what a type name can resolve to, by ResolveType, ResolveQualifier and ResolveProjectType: each of them takes its candidates from these alone. A tree
    // of these symbols has the scope of every module and project the whole tree has, so a type name resolved in it as seen from a module resolves to what it
    // does in the whole tree. The one exception is an RDForms form's Screen: the tree does not say which modules are such forms. The types the environment host
    // is given are named after their library, so none is resolved from that name alone.
    public static bool IsTypeCandidate(Symbol symbol) => IsTypeDeclaration(symbol) || IsProjectOrModule(symbol);

    // MS-VBAL §5.3.1
    // one representative accessor, the one a read calls: Symbol.CreateUri keys on the name, so Get, Let and Set share one Uri.
    private static SymbolResolutionResult? TryResolvePropertyAccessors(Symbol[] matches)
    {
        if (matches.Any(symbol => symbol is not IVBPropertyMemberSymbol))
        {
            return null;
        }

        VBPropertyGetMemberSymbol? get = null;
        VBPropertyLetMemberSymbol? let = null;
        VBPropertySetMemberSymbol? set = null;
        foreach (var symbol in matches)
        {
            switch (symbol)
            {
                case VBPropertyGetMemberSymbol getSymbol when get is null:
                    get = getSymbol;
                    break;
                case VBPropertyLetMemberSymbol letSymbol when let is null:
                    let = letSymbol;
                    break;
                case VBPropertySetMemberSymbol setSymbol when set is null:
                    set = setSymbol;
                    break;
                default:
                    // a second accessor of the same kind (or an unrecognized IVBPropertyMemberSymbol
                    // implementation) is a genuine duplicate declaration, not a multi-accessor property.
                    return null;
            }
        }

        var property = Static.PropertyBinding.Bind(matches, Static.PropertyUse.Read);
        if (property is null)
        {
            return null;
        }

        // MS-VBAL §5.3.1.5: value-param is never bracketed in property-parameters, so it is always
        // mandatory - a Property Let/Set with no parameters at all has none to receive the assigned
        // value. Checked on its own, ahead of IsConsistentProperty, so it fires for a lone accessor too.
        if (let is { Parameters.Length: 0 } || set is { Parameters.Length: 0 })
        {
            return SymbolResolutionResult.ArgumentRequiredForPropertyLetOrSet(matches);
        }

        return IsConsistentProperty(get, let, set)
            ? SymbolResolutionResult.Resolved(property)
            : SymbolResolutionResult.InconsistentPropertyAccessors(matches);
    }

    // MS-VBAL §5.3.1.7: property declarations sharing a name must have equivalent parameter lists -
    // the same number of index parameters, each with the same name, declared type, and parameter
    // mechanism (implicit vs explicit ByRef is not a difference); a property let declaration and a
    // property-get-declaration sharing a name must have the same declared type; a property set
    // declaration's value parameter must be typed Object, Variant, or a named class. The real compiler
    // also rejects an Optional or ParamArray index parameter the moment a property has more than one
    // accessor - only a Get-only property may declare one. That consequence is not spelled out verbatim
    // in the spec text above, but is confirmed by the compiler's own error wording.
    private static bool IsConsistentProperty(VBPropertyGetMemberSymbol? get, VBPropertyLetMemberSymbol? let, VBPropertySetMemberSymbol? set)
    {
        IVBPropertyMemberSymbol?[] accessors = [get, let, set];
        var present = accessors.Where(accessor => accessor is not null).Select(accessor => accessor!).ToArray();
        if (present.Length < 2)
        {
            return true; // a single accessor has nothing to be inconsistent with.
        }

        var indexParameterLists = present.Select(IndexParametersOf).ToArray();
        if (indexParameterLists.Any(parameters => parameters.Any(parameter => parameter.IsOptional || parameter is ParamArrayParameterSymbol)))
        {
            return false;
        }

        for (var i = 1; i < indexParameterLists.Length; i++)
        {
            if (!HaveEquivalentParameters(indexParameterLists[0], indexParameterLists[i]))
            {
                return false;
            }
        }

        if (get is not null && let is not null && !SameDeclaredType(get.ResolvedType, ValueTypeOf(let)))
        {
            return false;
        }

        // VBUnknownType (not yet resolved/modeled) can't be shown to violate this rule either, so it's
        // deferred rather than flagged - same convention as SetCoercionStaticSemantics.IsSetCoercionInvalid.
        return set is null || ValueTypeOf(set) is VBUnknownType or VBObjectType or VBVariantType or VBClassType;
    }

    private static IReadOnlyList<VBParameterSymbol> IndexParametersOf(IVBPropertyMemberSymbol accessor) => accessor switch
    {
        VBPropertyGetMemberSymbol getAccessor => getAccessor.Parameters,
        VBPropertyLetMemberSymbol letAccessor => letAccessor.Parameters.Take(Math.Max(0, letAccessor.Parameters.Length - 1)).ToArray(),
        VBPropertySetMemberSymbol setAccessor => setAccessor.Parameters.Take(Math.Max(0, setAccessor.Parameters.Length - 1)).ToArray(),
        _ => [],
    };

    private static VBType ValueTypeOf(VBPropertyLetMemberSymbol let) => let.Parameters.Length > 0 ? let.Parameters[^1].ResolvedType : VBUnknownType.TypeInfo;

    private static VBType ValueTypeOf(VBPropertySetMemberSymbol set) => set.Parameters.Length > 0 ? set.Parameters[^1].ResolvedType : VBUnknownType.TypeInfo;

    private static bool HaveEquivalentParameters(IReadOnlyList<VBParameterSymbol> a, IReadOnlyList<VBParameterSymbol> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Name, b[i].Name, StringComparison.OrdinalIgnoreCase)
                || !SameDeclaredType(a[i].ResolvedType, b[i].ResolvedType)
                || IsByRef(a[i].ParameterKind) != IsByRef(b[i].ParameterKind))
            {
                return false;
            }
        }

        return true;
    }

    // A class/UDT/Enum type is identified by the symbol that declares it, not its bare Name: two
    // distinct types can share a simple name - different modules of the same project, or two entirely
    // different referenced projects/libraries (Excel.Range vs Word.Range - not workspace types, but the
    // same shape applies to VBProject1.Class1 vs VBProject2.Class1). SemanticId is the safe, already-
    // established identity accessor for this (Uri.AbsoluteUri, ordinal - Uri's own Equals/GetHashCode
    // ignore Fragment, which is where a Symbol's real identity lives). An intrinsic type owns no
    // symbol at all, so there is no such ambiguity to guard against - its Name is canonical there, but for
    // a LongPtr, which equals the type it is an alias of (MS-VBAL §2.2).
    // VBUnknownType (not yet resolved/modeled) on either side can't be shown to be a mismatch, so it's
    // deferred (treated as matching) rather than flagged - same convention as
    // SetCoercionStaticSemantics.IsSetCoercionInvalid.
    private static bool SameDeclaredType(VBType a, VBType b) => (a, b) switch
    {
        (VBUnknownType, _) or (_, VBUnknownType) => true,
        _ => (OwningSymbolOf(a), OwningSymbolOf(b)) switch
        {
            ({ } symbolA, { } symbolB) => symbolA.SemanticId == symbolB.SemanticId,
            (null, null) => a.Equals(b) || string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
            _ => false,
        },
    };

    private static Symbol? OwningSymbolOf(VBType type) => type switch
    {
        VBClassType classType => classType.Symbol,
        VBUserDefinedType userDefinedType => userDefinedType.Symbol,
        VBEnumType enumType => enumType.Symbol,
        _ => null,
    };

    private static bool IsByRef(ParameterKind kind) => kind is ParameterKind.ImplicitByRef or ParameterKind.ExplicitByRef;
}
