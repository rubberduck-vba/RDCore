using System.Globalization;
using System.Resources;
using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;

namespace RDCore.LanguageServer.Services.Refactoring;

// what a rename leaves behind in the projects that reference the one that declares the symbol, whose text it does not edit. A symbol has the same identity in
// a project that references its own (ReferencedProjectSymbols), so a name of that project's own is never taken for it.
internal static class RenameElsewhere
{
    // a place that names the symbol, or, when it is not known, one that could.
    internal readonly record struct Use(Uri Module, SourcePosition Position, bool IsKnown);

    private static readonly ResourceManager Messages = new("RDCore.LanguageServer.Services.Refactoring.RenameMessages", typeof(RenameElsewhere).Assembly);

    public static string Message(string name, string place)
        => string.Format(CultureInfo.CurrentUICulture, Messages.GetString("Rename_UsedByAnotherProject", CultureInfo.CurrentUICulture)!, name, place);

    // the symbols a rename renames, when code of another project can name one of them (MS-VBAL §5.2.3): none for a local, a label or a private name. The
    // accessors of a property are renamed together, so one that is accessible is enough.
    public static IReadOnlyList<Symbol> SharedSymbolsOf(RenameContext context, RenameTarget target)
    {
        Symbol[] symbols = [.. target.Symbols.Select(id => NameOccurrences.SymbolOf(context, id)).OfType<Symbol>()];
        return symbols.Any(symbol => IsAccessible(context, symbol)) ? symbols : [];
    }

    // a parameter is named (Depth(metres:=1)) where its procedure is, a field where its Type is, and a constant of an Enum where the Enum is.
    private static bool IsAccessible(RenameContext context, Symbol symbol)
    {
        if (symbol is VBModuleSymbol own)
        {
            return ReferencedProjectSymbols.IsAccessible(own);
        }

        var member = symbol is VBParameterSymbol or VBUserDefinedTypeFieldSymbol or VBEnumConstMemberSymbol
            ? NameOccurrences.SymbolOf(context, new SemanticId(symbol.ParentUri))
            : symbol;
        return member is not null && NameOccurrences.SymbolOf(context, new SemanticId(member.ParentUri)) is VBModuleSymbol module
            && ReferencedProjectSymbols.IsAccessible(member, module);
    }

    // the first place of a referencing project that names one of the symbols, or else the first whose meaning is not known and could be one of them.
    public static Use? UseIn(RenameContext context, IReadOnlyList<Symbol> symbols, string name)
    {
        var ids = symbols.Select(symbol => symbol.SemanticId).ToHashSet();

        // the default instance of a class (MS-VBAL §5.2.4.1.2) is named by its class: after its project's name it has this address; alone, it is the instance
        // the name resolves to, below.
        ids.UnionWith(symbols.OfType<VBClassModuleSymbol>().Select(type => new SemanticId(SymbolUri.DefaultInstance(type.Uri))));
        var procedures = symbols.OfType<VBParameterSymbol>().Select(parameter => new SemanticId(parameter.ParentUri)).ToHashSet();

        var found = NameOccurrences.Find(context, name, context.Modules);
        foreach (var occurrence in found.Occurrences.Concat(found.LikelyKeys))
        {
            // MS-VBAL §5.6.13.1: a named argument is of the procedure called. A late-bound access, or a key that may be a control's
            // (f!Text1), is a use when what is known of the object says so.
            if (occurrence.Meaning is { } meaning && ids.Contains(meaning)
                || occurrence.Kind is OccurrenceKind.Name && IsDefaultInstance(context, ids, occurrence, name)
                || occurrence is { Kind: OccurrenceKind.NamedArgument, Callee: { Fact: { Binding: { } called } } } && procedures.Contains(called)
                || RenameBinding.LateBoundMatchOf(context, symbols, occurrence) is RenameBinding.LateBoundMatch.Backed)
            {
                return new(occurrence.Document ?? occurrence.Module, occurrence.Range.Start, IsKnown: true);
            }
        }

        // MS-VBAL §5.3.1.8, §5.3.1.9: a handler (ship_Sunk) and an implementation (IShape_Area) are named after the event or the member of the other project.
        foreach (var module in context.Modules.Where(module => module.Source.Contains(name, StringComparison.OrdinalIgnoreCase)))
        {
            if (NameOccurrences.SymbolOf(context, new SemanticId(module.Module)) is VBClassModuleSymbol owner
                && SymbolRename.BindingsOf(context, owner).Values.FirstOrDefault(binding => binding.Bound is { } member && ids.Contains(member)) is { } bound
                && NameOccurrences.SymbolOf(context, bound.Member) is WorkspaceSymbol procedure)
            {
                return new(module.Document, procedure.PrimarySelectionRange.Start, IsKnown: true);
            }
        }

        // as in one project (SymbolRename.Plan): any member whose object is not known, and any other name where one of the symbols is in scope.
        foreach (var unknown in found.Unknown)
        {
            if (unknown.Kind is OccurrenceKind.Member || unknown.Kind is not OccurrenceKind.String
                && symbols.Any(symbol => RenameBinding.ChainIndex(unknown.Scope, symbol) < int.MaxValue))
            {
                return new(unknown.Document ?? unknown.Module, unknown.Range.Start, IsKnown: false);
            }
        }

        return null;
    }

    private static bool IsDefaultInstance(RenameContext context, HashSet<SemanticId> ids, NameOccurrence occurrence, string name)
        => context.Resolver.ResolveValue(name, ScopeKind.Local, occurrence.Scope.Uri).Symbol is VBPredeclaredInstanceSymbol { ClassModule: var type }
            && ids.Contains(type.SemanticId);
}
