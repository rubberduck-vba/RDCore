using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using System.Collections.Immutable;
using System.Globalization;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.LanguageServer.Services.Refactoring;

public sealed record class RenameRefusal(RenameRefusalKind Kind, string Name, string? Other = null, Uri? Module = null, SourcePosition Position = default)
{
    // the document of the part of the module the position is in (RenameModule.Document), which a locator names it by; null where it is not known.
    public Uri? Document { get; init; }

    public string ToMessage(Func<Uri, SourcePosition, string>? locate = null, CultureInfo? culture = null)
        => RefactoringTitles.RenameRefusal(
            Kind, Name, Other, Module is null ? null : locate is null ? DefaultLocation(Module, Position) : locate(Document ?? Module, Position), culture);

    private static string DefaultLocation(Uri module, SourcePosition position)
        => $"{SymbolUri.ModuleNameOf(module)} {position.Line + 1}:{position.Character + 1}";
}

// a line label is no symbol: Symbols is empty, and the label is renamed in its procedure.
public sealed record class RenameTarget(string Name, Uri Module, SourceRange Range, ImmutableArray<SemanticId> Symbols, bool IsLabel = false)
{
    // the document of the part of the module the range is in (RenameModule.Document); null where it is not known.
    public Uri? Document { get; init; }
}

// MS-VBAL §6.1.2.8.1.1, §5.6.12
// the document is that of the part of the module the range is in (RenameModule.Document); null where it is not known.
public readonly record struct RenameEdit(
    Uri Module, SourceRange Range, string NewText, bool IsInString = false, bool IsLateBound = false, bool IsBacked = false, Uri? Document = null)
{
    // what names the part it edits (RenameModule.Key).
    public string Key => RenameModule.KeyOf(Module, Document ?? Module);
}

public sealed record class RenamePreparation(RenameTarget? Target, RenameRefusal? Refusal);

public sealed record class RenamePlan(ImmutableArray<RenameEdit> Edits, RenameRefusal? Refusal)
{
    public bool IsValid => Refusal is null;

    // a module that is renamed, whose file is renamed with it when the file is named after it.
    public Uri? Module { get; init; }

    // the name of the workspace's project that is renamed, which its project file writes.
    public string? Project { get; init; }

    // a UserForm's control that is renamed, whose name the form's .frx keeps: the form's module, and the control's name there.
    public (Uri Form, string Name)? Control { get; init; }
}

// a name whose meaning cannot be told is refused, never guessed at; late-bound and in-string edits are flagged for the user to confirm, since only the running
// code knows what they name.
// MS-VBAL §5.6.10, §5.6.12
public static class SymbolRename
{
    // the document names the part of a module of parts (RD-VBAL §5.1) the position is in; null for the first part at the address. The target is of that part.
    public static RenamePreparation Prepare(RenameContext context, Uri module, SourcePosition position, Uri? document = null)
    {
        var source = context.Modules.FirstOrDefault(candidate => candidate.Is(module, document));
        var prepared = PrepareIn(context, module, position, source);
        return prepared.Target is { } target && source is not null ? prepared with { Target = target with { Document = source.Document } } : prepared;
    }

    private static RenamePreparation PrepareIn(RenameContext context, Uri module, SourcePosition position, RenameModule? source)
    {
        if (source is { } labelled
            && LabelRename.At(labelled, position) is { } label)
        {
            return new(new RenameTarget(label.Name, module, label.Here, [], IsLabel: true), null);
        }

        if (source is null)
        {
            return new(null, new RenameRefusal(RenameRefusalKind.NoName, string.Empty));
        }

        // the module's own name, in its VB_Name attribute.
        if (NameOccurrences.SymbolOf(context, new SemanticId(module)) is VBModuleSymbol self
            && VbNameRange(context, self) is { } attribute && Contains(attribute.Range, position))
        {
            return PrepareType(context, module, attribute.Range, self);
        }

        // the event a RaiseEvent raises, which it names (MS-VBAL §5.4.2.20).
        if (RaisedEventAt(context, source, position) is { } raised)
        {
            return RefusalOf(context, raised.Event) is { } refused
                ? new(null, refused)
                : new(new RenameTarget(raised.Event.Name, module, raised.Range, [raised.Event.SemanticId]), null);
        }

        if (NameOccurrences.NameAt(source, position) is not { } name)
        {
            // the name of a type in an As clause.
            return NameOccurrences.TypeNameAt(source, position) is { } typeName
                && context.Resolver.ResolveType(typeName.Name, ScopeKind.Local, NameOccurrences.ScopeOf(context, source, position).Uri).Symbol is { } named
                ? PrepareType(context, module, typeName.Range, named)
                : new(null, new RenameRefusal(RenameRefusalKind.NoName, string.Empty));
        }

        var found = NameOccurrences.Find(context, name, [source]);
        if (found.Unknown.Any(occurrence => Contains(occurrence.Range, position)))
        {
            return new(null, new RenameRefusal(RenameRefusalKind.Unresolved, name, Module: module, Position: position));
        }

        var here = found.Occurrences.FirstOrDefault(occurrence => Contains(occurrence.Range, position));
        if (here.Binding is not { } binding || NameOccurrences.SymbolOf(context, binding) is not { } symbol)
        {
            // a name that means no value where it is written can be that of a type: a class that is created, an Enum whose member is qualified by it.
            return here.Scope is { } scope && context.Resolver.ResolveType(name, ScopeKind.Local, scope.Uri).Symbol is { } type
                ? PrepareType(context, module, here.Range, type)
                : new(null, new RenameRefusal(RenameRefusalKind.NotDeclaredByWorkspace, name));
        }

        // the default instance of a class (VB_PredeclaredId, MS-VBAL §5.2.4.1.2) is named by its class: renaming it renames the class.
        if (symbol is VBPredeclaredInstanceSymbol { ClassModule: var predeclaring })
        {
            symbol = NameOccurrences.SymbolOf(context, predeclaring.SemanticId) ?? predeclaring;
        }

        if (IsType(symbol))
        {
            return PrepareType(context, module, here.Range, symbol);
        }

        // a procedure bound to what it implements or handles: the part of its name the position is in names what is renamed.
        if (BoundPartAt(context, module, symbol, here.Range, position) is { } part)
        {
            return part;
        }

        if (RefusalOf(context, symbol) is { } refusal)
        {
            return new(null, refusal);
        }

        return new(new RenameTarget(symbol.Name, module, here.Range, [.. RenamedTogether(context, symbol).Select(renamed => renamed.SemanticId)]), null);
    }

