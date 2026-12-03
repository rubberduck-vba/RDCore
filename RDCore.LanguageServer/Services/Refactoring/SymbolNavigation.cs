using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using System.Globalization;
using RDCore.SDK.Semantics.Refactoring;

namespace RDCore.LanguageServer.Services.Refactoring;

public sealed record class SymbolSite(Uri Module, SourceRange Range, SourceRange SelectionRange)
{
    // the document of the part of the module the ranges are in (RD-VBAL §5.1, RenameModule.Document); null where it is not known.
    public Uri? Document { get; init; }

    // what names the part it is in (RenameModule.Key).
    public string Key => RenameModule.KeyOf(Module, Document ?? Module);
}

public sealed record class SymbolNavigationTarget(SourceRange Origin, Symbol Symbol, IReadOnlyList<SymbolSite> Sites)
{
    // RD-VBAL §2.6.1
    public IReadOnlyList<SymbolSite> Unresolved { get; init; } = [];

    public string? IncompleteMessage(Func<Uri, SourcePosition, string>? locate = null, CultureInfo? culture = null)
    {
        if (Unresolved is not [var first, ..])
        {
            return null;
        }

        var where = locate?.Invoke(first.Document ?? first.Module, first.Range.Start)
            ?? $"{SymbolUri.ModuleNameOf(first.Module)} {first.Range.Start.Line + 1}:{first.Range.Start.Character + 1}";
        return SymbolTexts.ReferencesIncomplete(Symbol.Name, where, culture);
    }
}

// a name is bound the way a rename binds it, so a navigation finds what a rename renames.
// an #If branch whose state is not known counts as compiled; a late-bound member refers to no known symbol, and leads nowhere.
// the document of each method names the part of a module of parts (RD-VBAL §5.1) the position is in; null for the first part at the address.
public static class SymbolNavigation
{
    public static SymbolNavigationTarget? DefinitionsAt(RenameContext context, Uri module, SourcePosition position, Uri? document = null)
    {
        if (RenameBinding.SymbolAt(context, module, position, document) is not { } named)
        {
            return null;
        }

        var (origin, symbol) = named;
        IReadOnlyList<SymbolSite> sites = NameOccurrences.IsDeclaredBy(context, symbol)
            ? [.. RenameBinding.DefinedTogether(context, symbol).SelectMany(Definitions).OrderBy(site => site.Range.Start)]
            : [];
        return new SymbolNavigationTarget(origin, symbol, sites);
    }

    // the first declaration written, of every #If branch and property procedure: the same whatever branch the precompiler compiles.
    public static SymbolNavigationTarget? DeclarationAt(RenameContext context, Uri module, SourcePosition position, Uri? document = null)
    {
        if (RenameBinding.SymbolAt(context, module, position, document) is not { } named)
        {
            return null;
        }

        var (origin, symbol) = named;
        IReadOnlyList<SymbolSite> sites = NameOccurrences.IsDeclaredBy(context, symbol)
            && RenameBinding.DefinedTogether(context, symbol).SelectMany(Sites).OrderBy(site => site.Site.Range.Start).FirstOrDefault() is { Site: { } first }
            ? [first]
            : [];
        return new SymbolNavigationTarget(origin, symbol, sites);
    }

    // MS-VBAL §5.3.1.7, §5.6.2.1: every use of the symbol's name, the result a Function or a Property Get assigns or reads in its own body included.
    public static SymbolNavigationTarget? ReferencesAt(
        RenameContext context, Uri module, SourcePosition position, bool includeDeclaration = true, Uri? document = null)
        => NamesOf(context, module, document, position, includeDeclaration, byAccess: true, includeResults: true);

    // what uses the symbol, as a lens counts it: its references, except the result a Function or a Property Get assigns or reads in its own body, which is
    // no use of the procedure: one that only sets its result is called by nothing.
    public static SymbolNavigationTarget? UsersAt(RenameContext context, Uri module, SourcePosition position, Uri? document = null)
        => NamesOf(context, module, document, position, includeDeclaration: false, byAccess: true, includeResults: false);

    public static SymbolNavigationTarget? OccurrencesAt(RenameContext context, Uri module, SourcePosition position, Uri? document = null)
        => NamesOf(context, module, document, position, includeDeclaration: true, byAccess: false, includeResults: true);

