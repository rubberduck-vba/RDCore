using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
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
    // the document of the module the position is in (RenameModule.Document), which a locator names it by; null where it is not known.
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
    // the document of the module the range is in (RenameModule.Document); null where it is not known.
    public Uri? Document { get; init; }
}

// MS-VBAL §6.1.2.8.1.1, §5.6.12
// the document is that of the module the range is in (RenameModule.Document); null where it is not known.
public readonly record struct RenameEdit(
    Uri Module, SourceRange Range, string NewText, bool IsInString = false, bool IsLateBound = false, bool IsBacked = false, Uri? Document = null)
{
    // what names the module it edits (RenameModule.Key).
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

    // a control that is renamed, whose name its form keeps outside the module's text (a UserForm's .frx, an RDForms form's .xaml): the form's module, and
    // the control's name there.
    public (Uri Form, string Name)? Control { get; init; }
}

// a name whose meaning cannot be told is refused, never guessed at; late-bound and in-string edits are flagged for the user to confirm, since only the running
// code knows what they name.
// MS-VBAL §5.6.10, §5.6.12
public static class SymbolRename
{
    // the document names the module the position is in; null for the first module at the address. The target is of that module.
    public static RenamePreparation Prepare(RenameContext context, Uri module, SourcePosition position, Uri? document = null)
    {
        var source = context.Modules.FirstOrDefault(candidate => candidate.Is(module, document));
        var prepared = PrepareIn(context, module, position, source);
        return prepared.Target is { } target && source is not null ? prepared with { Target = target with { Document = source.Document } } : prepared;
    }