    private static RenamePreparation PrepareType(RenameContext context, Uri module, SourceRange range, Symbol type)
        => RefusalOf(context, type) is { } refusal
            ? new(null, refusal)
            : new(new RenameTarget(type.Name, module, range, [type.SemanticId]), null);

    // MS-VBAL §5.3.1.8, §5.3.1.9: a handler is named for its source and the event it handles, an implementation for its interface and the member it
    // implements. Before the underscore, the name is the source's or the interface's; after it, the event's or the member's.
    private static RenamePreparation? BoundPartAt(RenameContext context, Uri module, Symbol procedure, SourceRange range, SourcePosition position)
    {
        if (!IsProcedure(procedure) || range.Start.Line != range.End.Line
            || NameOccurrences.SymbolOf(context, new SemanticId(procedure.ParentUri)) is not VBClassModuleSymbol owner
            || BindingOf(context, owner, procedure) is not { } binding)
        {
            return null;
        }

        // a source the workspace does not declare (the class of Class_Initialize, a form's own, a document's host, a library's interface), or that its class
        // names rather than its own name: neither part is renamed.
        if (NameOccurrences.SymbolOf(context, binding.Source) is not { } source || !NameOccurrences.IsDeclaredBy(context, source)
            || !IsNamedFor(procedure, source))
        {
            return null;
        }

        var split = source.Name.Length;
        var start = range.Start;

        // after the underscore, the name is the event's or the member's, which is renamed when the workspace declares it. When it does not (a library's
        // event, a control's), the source is the one part of the name the workspace declares, and the rename at either part renames it.
        if (position.Character - start.Character > split && binding.Bound is { } bound && NameOccurrences.SymbolOf(context, bound) is { } member
            && NameOccurrences.IsDeclaredBy(context, member))
        {
            var suffix = new SourceRange(new SourcePosition(start.Line, start.Character + split + 1), range.End);
            return RefusalOf(context, member) is { } refusal
                ? new(null, refusal)
                : new(new RenameTarget(member.Name, module, suffix, [.. RenamedTogether(context, member).Select(renamed => renamed.SemanticId)]), null);
        }

        var prefix = new SourceRange(start, new SourcePosition(start.Line, start.Character + split));
        return source is VBClassModuleSymbol implemented
            ? PrepareType(context, module, prefix, implemented)
            : RefusalOf(context, source) is { } refused ? new(null, refused) : new(new RenameTarget(source.Name, module, prefix, [source.SemanticId]), null);
    }

    // what the members of a class are bound to (MS-VBAL §5.3.1.8, §5.3.1.9, §5.3.1.10): the events of its form, as its designer has them, and of its host,
    // for a document module, included.
    internal static IReadOnlyDictionary<SemanticId, DeclarationBinding> BindingsOf(RenameContext context, VBClassModuleSymbol owner)
    {
        var at = NameOccurrences.ModuleOf(owner.Uri).AbsoluteUri;
        var designer = context.Modules.FirstOrDefault(candidate => candidate.Module.AbsoluteUri == at)?.Designer;
        return MemberRoles.BindingsOf(owner, context.Resolver, designer, DocumentModuleFact.Of(owner, context.Resolver));
    }

    internal static DeclarationBinding? BindingOf(RenameContext context, VBClassModuleSymbol owner, Symbol procedure)
        => BindingsOf(context, owner).GetValueOrDefault(procedure.SemanticId);

    // the part of a bound procedure's name before the underscore is its source's own name, unless its class names it (Class_Initialize, UserForm_Click).
    private static bool IsNamedFor(Symbol procedure, Symbol source)
        => procedure.Name.Length > source.Name.Length + 1 && procedure.Name[source.Name.Length] == '_'
            && procedure.Name.StartsWith(source.Name, StringComparison.OrdinalIgnoreCase);

    // where a RaiseEvent names the event it raises: the event of its class by that name.
    private static (VBEventMemberSymbol Event, SourceRange Range)? RaisedEventAt(RenameContext context, RenameModule source, SourcePosition position)
    {
        if (NameOccurrences.SymbolOf(context, new SemanticId(source.Module)) is not VBClassModuleSymbol owner)
        {
            return null;
        }

        foreach (var (name, range) in RaisedNames(source))
        {
            if (Contains(range, position) && owner.FindEvent(name) is { } raised)
            {
                return (raised, range);
            }
        }

        return null;
    }

    // the event names the RaiseEvent statements of a module write.
    private static IEnumerable<(string Name, SourceRange Range)> RaisedNames(RenameModule source)
    {
        foreach (var (node, _) in source.Syntax.WrittenNodesWithParent())
        {
            if (node is KeywordStatementNode { Token: Tokens.RaiseEvent, Inputs: [SimpleNameExpressionNode name, ..] })
            {
                var start = name.SourceLocation.Range.Start;
                yield return (name.IdentifierName, new SourceRange(start, new SourcePosition(start.Line, start.Character + name.IdentifierName.Length)));
            }
        }
    }

    // a Type and an Enum are module members; a module is the type of its class (MS-VBAL §5.2.3.3, §5.2.3.4, §5.2.4.1).
    private static bool IsType(Symbol symbol) => symbol is VBModuleSymbol or VBUserDefinedTypeMemberSymbol or VBEnumMemberSymbol;

    // the document names the part of a module of parts the range is in (RD-VBAL §5.1), as for Prepare.
    public static IReadOnlyList<RenameTarget> TargetsIn(RenameContext context, Uri module, SourceRange range, Uri? document = null)
    {
        if (range.IsEmpty)
        {
            return Prepare(context, module, range.Start, document).Target is { } here ? [here] : [];
        }

        if (context.Modules.FirstOrDefault(candidate => candidate.Is(module, document)) is not { } source)
        {
            return [];
        }

        var targets = new List<RenameTarget>();
        foreach (var start in NameOccurrences.DeclarationsIn(source, range))
        {
            if (Prepare(context, module, start, document).Target is { } target && !targets.Any(offered => offered.Symbols.Intersect(target.Symbols).Any()))
            {
                targets.Add(target);
            }
        }

        foreach (var start in LabelRename.DefinitionsIn(source, range))
        {
            if (Prepare(context, module, start).Target is { IsLabel: true } label)
            {
                targets.Add(label);
            }
        }

        return [.. targets.OrderBy(target => target.Range.Start)];
    }