    // a call through an interface binds to the interface's member (MS-VBAL §5.2.4.2): it is a reference of that member, and of none of the procedures that
    // implement it, which Go to Implementation finds.
    private static SymbolNavigationTarget? NamesOf(
        RenameContext context, Uri module, Uri? document, SourcePosition position, bool includeDeclaration, bool byAccess, bool includeResults)
    {
        if (RenameBinding.SymbolAt(context, module, position, document) is not { } named)
        {
            return null;
        }

        // the part the position is in, whose document the origin is a position of.
        var here = context.Modules.FirstOrDefault(candidate => candidate.Is(module, document));

        var (origin, symbol) = named;
        var together = RenameBinding.DefinedTogether(context, symbol).ToList();
        var symbols = together.Select(defined => defined.SemanticId).ToHashSet();
        var isType = symbol is VBModuleSymbol or VBUserDefinedTypeMemberSymbol or VBEnumMemberSymbol;
        var found = NameOccurrences.Find(context, symbol.Name, context.Modules);
        var occurrences = found.Occurrences;

        // how each part's names are used, found once per part.
        var assigned = new Dictionary<string, IReadOnlyDictionary<SourcePosition, NameAccess>>(StringComparer.Ordinal);
        NameAccess AccessOf(Uri at, Uri? written, SourcePosition start)
        {
            var key = RenameModule.KeyOf(at, written ?? at);
            if (!assigned.TryGetValue(key, out var names))
            {
                names = context.Modules.FirstOrDefault(candidate => candidate.Is(at, written)) is { } source
                    ? NameOccurrences.AssignedIn(source)
                    : new Dictionary<SourcePosition, NameAccess>();
                assigned[key] = names;
            }

            return names.TryGetValue(start, out var access) ? access : NameAccess.Read;
        }

        // the procedure of a property that is referred to: the one whose name is declared there, or the one the name there calls - its Get, for the result
        // its Get assigns; a property that has no such procedure is referred to by no use.
        NameAccess? called = null;
        SemanticId? accessor = null;
        if (byAccess && AccessorOf(symbol) is { } declared)
        {
            var declares = occurrences.Any(occurrence => occurrence.Kind == OccurrenceKind.Declaration
                && occurrence.Key == RenameModule.KeyOf(module, here?.Document ?? module) && occurrence.Range == origin);
            called = declares ? declared : AccessOf(module, here?.Document, origin.Start) is var used && used != NameAccess.Result ? used : NameAccess.Read;
            accessor = together.FirstOrDefault(defined => AccessorOf(defined) == called)?.SemanticId;
        }

        var sites = new List<SymbolSite>();
        foreach (var occurrence in occurrences)
        {
            var declaration = occurrence.Kind is OccurrenceKind.Declaration || (byAccess && occurrence.Kind is OccurrenceKind.Attribute);
            if (declaration && !includeDeclaration)
            {
                continue;
            }

            // a name that means no value where it is written is the type it names: a class that is created with New.
            var refers = occurrence.Binding is { } binding
                ? symbols.Contains(binding)
                : isType && occurrence.Scope is { } scope && RenameBinding.IsTheType(context, symbol, scope.Uri);
            if (refers && byAccess)
            {
                refers = occurrence.Kind switch
                {
                    OccurrenceKind.Declaration => called is null || occurrence.Binding == accessor,
                    OccurrenceKind.Attribute => true,
                    // the result a Function or a Property Get assigns or reads is the procedure's own name, listed as its calls are; a property's is a read,
                    // so a use of its Property Get.
                    _ => AccessOf(occurrence.Module, occurrence.Document, occurrence.Range.Start) is var access
                        && (includeResults || access != NameAccess.Result)
                        && (called is null || (accessor is not null && (access == NameAccess.Result ? NameAccess.Read : access) == called)),
                };
            }

            if (refers)
            {
                sites.Add(new SymbolSite(occurrence.Module, occurrence.Range, occurrence.Range) { Document = occurrence.Document });
            }
        }

        if (isType)
        {
            foreach (var source in context.Modules.Where(candidate => candidate.Source.Contains(symbol.Name, StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var (name, range) in NameOccurrences.TypeNamesIn(source))
                {
                    if (string.Equals(name, symbol.Name, StringComparison.OrdinalIgnoreCase)
                        && RenameBinding.IsTheType(context, symbol, NameOccurrences.ScopeOf(context, source, range.Start).Uri))
                    {
                        sites.Add(new SymbolSite(source.Module, range, range) { Document = source.Document });
                    }
                }
            }
        }

        // a name written as the symbol's whose meaning is not known, where the symbol could be what it means, as a rename refuses it.
        var unresolved = found.Unknown
            .Where(unknown => unknown.Kind == OccurrenceKind.Member || together.Any(defined => RenameBinding.ChainIndex(unknown.Scope, defined) < int.MaxValue))
            .Select(unknown => new SymbolSite(unknown.Module, unknown.Range, unknown.Range) { Document = unknown.Document });
        return new SymbolNavigationTarget(origin, symbol, Ordered(sites)) { Unresolved = Ordered(unresolved) };
    }

    private static IReadOnlyList<SymbolSite> Ordered(IEnumerable<SymbolSite> sites)
        => [.. sites
            .DistinctBy(site => (site.Key, site.Range))
            .OrderBy(site => site.Key, StringComparer.Ordinal)
            .ThenBy(site => site.Range.Start)];

    // what calls a procedure of a property: a read calls its Get, a Let-assignment its Let, a Set-assignment its Set; null for anything else.
    private static NameAccess? AccessorOf(Symbol symbol) => symbol switch
    {
        VBPropertyGetMemberSymbol => NameAccess.Read,
        VBPropertyLetMemberSymbol => NameAccess.Let,
        VBPropertySetMemberSymbol => NameAccess.Set,
        _ => null,
    };

    public static SymbolNavigationTarget? TypeDefinitionAt(RenameContext context, Uri module, SourcePosition position, Uri? document = null)
    {
        if (RenameBinding.SymbolAt(context, module, position, document) is not { } named)
        {
            return null;
        }

        var (origin, symbol) = named;
        var type = symbol is VBModuleSymbol or VBUserDefinedTypeMemberSymbol or VBEnumMemberSymbol ? symbol : TypeSymbolOf(symbol);
        IReadOnlyList<SymbolSite> sites = type is not null && NameOccurrences.IsDeclaredBy(context, type) ? Definitions(type) : [];
        return new SymbolNavigationTarget(origin, symbol, sites);
    }

    // MS-VBAL §5.2.4.2
    public static SymbolNavigationTarget? ImplementationsAt(RenameContext context, Uri module, SourcePosition position, Uri? document = null)
    {
        if (RenameBinding.SymbolAt(context, module, position, document) is not { } named)
        {
            return null;
        }

        var (origin, symbol) = named;
        var sites = new List<SymbolSite>();
        if (symbol is VBClassModuleSymbol implemented)
        {
            foreach (var implementer in ImplementersOf(context, implemented))
            {
                // the ranges are of the directives, one for each name written; the interfaces also have the one every class implements implicitly.
                var index = implementer.ImplementedInterfaceNames.ToList()
                    .FindIndex(name => string.Equals(VBProjectSymbol.SplitWrittenName(name).Name, implemented.Name, StringComparison.OrdinalIgnoreCase));
                var location = index >= 0 && index < implementer.ImplementedInterfaceLocations.Length
                    ? implementer.ImplementedInterfaceLocations[index]
                    : (SourceLocation?)null;
                var range = location?.Range ?? default;
                sites.Add(new SymbolSite(NameOccurrences.ModuleOf(implementer.Uri), range, range) { Document = location?.Uri });
            }
        }
        else if (symbol is VBTypeMemberSymbol)
        {
            foreach (var member in RenameBinding.DefinedTogether(context, symbol).OfType<VBTypeMemberSymbol>())
            {
                sites.AddRange(ImplementationsOf(context, member).SelectMany(Definitions));
            }
        }

        return new SymbolNavigationTarget(origin, symbol, Ordered(sites));
    }

    // whether the member named at a position is a member of a class that a class of the workspace implements as an interface.
    internal static bool IsInterfaceMemberAt(RenameContext context, Uri module, SourcePosition position, Uri? document = null)
        => RenameBinding.SymbolAt(context, module, position, document) is { Symbol: VBTypeMemberSymbol member }
            && NameOccurrences.SymbolOf(context, new SemanticId(NameOccurrences.ModuleOf(member.Uri))) is VBClassModuleSymbol owner
            && ImplementersOf(context, owner).Any();

    // the members of interfaces that the procedure named at a position implements (MS-VBAL §5.3.1.9), each with where it is declared.
    internal static IReadOnlyList<ImplementedMember> ImplementedAt(RenameContext context, Uri module, SourcePosition position, Uri? document = null)
        => RenameBinding.SymbolAt(context, module, position, document) is { Symbol: VBTypeMemberSymbol procedure }
            ? [.. InterfaceMembersImplementedBy(context, procedure)
                .Select(member => (Member: member, Sites: Definitions(member)))
                .Where(found => found.Sites.Count > 0)
                .Select(found => new ImplementedMember(SymbolUri.ModuleNameOf(NameOccurrences.ModuleOf(found.Member.Uri)), found.Member.Name,
                    found.Sites[0]))]
            : [];

    // the classes of the workspace that implement a class as an interface.
    internal static IEnumerable<VBClassModuleSymbol> ImplementersOf(RenameContext context, VBClassModuleSymbol implemented)
        => context.Modules
            .Select(candidate => NameOccurrences.SymbolOf(context, new SemanticId(candidate.Module)))
            .OfType<VBClassModuleSymbol>()
            .Where(candidate => candidate.ImplementedInterfaces.Any(implementedBy => implementedBy.SemanticId == implemented.SemanticId));

    // the procedure of each class of the workspace that implements a member of a class it implements as an interface.
    private static IEnumerable<Symbol> ImplementationsOf(RenameContext context, VBTypeMemberSymbol member)
        => NameOccurrences.SymbolOf(context, new SemanticId(NameOccurrences.ModuleOf(member.Uri))) is VBClassModuleSymbol owner
            ? ImplementersOf(context, owner).Select(implementer => implementer.FindImplementation(owner, member, AccessOf(member))).OfType<Symbol>()
            : [];

    // the members of the interfaces of its class that a procedure implements (MS-VBAL §5.3.1.9): each one whose implementation it is.
    private static IEnumerable<Symbol> InterfaceMembersImplementedBy(RenameContext context, VBTypeMemberSymbol procedure)
    {
        if (NameOccurrences.SymbolOf(context, new SemanticId(NameOccurrences.ModuleOf(procedure.Uri))) is not VBClassModuleSymbol owner)
        {
            yield break;
        }

        foreach (var implemented in owner.ImplementedInterfaces)
        {
            foreach (var member in implemented.DefaultInterfaceMembers.OfType<VBTypeMemberSymbol>())
            {
                if (owner.FindImplementation(implemented, member, AccessOf(member)) is { } implementation
                    && implementation.SemanticId == procedure.SemanticId)
                {
                    yield return NameOccurrences.SymbolOf(context, member.SemanticId) ?? member;
                }
            }
        }
    }

    // which procedure of an implementation implements an accessor of a property: the one of its kind.
    private static ImplementationAccess AccessOf(VBTypeMemberSymbol member) => member switch
    {
        VBPropertyLetMemberSymbol => ImplementationAccess.Let,
        VBPropertySetMemberSymbol => ImplementationAccess.Set,
        _ => ImplementationAccess.Get,
    };

    // the class, Type or Enum a value is declared as - an array's items' - as the type knows it.
    private static Symbol? TypeSymbolOf(Symbol symbol)
    {
        var type = symbol is ITypedSymbol typed ? typed.ResolvedType : null;
        while (type is VBArrayType array)
        {
            type = array.ItemType;
        }

        return type switch
        {
            VBClassType @class => @class.Symbol,
            VBUserDefinedType udt => udt.Symbol,
            VBEnumType @enum => @enum.Symbol,
            _ => null,
        };
    }

    // the sites of a symbol that are compiled, or every site where none is; a module is defined by its whole document.
    private static IReadOnlyList<SymbolSite> Definitions(Symbol symbol)
    {
        var sites = Sites(symbol);
        var compiled = sites.Where(site => site.State != DefinitionState.Dead).ToList();
        return [.. (compiled.Count > 0 ? compiled : sites).Select(site => site.Site)];
    }

    // every site of a symbol, compiled or not, in the order written; a module's is its document.
    private static IReadOnlyList<(SymbolSite Site, DefinitionState State)> Sites(Symbol symbol)
    {
        var declaring = NameOccurrences.ModuleOf(symbol.Uri);
        if (symbol is not WorkspaceSymbol declared)
        {
            return symbol is VBModuleSymbol ? [(new SymbolSite(declaring, default, default), DefinitionState.Live)] : [];
        }

        return [.. declared.AllDefinitions
            .Select(definition => (
                new SymbolSite(declaring, definition.Range, definition.SelectionRange) { Document = declared.DocumentUri }, definition.State))
            .OrderBy(site => site.Item1.Range.Start)];
    }

    private static bool Contains(SourceRange range, SourcePosition position) => range.Start <= position && position <= range.End;
}