    // a symbol a module declares, asked for by itself and not at a place of a text: a control, which its form's document declares, or the module.
    public static RenamePreparation Prepare(RenameContext context, RenameModule module, Symbol symbol)
    {
        if (RefusalOf(context, symbol) is { } refusal)
        {
            return new(null, refusal);
        }

        var together = IsType(symbol) ? [symbol] : RenamedTogether(context, symbol);
        return new(new RenameTarget(symbol.Name, module.Module, SourceRange.Empty, [.. together.Select(renamed => renamed.SemanticId)])
        {
            Document = module.Document,
        }, null);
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

        if (NameOccurrences.NameAt(source, position) is not { } name)
        {
            return new(null, new RenameRefusal(RenameRefusalKind.NoName, string.Empty));
        }

        var found = NameOccurrences.Find(context, name, [source]);
        var here = found.Occurrences.FirstOrDefault(occurrence => Contains(occurrence.Range, position));

        // a string or a key is a name only when it is known to be a control's.
        if (here.Binding is null && NameOccurrences.IsKeyAt(source, position))
        {
            return new(null, new RenameRefusal(RenameRefusalKind.NoName, string.Empty));
        }

        if (found.Unknown.Any(occurrence => Contains(occurrence.Range, position)))
        {
            return new(null, new RenameRefusal(RenameRefusalKind.Unresolved, name, Module: module, Position: position));
        }

        if (here.Type is { } type)
        {
            return PrepareType(context, module, here.Range, type);
        }

        if (here.Binding is not { } binding || NameOccurrences.SymbolOf(context, binding) is not { } symbol)
        {
            // a name that several declarations of the workspace claim is declared by it: what it refers to is not known.
            return RenameBinding.ClaimantsOf(context, here, name).Any(claimant => NameOccurrences.IsDeclaredBy(context, claimant))
                ? new(null, new RenameRefusal(RenameRefusalKind.Unresolved, name, Module: module, Position: position))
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
        if (BoundPartAt(context, module, symbol, here.NameRange, position) is { } part)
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

    // a Type and an Enum are module members; a module is the type of its class (MS-VBAL §5.2.3.3, §5.2.3.4, §5.2.4.1).
    private static bool IsType(Symbol symbol) => symbol is VBModuleSymbol or VBUserDefinedTypeMemberSymbol or VBEnumMemberSymbol;

    // the document names the module the range is in, as for Prepare.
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

    // why nothing can have the name; null when something can.
    public static RenameRefusal? InvalidityOf(string name) => VBIdentifier.Validate(name) switch
    {
        VBIdentifierValidity.Empty => new(RenameRefusalKind.Empty, name),
        VBIdentifierValidity.NotAnIdentifier => new(RenameRefusalKind.NotAnIdentifier, name),
        VBIdentifierValidity.Reserved => new(RenameRefusalKind.Reserved, name),
        _ => null,
    };

    // why no module can have the name.
    public static RenameRefusal? InvalidityOfModule(string name) => InvalidityOf(name)
        ?? (name.Length > MaxModuleName ? new(RenameRefusalKind.ModuleNameTooLong, name, MaxModuleName.ToString(CultureInfo.InvariantCulture)) : null);

    public static RenamePlan Plan(RenameContext context, RenameTarget target, string newName)
    {
        if (InvalidityOf(newName) is { } invalid)
        {
            return Refused(invalid);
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

        // a name written as the renamed one whose meaning is not known, where the symbol could be what it means.
        var inStrings = new List<NameOccurrence>();
        foreach (var unknown in old.Unknown)
        {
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

        if (ClaimedUseOf(context, symbols, old, target.Name) is { } claimed)
        {
            return Refused(claimed);
        }

        // a constant that a collection of the control's form is given: its string is the control's name there, and may be something else elsewhere.
        if (symbols.Any(ControlKeys.IsControl))
        {
            inStrings.AddRange(NameOccurrences.KeysInConstants(context, target.Name)
                .Where(given => given.Key.Binding is { } control ? targets.Contains(control) : RenameBinding.MayBeCalledLateBound(context, symbols, given.Key))
                .Select(given => given.Text));
        }

        var lateBound = old.Occurrences.Concat(old.LikelyKeys)
            .Select(occurrence => (Occurrence: occurrence, Match: RenameBinding.LateBoundMatchOf(context, symbols, occurrence)))
            .Where(site => site.Match != RenameBinding.LateBoundMatch.None)
            .ToList();
        var renamed = old.Occurrences.Where(occurrence => occurrence.Binding is { } binding && targets.Contains(binding)).ToList();
        if (ConflictOf(context, symbols, targets, renamed, newName) is { } conflict)
        {
            return Refused(conflict);
        }

        var named = DesignerEdits(context, symbols, newName).ToList();
        if (BindingEdits(context, symbols, newName, named) is { } taken)
        {
            return Refused(taken);
        }

        var edits = renamed
            .DistinctBy(occurrence => (occurrence.Key, occurrence.Range))
            .OrderBy(occurrence => occurrence.Key, StringComparer.Ordinal)
            .ThenBy(occurrence => occurrence.Range.Start)
            .Select(occurrence => new RenameEdit(occurrence.Module, occurrence.NameRange, newName, Document: occurrence.Document))
            .Concat(inStrings
                .DistinctBy(occurrence => (occurrence.Key, occurrence.Range))
                .Select(occurrence => new RenameEdit(occurrence.Module, occurrence.Range, newName, IsInString: true, Document: occurrence.Document)))
            .Concat(lateBound
                .DistinctBy(site => (site.Occurrence.Key, site.Occurrence.Range))
                .Select(site => new RenameEdit(
                    site.Occurrence.Module, site.Occurrence.NameRange, newName, IsLateBound: true, IsBacked: site.Match == RenameBinding.LateBoundMatch.Backed,
                    Document: site.Occurrence.Document)))
            .Concat(named)
            .DistinctBy(edit => (edit.Key, edit.Range))
            .OrderBy(edit => edit.Key, StringComparer.Ordinal)
            .ThenBy(edit => edit.Range.Start);
        return new([.. edits], null) { Control = ControlInCompanionOf(context, symbols) is { } kept ? (kept.Form.Module, kept.Name) : null };
    }

    private static RenamePlan Refused(RenameRefusal refusal) => new([], refusal);

    // a use of the name that several declarations claim, one of the symbols among them: the rename could miss it.
    private static RenameRefusal? ClaimedUseOf(RenameContext context, IReadOnlyList<Symbol> symbols, NameOccurrences found, string name)
        => found.Occurrences.FirstOrDefault(occurrence => RenameBinding.CouldMean(context, symbols, occurrence)) is { Module: not null } use
            ? new(RenameRefusalKind.Unresolved, name, Module: use.Module, Position: use.Range.Start) { Document = use.Document }
            : null;

    // a type is named where it is declared, in an As clause, and where it qualifies a member of an Enum (MS-VBAL §5.6.16.7): its name is not a value's,
    // and is renamed where it means the type.
    private static RenamePlan PlanType(RenameContext context, Symbol type, string newName)
        => TypeConflictOf(context, type, newName) is { } taken ? Refused(taken) : PlanTypeNames(context, type, newName);

    private static RenamePlan PlanTypeNames(RenameContext context, Symbol type, string newName)
    {
        var written = NameOccurrences.Find(context, type.Name, context.Modules);
        if (ClaimedUseOf(context, [type], written, type.Name) is { } claimed)
        {
            return Refused(claimed);
        }

        // a name written as the type's whose meaning is not known, where it could be the type: the rename could miss it.
        if (written.Unknown
            .FirstOrDefault(unknown => unknown.Kind is OccurrenceKind.Name && unknown.Scope is { } scope && RenameBinding.IsTheType(context, type, scope.Uri))
            is { Module: not null } unresolved)
        {
            return Refused(new(RenameRefusalKind.Unresolved, type.Name, Module: unresolved.Module, Position: unresolved.Range.Start)
            {
                Document = unresolved.Document,
            });
        }

        var sites = TypeSites(context, type, type.Name).ToList();

        // where the type is named, the new name must mean nothing else: no other type, as near or nearer, and no value before a member of an Enum. Where a module
        // writes its own name, or a string adds a form by it (UserForms.Add), no scope is asked what it means.
        foreach (var (module, range, scope, kind, document) in sites.Where(site => site.Kind is not (OccurrenceKind.ModuleName or OccurrenceKind.ControlKey)))
        {
            var meant = context.Resolver.ResolveType(newName, ScopeKind.Local, scope.Uri).Symbol;
            if (meant is not null && meant.SemanticId != type.SemanticId && RenameBinding.ChainIndex(scope, meant) <= RenameBinding.ChainIndex(scope, type))
            {
                return Refused(new(RenameRefusalKind.Conflict, newName, NameOccurrences.Describe(meant), module, range.Start) { Document = document });
            }

            if (kind is OccurrenceKind.Name
                && RenameBinding.DeclarationsOf(context.Resolver.ResolveValue(newName, ScopeKind.Local, scope.Uri)).FirstOrDefault() is { } value)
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

        if (type is VBModuleSymbol or VBEnumMemberSymbol && TakenValueOf(context, type, newName) is { } refused)
        {
            return Refused(refused);
        }

        return new([.. sites
            .DistinctBy(site => (RenameModule.KeyOf(site.Module, site.Document ?? site.Module), site.Range))
            .OrderBy(site => RenameModule.KeyOf(site.Module, site.Document ?? site.Module), StringComparer.Ordinal)
            .ThenBy(site => site.Range.Start)
            .Select(site => new RenameEdit(site.Module, site.Range, newName, Document: site.Document))], null);
    }

    // where the code writes the new name as a value already (a variable, a procedure), a module or an Enum must not become what it means. A Type is not a value.
    private static RenameRefusal? TakenValueOf(RenameContext context, Symbol type, string newName)
    {
        var meanings = RenameBinding.DefinedTogether(context, type).Select(defined => defined.SemanticId).ToHashSet();
        foreach (var occurrence in NameOccurrences.Find(context, newName, context.Modules).Occurrences)
        {
            // MS-VBAL §5.6.12: after the project's name, the type or a class's default instance would be one more of what its modules declare by the name.
            if (MeantInItsProject(context, occurrence, type.Name).Any(meant => meanings.Contains(meant.SemanticId)))
            {
                return Refusal(occurrence, newName);
            }

            if (occurrence is not { Kind: OccurrenceKind.Name, Binding: { } binding })
            {
                continue;
            }

            var nearest = RenameBinding.ChainIndex(occurrence.Scope, type);
            if (nearest == int.MaxValue || NameOccurrences.SymbolOf(context, binding) is not { } value
                || nearest > RenameBinding.ChainIndex(occurrence.Scope, value))
            {
                continue;
            }

            // a procedure of an Enum's own module keeps its name (`Property Get PlayerType() As PlayerType`): in a value, the name is the procedure's.
            if (type is VBEnumMemberSymbol && IsProcedure(value)
                && NameOccurrences.ModuleOf(value.Uri).AbsoluteUri == NameOccurrences.ModuleOf(type.Uri).AbsoluteUri)
            {
                continue;
            }

            return Refusal(occurrence, NameOccurrences.Describe(value));
        }

        return null;

        RenameRefusal Refusal(NameOccurrence occurrence, string other)
            => new(RenameRefusalKind.Conflict, newName, other, occurrence.Module, occurrence.Range.Start) { Document = occurrence.Document };
    }

    // where a name means the type: its declaration, a module's own name, where a type is named, the qualifier of an Enum's member (a value's
    // place), a class's default instance, and for a form the string it is added by. With no type, every place the name names one.
    private static IEnumerable<(Uri Module, SourceRange Range, LexicalScope Scope, OccurrenceKind Kind, Uri? Document)> TypeSites(
        RenameContext context, Symbol? type, string name)
    {
        var meanings = type is null ? null : RenameBinding.DefinedTogether(context, type).Select(defined => defined.SemanticId).ToHashSet();
        return NameOccurrences.Find(context, name, context.Modules).Occurrences
            .Where(occurrence => meanings is null ? occurrence.Type is not null : occurrence.Meaning is { } meaning && meanings.Contains(meaning))
            .Select(occurrence => (occurrence.Module, occurrence.NameRange, occurrence.Scope, occurrence.Kind, occurrence.Document));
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

    // a module is named where its text writes its name (MS-VBAL §4.2), where its name means it, in the Implements directives of the classes that implement
    // it, and in the procedures that implement its members, which are named after it (MS-VBAL §5.3.1.9): only the part before the underscore is renamed.
    private static RenamePlan PlanModule(RenameContext context, VBModuleSymbol module, string newName)
    {
        if (InvalidityOfModule(newName) is { } invalid)
        {
            return Refused(invalid);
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

        var edits = named.Edits.ToList();
        if (VbNameInsertion(context, module, newName) is { } inserted)
        {
            edits.Add(inserted);
        }

        // a constant that the program's forms are given to add one: its string is the form's name there, and may be something else elsewhere.
        edits.AddRange(NameOccurrences.KeysInConstants(context, module.Name)
            .Where(given => given.Key.Binding == module.SemanticId)
            .Select(given => new RenameEdit(given.Text.Module, given.Text.Range, newName, IsInString: true, Document: given.Text.Document)));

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
            var start = occurrence.NameRange.Start;
            edits.Add(new RenameEdit(
                occurrence.Module, new SourceRange(start.Line, start.Character + offset, start.Line, start.Character + offset + length), part,
                Document: occurrence.Document));
        }

        return null;
    }

    // MS-VBAL §5.3.1.8, §5.3.1.9: the procedures bound to a renamed symbol are renamed with it, in the part of their name that is its: after the underscore
    // for the event they handle or the interface member they implement, before it for the WithEvents variable whose event they handle or the interface they
    // implement. A handler that does not match its event is bound to its variable or control only, and is renamed with that. A procedure that is only named
    // like a handler is bound to nothing, and is not renamed.
    private static RenameRefusal? BindingEdits(RenameContext context, IReadOnlyList<Symbol> symbols, string newName, List<RenameEdit> edits)
    {
        var renamed = symbols.DistinctBy(symbol => symbol.SemanticId).ToDictionary(symbol => symbol.SemanticId);
        foreach (var handling in ClassesOf(context))
        {
            // the accessors of a property are bound each, and renamed together.
            var parts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var binding in BindingsOf(context, handling).Values)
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

    // MS-VBAL §4.2, §5.2.3.3, §5.2.3.4: a module is named as no other module of its project, no project it is in or references, and no Public Type or Enum
    // of its project.
    private static RenameRefusal? ModuleConflictOf(RenameContext context, VBModuleSymbol module, string newName)
    {
        var declaring = NameOccurrences.ModuleOf(module.Uri);
        return ModuleConflictOf(context, declaring, newName, isNew: false)
            ?? (NameOccurrences.SymbolOf(context, new SemanticId(module.ParentUri)) is VBProjectSymbol { Name: var name } && string.Equals(name, newName, StringComparison.OrdinalIgnoreCase)
                ? new(RenameRefusalKind.Conflict, newName, newName, declaring)
                : null);
    }

    // whether a module that is added to a project cannot have the name; a project with no module has nothing that takes one.
    public static bool IsTakenForAModule(RenameContext context, string name)
        => context.Modules is [var any, ..] && ModuleConflictOf(context, any.Module, name, isNew: true) is not null;

    // the declaring module is renamed, or, for a new one, is any module of the project.
    private static RenameRefusal? ModuleConflictOf(RenameContext context, Uri declaring, string newName, bool isNew)
    {
        var project = ProjectOf(declaring);
        foreach (var other in context.Modules.Where(candidate => ProjectOf(candidate.Module) == project
            && (isNew || candidate.Module.AbsoluteUri != declaring.AbsoluteUri)))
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
        return meant is VBProjectSymbol ? new(RenameRefusalKind.Conflict, newName, newName, declaring) : null;
    }

    // MS-VBAL §4.2: a document's own module whose source does not name it is named by its file. Its rename writes its VB_Name where its first attribute goes,
    // after its header. A block's module is named by its header, never by a VB_Name.
    private static RenameEdit? VbNameInsertion(RenameContext context, Symbol module, string newName)
    {
        var at = NameOccurrences.ModuleOf(module.Uri);
        if (context.Modules.FirstOrDefault(each => !each.IsBlock && each.Is(at, null)) is not { } source || ModuleHeader.NameRangeOf(source.Source) is not null)
        {
            return null;
        }

        var line = ModuleHeader.AttributesLineOf(source.Source);
        var newLine = source.Source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var (start, text) = (new SourcePosition(line, 0), ModuleHeader.NameAttribute(newName, newLine));
        // a header that reaches the end of a text with no last line break has no line after it: the attribute goes on a line of its own, at the end.
        if (!source.Source.EndsWith('\n') && ModuleHeader.AttributesLineOf(source.Source + newLine) != line)
        {
            var last = source.Source[(source.Source.LastIndexOf('\n') + 1)..];
            (start, text) = (new SourcePosition(source.Source.Count(character => character == '\n'), last.Length), newLine + text);
        }

        return new RenameEdit(source.Module, new SourceRange(start, start), text, Document: source.Document);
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
            .Select(occurrence => new RenameEdit(occurrence.Module, occurrence.NameRange, newName, Document: occurrence.Document));
        return new([.. qualifiers.OrderBy(edit => edit.Key, StringComparer.Ordinal).ThenBy(edit => edit.Range.Start)], null) { Project = project.Name };
    }

    // a control is named in its form's designer block too: a Visual Basic 6.0 form's is the module's text, where the rename edits it; a UserForm's
    // designer keeps its controls' names in the form's .frx, and an RDForms form keeps them in its .xaml, which the rename's service writes
    // (ControlInCompanionOf). A property of a Visual Basic 6.0 form that holds the control's name may name it (an UpDown's BuddyControl), and what renaming
    // the control does to it is not known: that rename is refused.
    private static RenameRefusal? ControlRefusalOf(RenameContext context, Symbol control)
    {
        return FormOf(context, control) switch
        {
            { Designer.Kind: FormDesignerKind.VisualBasic6 } form => FormDesigner.PropertiesNaming(form.Source, control.Name) is [var naming, ..]
                ? new(RenameRefusalKind.ControlNamedByProperty, control.Name, $"{naming.Owner}.{naming.Property}")
                : null,
            { Designer.Kind: FormDesignerKind.MSForms or FormDesignerKind.RDForms } => null,
            _ => new(RenameRefusalKind.Control, control.Name),
        };
    }

    // whether what a rename renames is a UserForm's control, whose name its form's .frx keeps.
    internal static bool IsUserFormControl(RenameContext context, RenameTarget target)
        => ControlInCompanionOf(context, [.. target.Symbols.Select(id => NameOccurrences.SymbolOf(context, id)).OfType<Symbol>()])
            is { Form.Designer.Kind: FormDesignerKind.MSForms };

    // the control a rename renames whose name its form keeps outside the module's text: a UserForm's in its .frx, an RDForms form's in its .xaml.
    private static (RenameModule Form, string Name)? ControlInCompanionOf(RenameContext context, IReadOnlyList<Symbol> symbols)
        => symbols.FirstOrDefault(symbol => symbol.GetProperty(SymbolProperties.DesignerControl)) is { } control
            && FormOf(context, control) is { Designer.Kind: FormDesignerKind.MSForms or FormDesignerKind.RDForms } form
            ? (form, control.Name)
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
            var nearest = symbols.Min(symbol => RenameBinding.ChainIndex(occurrence.Scope, symbol));
            if (RenameBinding.DeclarationsOf(context.Resolver.ResolveValue(newName, ScopeKind.Local, occurrence.Scope.Uri))
                .FirstOrDefault(found => !targets.Contains(found.SemanticId) && RenameBinding.ChainIndex(occurrence.Scope, found) <= nearest) is { } meant)
            {
                return ConflictWith(newName, meant, occurrence);
            }
        }

        // the project's name before a name means what exactly one of its modules declares by it (MS-VBAL §5.6.12): the new name must mean nothing there yet.
        foreach (var occurrence in renamed)
        {
            if (MeantInItsProject(context, occurrence, newName).FirstOrDefault(found => !targets.Contains(found.SemanticId)) is { } meant)
            {
                return ConflictWith(newName, meant, occurrence);
            }
        }

        // where the code writes the new name already, the symbol must not become what it means: not nearer than what it means now, nor as near.
        var current = NameOccurrences.Find(context, newName, context.Modules);
        foreach (var occurrence in current.Occurrences.Where(occurrence => !(occurrence.Binding is { } binding && targets.Contains(binding))))
        {
            if (symbols.Any(symbol => MeantInItsProject(context, occurrence, symbol.Name).Any(found => found.SemanticId == symbol.SemanticId)))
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

    // what a name would mean where an occurrence is written after its project's name (`Billing.Total`): each declaration that claims it; none anywhere else.
    private static IEnumerable<Symbol> MeantInItsProject(RenameContext context, NameOccurrence occurrence, string name)
        => occurrence.Owner is { } owner && NameOccurrences.SymbolOf(context, owner) is VBProjectSymbol project
            ? RenameBinding.DeclarationsOf(context.Resolver.ResolveMember(project, name, occurrence.Scope.Uri))
            : [];

    private static RenameRefusal ConflictWith(string newName, Symbol other, NameOccurrence? where = null)
    {
        var at = where?.Module ?? (other is WorkspaceSymbol declared ? NameOccurrences.ModuleOf(other.Uri) : null);
        var position = where?.Range.Start ?? (other as WorkspaceSymbol)?.PrimarySelectionRange.Start ?? default;
        return new(RenameRefusalKind.Conflict, newName, NameOccurrences.Describe(other), at, position);
    }

    internal static bool Contains(SourceRange range, SourcePosition position) => range.Start <= position && position <= range.End;
}