    public static RenamePlan Plan(RenameContext context, RenameTarget target, string newName)
    {
        switch (VBIdentifier.Validate(newName))
        {
            case VBIdentifierValidity.Empty:
                return Refused(new(RenameRefusalKind.Empty, newName));
            case VBIdentifierValidity.NotAnIdentifier:
                return Refused(new(RenameRefusalKind.NotAnIdentifier, newName));
            case VBIdentifierValidity.Reserved:
                return Refused(new(RenameRefusalKind.Reserved, newName));
        }

        if (string.Equals(newName, target.Name, StringComparison.Ordinal))
        {
            return new([], null);
        }

        if (target.IsLabel)
        {
            return PlanLabel(context, target, newName);
        }

        var targets = target.Symbols.ToHashSet();
        var symbols = target.Symbols.Select(id => NameOccurrences.SymbolOf(context, id)).OfType<Symbol>().ToList();
        if (symbols is [VBProjectSymbol project] && IsOwnProject(project))
        {
            return PlanProject(context, project, newName);
        }

        if (symbols is [VBModuleSymbol module])
        {
            return PlanModule(context, module, newName);
        }

        if (symbols is [var type] && IsType(type))
        {
            return PlanType(context, type, newName);
        }

        var old = NameOccurrences.Find(context, target.Name, context.Modules);
        var raisedNames = RaisedNamesOf(context, symbols).ToList();

        // a name written as the renamed one whose meaning is not known, where the symbol could be what it means.
        var inStrings = new List<NameOccurrence>();
        foreach (var unknown in old.Unknown)
        {
            if (raisedNames.Any(raised => RenameModule.KeyOf(raised.Module, raised.Document) == unknown.Key && raised.Range.Start == unknown.Range.Start))
            {
                continue;
            }

            if (unknown.Kind == OccurrenceKind.String)
            {
                if (RenameBinding.IsCalledBy(context, symbols, unknown))
                {
                    inStrings.Add(unknown);
                }

                continue;
            }

            if (unknown.Kind == OccurrenceKind.Member || symbols.Any(symbol => RenameBinding.ChainIndex(unknown.Scope, symbol) < int.MaxValue))
            {
                return Refused(new(RenameRefusalKind.Unresolved, target.Name, Module: unknown.Module, Position: unknown.Range.Start)
                {
                    Document = unknown.Document,
                });
            }
        }

        var lateBound = old.Occurrences
            .Select(occurrence => (Occurrence: occurrence, Match: RenameBinding.LateBoundMatchOf(context, symbols, occurrence)))
            .Where(site => site.Match != RenameBinding.LateBoundMatch.None)
            .ToList();
        var renamed = old.Occurrences.Where(occurrence => occurrence.Binding is { } binding && targets.Contains(binding)).ToList();
        if (ConflictOf(context, symbols, targets, renamed, newName) is { } conflict)
        {
            return Refused(conflict);
        }

        var named = raisedNames.Select(raised => new RenameEdit(raised.Module, raised.Range, newName, Document: raised.Document))
            .Concat(DesignerEdits(context, symbols, newName)).ToList();
        if (BindingEdits(context, symbols, newName, named) is { } taken)
        {
            return Refused(taken);
        }

        var edits = renamed
            .DistinctBy(occurrence => (occurrence.Key, occurrence.Range))
            .OrderBy(occurrence => occurrence.Key, StringComparer.Ordinal)
            .ThenBy(occurrence => occurrence.Range.Start)
            .Select(occurrence => new RenameEdit(occurrence.Module, occurrence.Range, newName, Document: occurrence.Document))
            .Concat(inStrings
                .DistinctBy(occurrence => (occurrence.Key, occurrence.Range))
                .Select(occurrence => new RenameEdit(occurrence.Module, occurrence.Range, newName, IsInString: true, Document: occurrence.Document)))
            .Concat(lateBound
                .DistinctBy(site => (site.Occurrence.Key, site.Occurrence.Range))
                .Select(site => new RenameEdit(
                    site.Occurrence.Module, site.Occurrence.Range, newName, IsLateBound: true, IsBacked: site.Match == RenameBinding.LateBoundMatch.Backed,
                    Document: site.Occurrence.Document)))
            .Concat(named)
            .DistinctBy(edit => (edit.Key, edit.Range))
            .OrderBy(edit => edit.Key, StringComparer.Ordinal)
            .ThenBy(edit => edit.Range.Start);
        return new([.. edits], null) { Control = UserFormControlOf(context, symbols) };
    }

    private static RenamePlan Refused(RenameRefusal refusal) => new([], refusal);

    // a type is named where it is declared, in an As clause, and where it qualifies a member of an Enum (MS-VBAL §5.6.16.7): its name is not a value's,
    // and is renamed where it means the type.
    private static RenamePlan PlanType(RenameContext context, Symbol type, string newName)
        => TypeConflictOf(context, type, newName) is { } taken ? Refused(taken) : PlanTypeNames(context, type, newName);

    private static RenamePlan PlanTypeNames(RenameContext context, Symbol type, string newName)
    {
        // a name written as the type's whose meaning is not known, where it could be the type: the rename could miss it.
        if (NameOccurrences.Find(context, type.Name, context.Modules).Unknown
            .FirstOrDefault(unknown => unknown.Kind is OccurrenceKind.Name && unknown.Scope is { } scope && RenameBinding.IsTheType(context, type, scope.Uri))
            is { Module: not null } unresolved)
        {
            return Refused(new(RenameRefusalKind.Unresolved, type.Name, Module: unresolved.Module, Position: unresolved.Range.Start)
            {
                Document = unresolved.Document,
            });
        }

        var sites = TypeSites(context, type, type.Name).ToList();
        foreach (var (module, range, scope, isValue, document) in sites)
        {
            // where the type is named, the new name must mean nothing else: no other type, as near or nearer, and no value before a member of an Enum.
            var meant = context.Resolver.ResolveType(newName, ScopeKind.Local, scope.Uri).Symbol;
            if (meant is not null && meant.SemanticId != type.SemanticId && RenameBinding.ChainIndex(scope, meant) <= RenameBinding.ChainIndex(scope, type))
            {
                return Refused(new(RenameRefusalKind.Conflict, newName, NameOccurrences.Describe(meant), module, range.Start) { Document = document });
            }

            if (isValue && context.Resolver.ResolveValue(newName, ScopeKind.Local, scope.Uri).Symbol is { } value)
            {
                return Refused(new(RenameRefusalKind.Conflict, newName, NameOccurrences.Describe(value), module, range.Start) { Document = document });
            }
        }

        // where the code names a type by the new name already, it must not mean this one once it is renamed.
        foreach (var (module, range, scope, _, document) in TypeSites(context, type: null, newName))
        {
            var meant = context.Resolver.ResolveType(newName, ScopeKind.Local, scope.Uri).Symbol;
            var nearest = RenameBinding.ChainIndex(scope, type);
            if (nearest < int.MaxValue && (meant is null || nearest <= RenameBinding.ChainIndex(scope, meant)))
            {
                return Refused(new(RenameRefusalKind.Conflict, newName, meant is null ? newName : NameOccurrences.Describe(meant), module, range.Start)
                {
                    Document = document,
                });
            }
        }

        return new([.. sites
            .DistinctBy(site => (RenameModule.KeyOf(site.Module, site.Document ?? site.Module), site.Range))
            .OrderBy(site => RenameModule.KeyOf(site.Module, site.Document ?? site.Module), StringComparer.Ordinal)
            .ThenBy(site => site.Range.Start)
            .Select(site => new RenameEdit(site.Module, site.Range, newName, Document: site.Document))], null);
    }

    // where a name is written as a type's: its declaration, an As clause, the qualifier of an Enum's member (a value's place). With no type, every place the
    // name is written as one.
    // a name bound to the default instance of the class, which the class names.
    private static bool IsDefaultInstanceOf(RenameContext context, SemanticId binding, Symbol type)
        => NameOccurrences.SymbolOf(context, binding) is VBPredeclaredInstanceSymbol { ClassModule: var predeclaring } && predeclaring.SemanticId == type.SemanticId;

    private static IEnumerable<(Uri Module, SourceRange Range, LexicalScope Scope, bool IsValue, Uri? Document)> TypeSites(
        RenameContext context, Symbol? type, string name)
    {
        bool Means(LexicalScope scope)
            => type is null
                ? context.Resolver.ResolveType(name, ScopeKind.Local, scope.Uri).Symbol is not null
                : RenameBinding.IsTheType(context, type, scope.Uri);

        foreach (var occurrence in NameOccurrences.Find(context, name, context.Modules).Occurrences)
        {
            if (occurrence.Binding is { } binding)
            {
                if (type is not null && (binding == type.SemanticId || IsDefaultInstanceOf(context, binding, type)))
                {
                    yield return (occurrence.Module, occurrence.Range, occurrence.Scope, occurrence.Kind is OccurrenceKind.Name, occurrence.Document);
                }
            }
            else if (occurrence.Kind is OccurrenceKind.Name && occurrence.Scope is { } scope && Means(scope))
            {
                yield return (occurrence.Module, occurrence.Range, scope, true, occurrence.Document);
            }
        }

        foreach (var source in context.Modules.Where(candidate => candidate.Source.Contains(name, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var (written, range) in NameOccurrences.TypeNamesIn(source))
            {
                var scope = NameOccurrences.ScopeOf(context, source, range.Start);
                if (string.Equals(written, name, StringComparison.OrdinalIgnoreCase) && Means(scope))
                {
                    yield return (source.Module, range, scope, false, source.Document);
                }
            }
        }
    }

    // MS-VBAL §5.2.3.3, §5.2.3.4: a Private Type or Enum is named as no other Type or Enum of its module; a Public one as no Public Type or Enum of its
    // project, no module of it, no project and no library.
    private static RenameRefusal? TypeConflictOf(RenameContext context, Symbol type, string newName)
    {
        var declaring = NameOccurrences.ModuleOf(type.Uri);
        if (context.ScopeTree.TryGetScope(declaring, out var own)
            && own.DeclaredAs(newName).FirstOrDefault(other => IsUserType(other) && other.SemanticId != type.SemanticId) is { } sibling)
        {
            return ConflictWith(newName, sibling);
        }

        if (!IsPublic(type))
        {
            return null;
        }

        var project = ProjectOf(declaring);
        foreach (var module in context.Modules.Where(candidate => ProjectOf(candidate.Module) == project))
        {
            if (string.Equals(SymbolUri.ModuleNameOf(module.Module), newName, StringComparison.OrdinalIgnoreCase))
            {
                return new(RenameRefusalKind.Conflict, newName, newName, module.Module);
            }

            if (context.ScopeTree.TryGetScope(module.Module, out var scope)
                && scope.DeclaredAs(newName).FirstOrDefault(other => IsUserType(other) && IsPublic(other) && other.SemanticId != type.SemanticId) is { } other)
            {
                return ConflictWith(newName, other);
            }
        }

        // the project, or a library it references: each library is a project symbol too, named after the library.
        return own is not null && context.Resolver.ResolveValue(newName, ScopeKind.Local, own.Uri).Symbol is VBProjectSymbol named
            ? ConflictWith(newName, named)
            : null;
    }

    private static bool IsUserType(Symbol symbol) => symbol is VBUserDefinedTypeMemberSymbol or VBEnumMemberSymbol;

    private static bool IsPublic(Symbol symbol) => symbol is VBTypeMemberSymbol { AccessModifier: not AccessModifier.Private };

    private static string ProjectOf(Uri module) => new UriBuilder(module) { Fragment = string.Empty }.Uri.AbsoluteUri;

    // the longest name a module has (MS-VBAL §4.2).
    internal const int MaxModuleName = 31;

    // a module is named by its VB_Name attribute (MS-VBAL §4.2), where its name means it, in the Implements directives of the classes that implement it, and
    // in the procedures that implement its members, which are named after it (MS-VBAL §5.3.1.9): only the part before the underscore is renamed.
    private static RenamePlan PlanModule(RenameContext context, VBModuleSymbol module, string newName)
    {
        if (newName.Length > MaxModuleName)
        {
            return Refused(new(RenameRefusalKind.ModuleNameTooLong, newName, MaxModuleName.ToString(CultureInfo.InvariantCulture)));
        }

        if (ModuleConflictOf(context, module, newName) is { } taken)
        {
            return Refused(taken);
        }

        var named = PlanTypeNames(context, module, newName);
        if (!named.IsValid)
        {
            return named;
        }

        // where the code writes the new name as a value already (a variable, a procedure), the module must not become what it means.
        foreach (var occurrence in NameOccurrences.Find(context, newName, context.Modules).Occurrences
            .Where(occurrence => occurrence.Kind is OccurrenceKind.Name && occurrence.Binding is not null))
        {
            var nearest = RenameBinding.ChainIndex(occurrence.Scope, module);
            if (nearest < int.MaxValue && NameOccurrences.SymbolOf(context, occurrence.Binding!.Value) is { } meant
                && nearest <= RenameBinding.ChainIndex(occurrence.Scope, meant))
            {
                return Refused(new(RenameRefusalKind.Conflict, newName, NameOccurrences.Describe(meant), occurrence.Module, occurrence.Range.Start)
                {
                    Document = occurrence.Document,
                });
            }
        }

        var edits = named.Edits.ToList();
        if (VbNameRange(context, module) is { } attribute)
        {
            edits.Add(new RenameEdit(attribute.Module, attribute.Range, newName, Document: attribute.Document));
        }
        else if (VbNameInsertion(context, module, newName) is { } inserted)
        {
            edits.Add(inserted);
        }

        if (DesignerNameRange(context, module) is { } designed)
        {
            edits.Add(new RenameEdit(designed.Module, designed.Range, newName, Document: designed.Document));
        }

        foreach (var (at, range, document) in ImplementsNames(context, module))
        {
            edits.Add(new RenameEdit(at, range, newName, Document: document));
        }

        if (module is VBClassModuleSymbol && BindingEdits(context, [module], newName, edits) is { } refusal)
        {
            return Refused(refusal);
        }

        return new([.. edits
            .DistinctBy(edit => (edit.Key, edit.Range))
            .OrderBy(edit => edit.Key, StringComparer.Ordinal)
            .ThenBy(edit => edit.Range.Start)], null) { Module = module.Uri };
    }

    // a procedure bound to what it implements or handles, renamed in part where it is declared and where it is called: the part at offset, of the given
    // length, becomes part. Refused when the class declares the new name already.
    private static RenameRefusal? RenamePart(RenameContext context, VBClassModuleSymbol owner, Symbol procedure, int offset, int length, string part, List<RenameEdit> edits)
    {
        if (!context.ScopeTree.TryGetScope(NameOccurrences.ModuleOf(owner.Uri), out var members))
        {
            return null;
        }

        var accessors = RenameBinding.DefinedTogether(context, procedure).Select(accessor => accessor.SemanticId).ToHashSet();
        var renamed = string.Concat(procedure.Name.AsSpan(0, offset), part, procedure.Name.AsSpan(offset + length));
        if (members.DeclaredAs(renamed).FirstOrDefault(declared => !accessors.Contains(declared.SemanticId)) is { } taken)
        {
            return ConflictWith(renamed, taken);
        }

        foreach (var occurrence in NameOccurrences.Find(context, procedure.Name, context.Modules).Occurrences
            .Where(occurrence => occurrence.Binding is { } binding && accessors.Contains(binding)))
        {
            var start = occurrence.Range.Start;
            edits.Add(new RenameEdit(
                occurrence.Module, new SourceRange(start.Line, start.Character + offset, start.Line, start.Character + offset + length), part,
                Document: occurrence.Document));
        }

        return null;
    }

    // MS-VBAL §5.3.1.8, §5.3.1.9: the procedures bound to a renamed symbol are renamed with it, in the part of their name that is its: after the underscore
    // for the event they handle or the interface member they implement, before it for the WithEvents variable whose event they handle or the interface they
    // implement. A handler that does not match its event is bound to none, and a procedure that is only named like one is bound to nothing: neither is
    // renamed.
    private static RenameRefusal? BindingEdits(RenameContext context, IReadOnlyList<Symbol> symbols, string newName, List<RenameEdit> edits)
    {
        var renamed = symbols.DistinctBy(symbol => symbol.SemanticId).ToDictionary(symbol => symbol.SemanticId);
        foreach (var handling in ClassesOf(context))
        {
            // the accessors of a property are bound each, and renamed together.
            var parts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var binding in BindingsOf(context, handling).Values.Where(binding => binding.Role is not DeclarationRole.UnmatchedEventHandler))
            {
                if (NameOccurrences.SymbolOf(context, binding.Member) is not { } member || !parts.Add(member.Name))
                {
                    continue;
                }

                if (binding.Bound is { } bound && renamed.TryGetValue(bound, out var handled) && member.Name.EndsWith($"_{handled.Name}", StringComparison.OrdinalIgnoreCase))
                {
                    if (RenamePart(context, handling, member, member.Name.Length - handled.Name.Length, handled.Name.Length, newName, edits) is { } refusal)
                    {
                        return refusal;
                    }
                }
                // a class is the source of its own Initialize and Terminate, which the language names Class_.
                else if (binding.Source != handling.SemanticId && renamed.TryGetValue(binding.Source, out var source) && IsNamedFor(member, source))
                {
                    if (RenamePart(context, handling, member, 0, source.Name.Length, newName, edits) is { } refusal)
                    {
                        return refusal;
                    }
                }
                else
                {
                    parts.Remove(member.Name);
                }
            }
        }

        return null;
    }

    private static IEnumerable<VBClassModuleSymbol> ClassesOf(RenameContext context)
        => context.Modules.Select(candidate => NameOccurrences.SymbolOf(context, new SemanticId(candidate.Module))).OfType<VBClassModuleSymbol>();

    // the names the RaiseEvent statements of its class write, which mean a renamed event (MS-VBAL §5.4.2.20).
    // in each part of the class (RD-VBAL §5.1), with the document of the part.
    private static IEnumerable<(Uri Module, SourceRange Range, Uri Document)> RaisedNamesOf(RenameContext context, IReadOnlyList<Symbol> symbols)
    {
        foreach (var raised in symbols.OfType<VBEventMemberSymbol>())
        {
            var at = NameOccurrences.ModuleOf(raised.Uri);
            if (NameOccurrences.SymbolOf(context, new SemanticId(raised.ParentUri)) is not VBClassModuleSymbol owner)
            {
                continue;
            }

            foreach (var source in context.Modules.Where(candidate => candidate.Is(at, null)))
            {
                foreach (var (name, range) in RaisedNames(source))
                {
                    if (owner.FindEvent(name)?.SemanticId == raised.SemanticId)
                    {
                        yield return (source.Module, range, source.Document);
                    }
                }
            }
        }
    }

    // MS-VBAL §4.2, §5.2.3.3, §5.2.3.4: a module is named as no other module of its project, no project it is in or references, and no Public Type or Enum
    // of its project.
    private static RenameRefusal? ModuleConflictOf(RenameContext context, VBModuleSymbol module, string newName)
    {
        var declaring = NameOccurrences.ModuleOf(module.Uri);
        var project = ProjectOf(declaring);
        foreach (var other in context.Modules.Where(candidate => ProjectOf(candidate.Module) == project && candidate.Module.AbsoluteUri != declaring.AbsoluteUri))
        {
            if (string.Equals(SymbolUri.ModuleNameOf(other.Module), newName, StringComparison.OrdinalIgnoreCase))
            {
                return new(RenameRefusalKind.Conflict, newName, newName, other.Module);
            }

            if (context.ScopeTree.TryGetScope(other.Module, out var scope)
                && scope.DeclaredAs(newName).FirstOrDefault(declared => declared is VBTypeMemberSymbol { AccessModifier: not AccessModifier.Private }
                    and (VBUserDefinedTypeMemberSymbol or VBEnumMemberSymbol)) is { } type)
            {
                return ConflictWith(newName, type);
            }
        }

        // the project, or a library it references: each library is a project symbol too, named after the library.
        var meant = context.ScopeTree.TryGetScope(declaring, out var own) ? context.Resolver.ResolveValue(newName, ScopeKind.Local, own.Uri).Symbol : null;
        if (meant is VBProjectSymbol
            || NameOccurrences.SymbolOf(context, new SemanticId(module.ParentUri)) is VBProjectSymbol { Name: var name } && string.Equals(name, newName, StringComparison.OrdinalIgnoreCase))
        {
            return new(RenameRefusalKind.Conflict, newName, newName, declaring);
        }

        return null;
    }

    // the text of the module a symbol is of, as the rename reads it.
    private static RenameModule? SourceOf(RenameContext context, Symbol module)
    {
        var at = NameOccurrences.ModuleOf(module.Uri);
        return context.Modules.FirstOrDefault(candidate => candidate.Module.AbsoluteUri == at.AbsoluteUri);
    }

    // where a module's VB_Name attribute writes its name, between the quotes; a block's module, where its header does.
    private static (Uri Module, SourceRange Range, Uri? Document)? VbNameRange(RenameContext context, Symbol module)
        => SourceOf(context, module) switch
        {
            { IsBlock: true, HeaderName: { } header } source => (source.Module, header, source.Document),
            { IsBlock: false } source when ModuleHeader.NameRangeOf(source.Source) is { } range => (source.Module, range, source.Document),
            _ => null,
        };

    // MS-VBAL §4.2: a module whose source does not name it is named by its file. Its rename writes its VB_Name where its first attribute goes, after
    // its header. A block's module is named by its header, never by a VB_Name.
    private static RenameEdit? VbNameInsertion(RenameContext context, Symbol module, string newName)
    {
        if (SourceOf(context, module) is not { IsBlock: false } source)
        {
            return null;
        }

        var line = ModuleHeader.AttributesLineOf(source.Source);
        var newLine = source.Source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return new RenameEdit(source.Module, new SourceRange(line, 0, line, 0), ModuleHeader.NameAttribute(newName, newLine), Document: source.Document);
    }

    // a form, a user control, a designer: the designer's text names the module too, on its first Begin line (Begin VB.Form Form1,
    // Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Dialog), before its attributes.
    private static (Uri Module, SourceRange Range, Uri? Document)? DesignerNameRange(RenameContext context, Symbol module)
    {
        if (SourceOf(context, module) is not { IsBlock: false } source || FormNameRangeOf(source.Source) is not { } range)
        {
            return null;
        }

        var name = source.Source.Split('\n')[range.Start.Line][range.Start.Character..range.End.Character];
        return string.Equals(name, module.Name, StringComparison.OrdinalIgnoreCase) ? (source.Module, range, source.Document) : null;
    }

    // a designer block that is not terminated names no form a rename can change.
    private static SourceRange? FormNameRangeOf(string source)
    {
        try
        {
            return FormDesigner.FormNameRangeOf(source);
        }
        catch (FormDesignerFormatException)
        {
            return null;
        }
    }

    // the name an Implements directive writes, where it is the module's.
    private static IEnumerable<(Uri Module, SourceRange Range, Uri? Document)> ImplementsNames(RenameContext context, Symbol module)
    {
        foreach (var source in context.Modules)
        {
            foreach (var directive in source.Syntax.Children.OfType<ImplementsDirectiveNode>())
            {
                var name = directive.NameExpression switch
                {
                    SimpleNameExpressionNode simple => simple,
                    MemberAccessExpressionNode access => access.Member,
                    _ => null,
                };

                if (name is not null && string.Equals(name.IdentifierName, module.Name, StringComparison.OrdinalIgnoreCase)
                    && RenameBinding.IsTheType(context, module, NameOccurrences.ScopeOf(context, source, directive.SourceLocation.Range.Start).Uri))
                {
                    var start = name.SourceLocation.Range.Start;
                    var end = new SourcePosition(start.Line, start.Character + name.IdentifierName.Length);
                    yield return (source.Module, new SourceRange(start, end), source.Document);
                }
            }
        }
    }

    // MS-VBAL §5.4.1.1: a label is unique in its procedure, and is never named Randomize.
    private static RenamePlan PlanLabel(RenameContext context, RenameTarget target, string newName)
    {
        if (string.Equals(newName, "Randomize", StringComparison.OrdinalIgnoreCase))
        {
            return Refused(new(RenameRefusalKind.Reserved, newName));
        }

        if (context.Modules.FirstOrDefault(candidate => candidate.Is(target.Module, target.Document)) is not { } source
            || LabelRename.At(source, target.Range.Start) is not { } label)
        {
            return Refused(new(RenameRefusalKind.NoName, string.Empty));
        }

        if (label.Others.FirstOrDefault(other => string.Equals(other.Name, newName, StringComparison.OrdinalIgnoreCase)) is { Name: { } taken } conflict)
        {
            return Refused(new(RenameRefusalKind.Conflict, newName, $"{taken}:", target.Module, conflict.At) { Document = source.Document });
        }

        // a name written in brackets stays in brackets.
        return new([.. label.Occurrences.Select(name => new RenameEdit(
            target.Module, name.Range, name.IsBracketed ? $"[{newName}]" : newName, Document: source.Document))], null);
    }

    private static bool IsOwnProject(Symbol symbol) => symbol is VBProjectSymbol && symbol.GetProperty(SymbolProperties.Library) is null;

    // MS-VBAL §5.6.12: the workspace's project is renamed where its name qualifies a module or a type (Billing.Tools.Go), and in its project file. The new
    // name is not that of a module of the project, nor of a library it references, which the same qualifier would mean. MS-VBAL §5.2.3.3, §5.2.3.4:
    // nor is it that of a Public Type or Enum of the project or of a library it references.
    private static RenamePlan PlanProject(RenameContext context, Symbol project, string newName)
    {
        if (context.Modules.FirstOrDefault(module => string.Equals(SymbolUri.ModuleNameOf(module.Module), newName, StringComparison.OrdinalIgnoreCase)) is { } named)
        {
            return Refused(new(RenameRefusalKind.Conflict, newName, SymbolUri.ModuleNameOf(named.Module), named.Module, default));
        }

        foreach (var module in context.Modules)
        {
            if (context.ScopeTree.TryGetScope(module.Module, out var scope)
                && scope.DeclaredAs(newName).FirstOrDefault(other => IsUserType(other) && IsPublic(other)) is { } type)
            {
                return Refused(ConflictWith(newName, type));
            }
        }

        if (context.Modules.FirstOrDefault() is { } any)
        {
            if (context.Resolver.ResolveValue(newName, ScopeKind.Local, any.Module).Symbol is VBProjectSymbol library)
            {
                return Refused(new(RenameRefusalKind.Conflict, newName, NameOccurrences.Describe(library), any.Module, default));
            }

            // the type a module of the project means by the name: one of a library it references, the project's own being found above.
            if (context.Resolver.ResolveType(newName, ScopeKind.Local, any.Module).Symbol is { } referenced && IsUserType(referenced) && IsPublic(referenced))
            {
                return Refused(new(RenameRefusalKind.Conflict, newName, NameOccurrences.Describe(referenced), any.Module, default));
            }
        }

        var qualifiers = NameOccurrences.Find(context, project.Name, context.Modules).Occurrences
            .Where(occurrence => occurrence.Binding == project.SemanticId && occurrence.Kind is not OccurrenceKind.Declaration)
            .Select(occurrence => new RenameEdit(occurrence.Module, occurrence.Range, newName, Document: occurrence.Document));
        return new([.. qualifiers.OrderBy(edit => edit.Key, StringComparer.Ordinal).ThenBy(edit => edit.Range.Start)], null) { Project = project.Name };
    }

    // a control is named in its form's designer block too: a Visual Basic 6.0 form's is the module's text, where the rename edits it; a UserForm's
    // designer keeps its controls' names in the form's .frx, which the rename's service writes (UserFormControlOf). A property of a Visual Basic 6.0 form
    // that holds the control's name may name it (an UpDown's BuddyControl), and what renaming the control does to it is not known: that rename is refused.
    private static RenameRefusal? ControlRefusalOf(RenameContext context, Symbol control)
    {
        return FormOf(context, control) switch
        {
            { Designer.Kind: FormDesignerKind.VisualBasic6 } form => FormDesigner.PropertiesNaming(form.Source, control.Name) is [var naming, ..]
                ? new(RenameRefusalKind.ControlNamedByProperty, control.Name, $"{naming.Owner}.{naming.Property}")
                : null,
            { Designer.Kind: FormDesignerKind.MSForms } => null,
            _ => new(RenameRefusalKind.Control, control.Name),
        };
    }

    // whether what a rename renames is a UserForm's control, whose name its form's .frx keeps.
    internal static bool IsUserFormControl(RenameContext context, RenameTarget target)
        => UserFormControlOf(context, [.. target.Symbols.Select(id => NameOccurrences.SymbolOf(context, id)).OfType<Symbol>()]) is not null;

    // the UserForm's control a rename renames, whose name its form's .frx keeps.
    private static (Uri Form, string Name)? UserFormControlOf(RenameContext context, IReadOnlyList<Symbol> symbols)
        => symbols.FirstOrDefault(symbol => symbol.GetProperty(SymbolProperties.DesignerControl)) is { } control
            && FormOf(context, control) is { Designer.Kind: FormDesignerKind.MSForms } form
            ? (form.Module, control.Name)
            : null;

    private static RenameModule? FormOf(RenameContext context, Symbol control)
    {
        var at = NameOccurrences.ModuleOf(control.Uri).AbsoluteUri;
        return context.Modules.FirstOrDefault(candidate => candidate.Module.AbsoluteUri == at);
    }

    // a Visual Basic 6.0 control's name on the Begin line of its designer block: each of them, for a control array's elements.
    private static IEnumerable<RenameEdit> DesignerEdits(RenameContext context, IReadOnlyList<Symbol> symbols, string newName)
        => symbols.Where(symbol => symbol.GetProperty(SymbolProperties.DesignerControl))
            .SelectMany(control => FormOf(context, control) is { Designer.Kind: FormDesignerKind.VisualBasic6 } form
                ? FormDesigner.ControlNameRangesOf(form.Source, control.Name)
                    .Select(range => new RenameEdit(form.Module, range, newName, Document: form.Document))
                : []);

    // what makes a symbol one that is not renamed: what the workspace does not declare, a type, and a name that something else is named after.
    private static RenameRefusal? RefusalOf(RenameContext context, Symbol symbol)
    {
        // the workspace's own project is of no library: its project file names it.
        if (IsOwnProject(symbol))
        {
            return null;
        }

        if (!NameOccurrences.IsDeclaredBy(context, symbol))
        {
            return new(RenameRefusalKind.NotDeclaredByWorkspace, symbol.Name);
        }

        var parent = NameOccurrences.SymbolOf(context, new SemanticId(symbol.ParentUri));
        switch (symbol)
        {
            case VBClassModuleSymbol { IsDocument: true }:
                return new(RenameRefusalKind.Type, symbol.Name);
            case VBExternalSubMemberSymbol or VBExternalFunctionMemberSymbol:
                return new(RenameRefusalKind.ExternalProcedure, symbol.Name);
        }

        if (symbol.GetProperty(SymbolProperties.DesignerControl))
        {
            return ControlRefusalOf(context, symbol);
        }

        if (parent is not VBClassModuleSymbol owner || !IsProcedure(symbol))
        {
            return null;
        }

        if (HasUnknownHost(context, owner))
        {
            return new(RenameRefusalKind.UnknownDocumentHost, symbol.Name);
        }

        return BindingOf(context, owner, procedure: symbol) is not null ? new(RenameRefusalKind.BoundHandlerOrImplementation, symbol.Name) : null;
    }

    // what a document module's host calls its procedures for is not known when the host is not, or its class is not resolved: whatever their names, none of
    // its procedures can be told to be bound to nothing.
    private static bool HasUnknownHost(RenameContext context, VBClassModuleSymbol owner)
        => owner.IsDocument && VBProjectSymbol.ResolveHostClass(context.Resolver, owner) is null;

    internal static bool HasUnknownHost(RenameContext context, Symbol procedure)
        => NameOccurrences.SymbolOf(context, new SemanticId(procedure.ParentUri)) is VBClassModuleSymbol owner && HasUnknownHost(context, owner);

    // MS-VBAL §5.3.1.8, §5.3.1.9, §5.3.1.10: a procedure bound to the event it handles or the interface member it implements is called through that
    // binding: the handler of an event of the class itself (Class_Initialize), of its form (UserForm_Click, Form_Load), of its document's host, of a
    // WithEvents variable or a control, and the implementation of a member of an interface. A procedure of a document module whose host is not known may be
    // one. A procedure that is only named like one is a procedure like any other.
    internal static bool IsBound(RenameContext context, VBClassModuleSymbol owner, Symbol procedure)
        => HasUnknownHost(context, owner) || BindingOf(context, owner, procedure) is not null;

    private static bool IsProcedure(Symbol symbol)
        => symbol is VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol or VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol;

    private static bool IsProperty(Symbol symbol) => symbol is VBPropertyGetMemberSymbol or VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol;

    // the accessors of a property are one name: renaming one renames them all.
    private static IEnumerable<Symbol> RenamedTogether(RenameContext context, Symbol symbol)
    {
        if (!IsProperty(symbol) || !context.ScopeTree.TryGetScope(symbol.ParentUri, out var module))
        {
            return [symbol];
        }

        return module.DeclaredAs(symbol.Name).Where(IsProperty).Prepend(symbol).DistinctBy(accessor => accessor.SemanticId);
    }

    private static RenameRefusal? ConflictOf(RenameContext context, IReadOnlyList<Symbol> symbols, HashSet<SemanticId> targets, IReadOnlyList<NameOccurrence> renamed, string newName)
    {
        // the new name is declared where the symbol is: a member of the module, a local of the procedure, a field of the type.
        foreach (var symbol in symbols)
        {
            if (NameOccurrences.SiblingNamed(context, symbol, newName) is { } sibling && !targets.Contains(sibling.SemanticId))
            {
                return ConflictWith(newName, sibling);
            }
        }

        // where the code refers to the symbol by its name, the new name must not mean something nearer, or as near.
        foreach (var occurrence in renamed.Where(occurrence => occurrence.Kind is OccurrenceKind.Name or OccurrenceKind.Declaration))
        {
            var meant = context.Resolver.ResolveValue(newName, ScopeKind.Local, occurrence.Scope.Uri).Symbol;
            if (meant is not null && !targets.Contains(meant.SemanticId)
                && RenameBinding.ChainIndex(occurrence.Scope, meant) <= symbols.Min(symbol => RenameBinding.ChainIndex(occurrence.Scope, symbol)))
            {
                return ConflictWith(newName, meant, occurrence);
            }
        }

        // the project's name before a name means what exactly one of its modules declares by it (MS-VBAL §5.6.12): the new name must mean nothing there yet.
        foreach (var occurrence in renamed)
        {
            if (MeantInItsProject(context, occurrence, newName) is { } meant && !targets.Contains(meant.SemanticId))
            {
                return ConflictWith(newName, meant, occurrence);
            }
        }

        // where the code writes the new name already, the symbol must not become what it means: not nearer than what it means now, nor as near.
        var current = NameOccurrences.Find(context, newName, context.Modules);
        foreach (var occurrence in current.Occurrences.Where(occurrence => !(occurrence.Binding is { } binding && targets.Contains(binding))))
        {
            if (symbols.Any(symbol => MeantInItsProject(context, occurrence, symbol.Name)?.SemanticId == symbol.SemanticId))
            {
                return new(RenameRefusalKind.Conflict, newName, newName, occurrence.Module, occurrence.Range.Start) { Document = occurrence.Document };
            }
        }

        foreach (var occurrence in current.Occurrences.Where(occurrence => occurrence.Kind == OccurrenceKind.Name && !(occurrence.Binding is { } binding && targets.Contains(binding))).Concat(current.Unknown))
        {
            var nearest = symbols.Min(symbol => RenameBinding.ChainIndex(occurrence.Scope, symbol));
            if (nearest == int.MaxValue)
            {
                continue;
            }

            var meant = occurrence.Binding is { } bound ? NameOccurrences.SymbolOf(context, bound) : null;
            if (meant is null || nearest <= RenameBinding.ChainIndex(occurrence.Scope, meant))
            {
                return new(RenameRefusalKind.Conflict, newName, meant is null ? newName : NameOccurrences.Describe(meant), occurrence.Module, occurrence.Range.Start);
            }
        }

        return null;
    }

    // what a name would mean where an occurrence is written after its project's name (`Billing.Total`); null anywhere else.
    private static Symbol? MeantInItsProject(RenameContext context, NameOccurrence occurrence, string name)
        => occurrence.Owner is { } owner && NameOccurrences.SymbolOf(context, owner) is VBProjectSymbol project
            ? context.Resolver.ResolveMember(project, name, occurrence.Scope.Uri).Symbol
            : null;

    private static RenameRefusal ConflictWith(string newName, Symbol other, NameOccurrence? where = null)
    {
        var at = where?.Module ?? (other is WorkspaceSymbol declared ? NameOccurrences.ModuleOf(other.Uri) : null);
        var position = where?.Range.Start ?? (other as WorkspaceSymbol)?.PrimarySelectionRange.Start ?? default;
        return new(RenameRefusalKind.Conflict, newName, NameOccurrences.Describe(other), at, position);
    }

    internal static bool Contains(SourceRange range, SourcePosition position) => range.Start <= position && position <= range.End;
}
