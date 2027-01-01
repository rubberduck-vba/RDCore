using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.Completion;
using RDCore.SDK.Model.Symbols.Operators;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Platform;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.Symbols;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.LanguageCore.Refactoring;

internal enum OccurrenceKind
{
    Declaration,

    // MS-VBAL §5.6.10
    Name,

    // MS-VBAL §5.4.2.20: the name after RaiseEvent, which no scope but its module's declares.
    RaisedEvent,

    // MS-VBAL §5.6.12
    Member,

    // MS-VBAL §5.6.4: the last name of what an As clause, New, TypeOf ... Is or Implements names. No value of its name is meant there.
    Type,

    // MS-VBAL §5.6.13.1
    NamedArgument,

    Attribute,

    // MS-VBAL §4.2: a module's own name, where its text writes it: its VB_Name, a block's header, the first line of a form's designer.
    ModuleName,

    // MS-VBAL §6.1.2.8.1.1
    String,

    // MS-VBAL §5.6.13, §5.6.14: the text that finds a control in a collection of its form's (Controls("Text1"), Me!Text1), or a form among the program's
    // (UserForms.Add("UserForm1")). No scope is asked what it means.
    ControlKey,
}

// MS-VBAL §5.3.1.7
internal enum NameAccess
{
    Read,

    // MS-VBAL §5.4.3.8
    Let,

    // MS-VBAL §5.4.3.9
    Set,

    // MS-VBAL §5.3.1, §5.6.2.1
    Result,
}

internal readonly record struct NameOccurrence(
    Uri Module, SourceRange Range, SemanticId? Binding, OccurrenceKind Kind, LexicalScope Scope, string? Qualifier = null,
    SyntaxNode? Node = null, ExpressionFact? Fact = null, SemanticId? Owner = null, Uri? Document = null)
{
    // what names the module it is written in (RenameModule.Key): its range is a position of that module's document.
    public string Key => RenameModule.KeyOf(Module, Document ?? Module);

    // the type the name names: where a type is named, and where a name means no value. It is the symbol itself, as no scope declares an intrinsic type.
    public Symbol? Type { get; init; }

    // what the name refers to: the value or the member it is bound to, or else the type it names. A name of an intrinsic type refers to no declaration.
    public SemanticId? Meaning => Binding ?? (Kind is OccurrenceKind.Type ? null : Type?.SemanticId);

    // MS-VBAL §5.6.13.1: what the call a named argument is written in calls, and what the static pass knows of it; null for any other name.
    public (ExpressionNode Expression, ExpressionFact Fact)? Callee { get; init; }

    // MS-VBAL §3.3.5.3: whether the name is written in brackets, which the range covers and which are not part of the name.
    public bool IsBracketed { get; init; }

    // how a key may be a control's, where its form is not known.
    public LikelyControl? Likely { get; init; }

    // the name without its brackets: what a rename replaces.
    public SourceRange NameRange => IsBracketed
        ? new(new(Range.Start.Line, Range.Start.Character + 1), new(Range.End.Line, Range.End.Character - 1))
        : Range;
}

internal sealed record class NameOccurrences(IReadOnlyList<NameOccurrence> Occurrences, IReadOnlyList<NameOccurrence> Unknown)
{
    // the keys that may name a control of a form that is not known. A key that names no control is in no list.
    public IReadOnlyList<NameOccurrence> LikelyKeys { get; init; } = [];

    public static string? NameAt(RenameModule module, SourcePosition position) => WrittenAt(module, position)?.Name;

    // whether what is written at the position is a string or a key, which is a name only where it is a control's.
    public static bool IsKeyAt(RenameModule module, SourcePosition position) => WrittenAt(module, position) is { Kind: OccurrenceKind.ControlKey };

    private static WrittenName? WrittenAt(RenameModule module, SourcePosition position)
    {
        foreach (var written in WrittenNames(module))
        {
            if (Contains(written.Range, position))
            {
                return written;
            }
        }

        return null;
    }

    // MS-VBAL §5.6.2.1, §5.4.3.6, §5.4.3.7
    public static IReadOnlyDictionary<SourcePosition, NameAccess> AssignedIn(RenameModule module)
    {
        var assigned = new Dictionary<SourcePosition, NameAccess>();
        foreach (var procedure in module.Syntax.Descendants().OfType<MemberDeclarationNode>().Where(member => member.MemberKind.IsProcedure()))
        {
            if (procedure.MemberKind is MemberKind.Function or MemberKind.PropertyGet)
            {
                foreach (var (node, parent) in procedure.WrittenNodesWithParent())
                {
                    // the name before a dot is the result variable, an object the member after it is of (Filled.Add): the member is not.
                    if (node is SimpleNameExpressionNode name
                        && string.Equals(name.IdentifierName, procedure.Name, StringComparison.OrdinalIgnoreCase)
                        && parent is not (IndexExpressionNode or CallStatementNode)
                        && !(parent is MemberAccessExpressionNode access && ReferenceEquals(access.Member, name)))
                    {
                        assigned[name.SourceLocation.Range.Start] = NameAccess.Result;
                    }
                }
            }

            foreach (var assignment in procedure.Descendants().OfType<AssignmentStatementNode>())
            {
                if (AssignedName(assignment.Target) is not { } name)
                {
                    continue;
                }

                var isResult = procedure.MemberKind is MemberKind.Function or MemberKind.PropertyGet
                    && assignment.Target is SimpleNameExpressionNode
                    && string.Equals(name.IdentifierName, procedure.Name, StringComparison.OrdinalIgnoreCase);
                assigned[name.SourceLocation.Range.Start] = isResult
                    ? NameAccess.Result
                    : assignment.Kind == AssignmentKind.Set ? NameAccess.Set : NameAccess.Let;
            }
        }

        return assigned;
    }

    // the name an assignment's target assigns: the name, or the member after a dot, of what is called with arguments or not - through as many argument lists
    // as are written after it (`a(1)(2) = x`), one at a time.
    private static SimpleNameExpressionNode? AssignedName(ExpressionNode target)
    {
        while (target is IndexExpressionNode index)
        {
            target = index.Callee;
        }

        return target switch
        {
            SimpleNameExpressionNode name => name,
            MemberAccessExpressionNode access => access.Member,
            _ => null,
        };
    }

    public static LexicalScope ScopeOf(RenameContext context, RenameModule module, SourcePosition position) => ScopeAt(context, module, position);

    // the names under a node that the scopes they are written in find (MS-VBAL §5.6.10): neither the member a member access names nor the event a RaiseEvent
    // raises (MS-VBAL §5.4.2.20) is one, which no local hides.
    public static IEnumerable<SimpleNameExpressionNode> ScopedNamesOf(SyntaxNode node)
    {
        var nodes = node.Descendants().ToList();
        var others = StatementStaticSemanticsEvaluator.RaisedNamesIn(nodes.Prepend(node));
        others.UnionWith(nodes.OfType<MemberAccessExpressionNode>().Select(access => access.Member));
        return nodes.OfType<SimpleNameExpressionNode>().Where(name => !others.Contains(name));
    }

    // the names of values, events and members written in a range, and those of types when they are asked for, but for the intrinsic types, which no code
    // declares.
    public static IEnumerable<string> NamesIn(RenameModule module, SourceRange range, bool withTypes = false)
        => WrittenNames(module)
            .Where(written => Contains(range, written.Range.Start) && (written.Kind is OccurrenceKind.Name or OccurrenceKind.RaisedEvent or OccurrenceKind.Member
                || withTypes && written.Kind is OccurrenceKind.Type && !IntrinsicVBTypes.IsIntrinsic(written.Name)))
            .Select(written => written.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<SourcePosition> DeclarationsIn(RenameModule module, SourceRange range)
        => WrittenNames(module)
            .Where(written => written.Kind is OccurrenceKind.Declaration && Contains(range, written.Range.Start))
            .Select(written => written.Range.Start);

    // the names written in a range of a module (MS-VBAL §5.6.10), each bound as Find binds it, in the order of the text: a name whose meaning is not known is
    // left out. The static pass runs once, on one large-stack thread.
    public static IReadOnlyList<NameOccurrence> NamesWrittenIn(RenameContext context, RenameModule module, SourceRange range)
    {
        if (!LargeStackThread.IsCurrent)
        {
            return LargeStackThread.Run(() => NamesWrittenIn(context, module, range));
        }

        var facts = FactsOf(context, module);
        var written = new List<NameOccurrence>();
        foreach (var name in NamesOf(context, module).Where(name => name.Kind is OccurrenceKind.Name && Contains(range, name.Range.Start)))
        {
            var scope = ScopeAt(context, module, name.Range.Start);
            if (BindingOf(context, module, name, facts, scope) is { Known: true } bound)
            {
                written.Add(new NameOccurrence(module.Module, name.Range, bound.Binding, name.Kind, scope, Node: name.Node, Document: module.Document));
            }
        }

        return [.. written.OrderBy(occurrence => occurrence.Range.Start.Line).ThenBy(occurrence => occurrence.Range.Start.Character)];
    }

    // the static pass recurses once per expression level: one large-stack thread for the call, not one per module or expression.
    public static NameOccurrences Find(RenameContext context, string name, IEnumerable<RenameModule> modules)
    {
        if (!LargeStackThread.IsCurrent)
        {
            return LargeStackThread.Run(() => Find(context, name, modules));
        }

        var occurrences = new List<NameOccurrence>();
        var unknown = new List<NameOccurrence>();
        var likelyKeys = new List<NameOccurrence>();
        // a module that writes no VB_Name of its own, or an empty one, is named by its file: its text may not have its name.
        foreach (var module in modules.Where(module => module.Source.Contains(name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(SymbolUri.ModuleNameOf(module.Module), name, StringComparison.OrdinalIgnoreCase)))
        {
            var facts = FactsOf(context, module);
            var lines = LinesOf(module.Source);
            foreach (var node in module.Syntax.WrittenDescendants())
            {
                // a name written in an expression the parser kept as text is not analyzed (RD-VBAL 2.6.1): what it refers to there is not known.
                if (node is UnbuiltExpressionTriviaNode unbuilt)
                {
                    foreach (var unbuiltName in unbuilt.Names.Where(each => string.Equals(each.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        var kind = unbuiltName.IsMember ? OccurrenceKind.Member : OccurrenceKind.Name;
                        unknown.Add(new NameOccurrence(
                            module.Module, unbuiltName.Range, null, kind, ScopeAt(context, module, unbuiltName.Range.Start), Document: module.Document));
                    }
                }

                unknown.AddRange(NamedByStrings(context, module, node, lines, name));
            }

            foreach (var written in NamesOf(context, module).Where(written => string.Equals(written.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                var node = written.Node;
                var scope = ScopeAt(context, module, written.Range.Start);
                if (written.Kind is OccurrenceKind.ControlKey)
                {
                    var form = node switch
                    {
                        IndexExpressionNode index => FormAddedBy(context, module, index.Callee, written.Name, scope),
                        CallStatementNode call => FormAddedBy(context, module, call.Callee, written.Name, scope),
                        _ => null,
                    };
                    var (control, likely) = form is null && node is ExpressionNode key ? KeysIn(context, module, facts, scope).Of(key) : default;
                    var keyed = form ?? control?.SemanticId;
                    if (keyed is not null || likely is not null)
                    {
                        (keyed is not null ? occurrences : likelyKeys).Add(new NameOccurrence(
                            module.Module, written.Range, keyed, written.Kind, scope, Node: node, Document: module.Document)
                        {
                            IsBracketed = IsBracketed(lines, written.Range.Start),
                            Likely = likely,
                        });
                    }

                    continue;
                }

                var (binding, type, known) = BindingOf(context, module, written, facts, scope);

                // the name of an event its module does not declare names nothing: no value, and no type.
                if (written.Kind is OccurrenceKind.RaisedEvent && binding is null)
                {
                    continue;
                }

                var fact = facts.GetValueOrDefault(node.Identity);
                var owner = written.Kind is OccurrenceKind.Member && node is MemberAccessExpressionNode { Owner: { } before } ? FactOf(context, before, facts, scope)?.Binding : null;
                var callee = written.Kind is OccurrenceKind.NamedArgument ? CalleeOf(written.Parent) : null;
                var occurrence = new NameOccurrence(
                    module.Module, written.Range, binding, written.Kind, scope, Node: node, Fact: fact, Owner: owner, Document: module.Document)
                {
                    IsBracketed = IsBracketed(lines, written.Range.Start),
                    Type = type,
                    Callee = callee is not null && FactOf(context, callee, facts, scope) is { } called ? (callee, called) : null,
                };
                (known ? occurrences : unknown).Add(occurrence);
            }
        }

        return new(occurrences, unknown) { LikelyKeys = likelyKeys };
    }

    // the constants whose text is the name and that a collection of controls is given (Controls(BOX)), or the program's forms to add one
    // (UserForms.Add(FORM_NAME)): the name in the constant's own string, which can be used for something else, with each place that gives it to one.
    public static IReadOnlyList<(NameOccurrence Text, NameOccurrence Key)> KeysInConstants(RenameContext context, string name)
    {
        if (!LargeStackThread.IsCurrent)
        {
            return LargeStackThread.Run(() => KeysInConstants(context, name));
        }

        var keys = new List<(NameOccurrence, NameOccurrence)>();
        foreach (var module in context.Modules.Where(module => module.Source.Contains(name, StringComparison.OrdinalIgnoreCase)))
        {
            var lines = LinesOf(module.Source);
            foreach (var constant in module.Syntax.WrittenDescendants().OfType<ConstantDeclarationNode>())
            {
                if (NameWrittenIn(constant.Children.OfType<LiteralExpressionNode>().FirstOrDefault(), lines) is not var (text, range)
                    || !string.Equals(text, name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var named = Find(context, constant.Name, context.Modules).Occurrences;
                if (named.FirstOrDefault(occurrence => ReferenceEquals(occurrence.Node, constant)).Binding is not { } declared)
                {
                    continue;
                }

                var written = new NameOccurrence(
                    module.Module, range, null, OccurrenceKind.String, ScopeAt(context, module, range.Start), Document: module.Document);
                foreach (var use in named.Where(occurrence => occurrence.Binding == declared && occurrence.Kind is OccurrenceKind.Name or OccurrenceKind.Member))
                {
                    var user = context.Modules.First(candidate => candidate.Key == use.Key);
                    if (user.Syntax.WrittenDescendants().FirstOrDefault(node => SoleArgumentOf(node) is var (_, only)
                            && ReferenceEquals(only is NamedArgumentNode argument ? argument.Value : only, use.Node)) is not { } given)
                    {
                        continue;
                    }

                    var form = FormAddedBy(context, user, SoleArgumentOf(given)!.Value.Callee, name, use.Scope);
                    var (control, likely) = form is null && given is IndexExpressionNode index
                        ? KeysIn(context, user, FactsOf(context, user), use.Scope).Of(index, name)
                        : default;
                    var keyed = form ?? control?.SemanticId;
                    if (keyed is not null || likely is not null)
                    {
                        keys.Add((written, new NameOccurrence(
                            use.Module, use.Range, keyed, OccurrenceKind.ControlKey, use.Scope, Node: given, Document: use.Document)
                        {
                            Likely = likely,
                        }));
                    }
                }
            }
        }

        return keys;
    }

    // what is called with one argument, and the argument: as an expression, or as a statement without Call.
    private static (ExpressionNode Callee, ExpressionNode Argument)? SoleArgumentOf(SyntaxNode node) => node switch
    {
        IndexExpressionNode { Arguments: [var only] } index => (index.Callee, only),
        CallStatementNode { Arguments: [var only] } call => (call.Callee, Ungrouped(only)),
        _ => null,
    };

    // MS-VBAL §5.4.2.1: without Call, parentheses around the one argument of a statement are no argument list, but group the argument.
    private static ExpressionNode Ungrouped(ExpressionNode argument)
        => argument is VBUnaryOperatorExpressionNode { Token: OperatorSymbolNames.UnaryLetCoerceOp, Operand: var grouped } ? grouped : argument;

    // the form that is added by its name: the callee is the program's forms' Add, and the name a form module of the project's.
    private static SemanticId? FormAddedBy(RenameContext context, RenameModule module, ExpressionNode callee, string name, LexicalScope scope)
    {
        if (callee is not MemberAccessExpressionNode access || !LoadedForms.IsAdd(access)
            || (access.Owner ?? module.Syntax.WithExpressionAround(access.SourceLocation)) is not { } forms
            || !LoadedForms.IsGivenBy(new StaticEvaluationContext(context.Resolver, scope, Environment: context.Environment), forms))
        {
            return null;
        }

        var named = context.Modules.FirstOrDefault(candidate => string.Equals(SymbolUri.ModuleNameOf(candidate.Module), name, StringComparison.OrdinalIgnoreCase));
        return named is not null && SymbolOf(context, new SemanticId(named.Module)) is VBClassModuleSymbol form && FormObject.IsFormClass(form)
            ? form.SemanticId
            : null;
    }

    private static ControlKeys KeysIn(
        RenameContext context, RenameModule module, IReadOnlyDictionary<SyntaxNodeId, ExpressionFact> facts, LexicalScope scope)
        => new(new StaticEvaluationContext(context.Resolver, scope, Environment: context.Environment),
            expression => FactOf(context, expression, facts, scope), access => module.Syntax.WithExpressionAround(access.SourceLocation));

    public static Symbol? SymbolOf(RenameContext context, SemanticId id)
        => context.ScopeTree.SymbolOf(id) ?? TypeFieldOf(context, id) ?? InheritedMemberOf(context, id);

    // a field of a Type is not declared by a scope: it is a member of the type.
    private static Symbol? TypeFieldOf(RenameContext context, SemanticId id)
    {
        var fragment = SymbolUri.PathOf(id.Uri);
        var dot = fragment.LastIndexOf('.');
        if (dot <= 0)
        {
            return null;
        }

        var parentUri = new UriBuilder(id.Uri) { Fragment = fragment[..dot] }.Uri;
        return SymbolOf(context, new SemanticId(parentUri)) is VBUserDefinedTypeMemberSymbol type
            && FieldOf(type, fragment[(dot + 1)..]) is { } field && field.SemanticId == id
            ? field
            : null;
    }

    // a member of the class whose members a module's code names as its own is not declared by a scope either, and is bound as the resolver binds it: the
    // host's class, for a document module, or the base class, for a UserControl, a PropertyPage or a UserDocument (an unqualified BackColor in a
    // UserControl is VB.UserControl.BackColor).
    private static Symbol? InheritedMemberOf(RenameContext context, SemanticId id)
        => context.Modules
            .Select(module => context.ScopeTree.SymbolOf(new SemanticId(module.Module)))
            .OfType<VBClassModuleSymbol>()
            .Where(module => module.HostClass is not null || module.BaseClass is not null)
            .Select(module => VBProjectSymbol.ResolveHostClass(context.Resolver, module) ?? VBProjectSymbol.ResolveBaseClass(context.Resolver, module))
            .OfType<VBClassModuleSymbol>()
            .SelectMany(inherited => inherited.DefaultInterfaceMembers)
            .FirstOrDefault(member => member is not VBEventMemberSymbol && member.SemanticId == id);

    // a field of a Type, by its name.
    private static Symbol? FieldOf(VBUserDefinedTypeMemberSymbol type, string name)
        => type.Members.FirstOrDefault(field => string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase));

    public static Uri ModuleOf(Uri symbol)
        => new UriBuilder(symbol) { Fragment = SymbolUri.ModuleNameOf(symbol) }.Uri;

    // whether the code or a designer of the workspace declares the symbol. A form's class has the members of its library's form (Show, Caption) at the form's
    // address too: they are the library's, and so are their parameters. A control is the form's own.
    public static bool IsDeclaredBy(RenameContext context, Symbol symbol)
    {
        var member = symbol is VBParameterSymbol ? SymbolOf(context, new SemanticId(symbol.ParentUri)) : symbol;
        if (member is not null && FormObject.IsDeclaredBy(member) && !member.GetProperty(SymbolProperties.DesignerControl))
        {
            return false;
        }

        return IsOfAModule(context, symbol);
    }

    // whether the symbol's address is under a module of the workspace, which a library's never is.
    public static bool IsOfAModule(RenameContext context, Symbol symbol)
    {
        var module = ModuleOf(symbol.Uri).AbsoluteUri;
        return context.Modules.Any(candidate => candidate.Module.AbsoluteUri == module);
    }

    public static Symbol? SiblingNamed(RenameContext context, Symbol symbol, string name)
    {
        if (symbol is VBUserDefinedTypeFieldSymbol && SymbolOf(context, new SemanticId(symbol.ParentUri)) is VBUserDefinedTypeMemberSymbol type)
        {
            return FieldOf(type, name);
        }

        var declaring = context.ScopeTree.ScopeFor(symbol.Uri).SelfAndAncestors()
            .FirstOrDefault(scope => scope.DeclaredAs(symbol.Name).Any(declared => declared.SemanticId == symbol.SemanticId));
        return declaring?.DeclaredAs(name).FirstOrDefault(declared => declared.SemanticId != symbol.SemanticId);
    }

    public static string Describe(Symbol symbol) => SymbolUri.QualifiedNameOf(symbol.Uri) is { Length: > 0 } path ? path : symbol.Name;

    // the facts of the modules asked about, by the key of each, kept as long as their tree: a changed workspace is composed again, as another tree.
    private static readonly ConditionalWeakTable<ScopeTree, ConcurrentDictionary<string, ModuleFacts>> Kept = new();

    // what the static pass binds the expressions of each procedure of the module to: on a large-stack thread, which a caller that is on one already is.
    private static IReadOnlyDictionary<SyntaxNodeId, ExpressionFact> FactsOf(RenameContext context, RenameModule module)
    {
        if (!LargeStackThread.IsCurrent)
        {
            return LargeStackThread.Run(() => FactsOf(context, module));
        }

        // a library source is not part of what the tree is made of, and what it answers can change while the tree lives.
        if (context.Environment is { Libraries: not null })
        {
            return Analyze(context, module);
        }

        return KeptOf(context, module).Of(context, module);
    }

    private static ModuleFacts KeptOf(RenameContext context, RenameModule module)
        => Kept.GetOrCreateValue(context.ScopeTree)
            .AddOrUpdate(module.Key, _ => new ModuleFacts(context, module), (_, kept) => kept.IsOf(context, module) ? kept : new ModuleFacts(context, module));

    // the names the module writes, kept with its facts.
    private static IReadOnlyList<WrittenName> NamesOf(RenameContext context, RenameModule module)
        => context.Environment is { Libraries: not null } ? [.. WrittenNames(module)] : KeptOf(context, module).NamesOf(module);

    // the facts and the names of one module, with everything the static pass reads besides the tree. It holds neither the context nor the module, which have
    // the text of the documents.
    private sealed class ModuleFacts(RenameContext context, RenameModule module)
    {
        private readonly ModuleNode _syntax = module.Syntax;
        private readonly FormDescriptor? _designer = module.Designer;
        private readonly SourceRange? _headerName = module.HeaderName;
        private readonly ISymbolResolver _resolver = context.Resolver;
        private readonly StaticEnvironment? _environment = context.Environment;
        private readonly SDK.Workspace.SupportedLanguage? _language = context.Language;
        private readonly Lock _pass = new();
        private IReadOnlyDictionary<SyntaxNodeId, ExpressionFact>? _facts;
        private IReadOnlyList<WrittenName>? _names;

        // the environment is compared by value, as each request makes its own; the others by reference.
        public bool IsOf(RenameContext asked, RenameModule part)
            => ReferenceEquals(_syntax, part.Syntax) && ReferenceEquals(_designer, part.Designer) && _headerName == part.HeaderName
                && ReferenceEquals(_resolver, asked.Resolver) && _environment == asked.Environment && ReferenceEquals(_language, asked.Language);

        // a request that asks while another's pass runs waits for it. A pass that throws leaves no facts: the one that waited makes its own.
        public IReadOnlyDictionary<SyntaxNodeId, ExpressionFact> Of(RenameContext asked, RenameModule part)
        {
            lock (_pass)
            {
                return _facts ??= Analyze(asked, part);
            }
        }

        public IReadOnlyList<WrittenName> NamesOf(RenameModule part)
        {
            lock (_pass)
            {
                return _names ??= [.. WrittenNames(part)];
            }
        }
    }

    private static Dictionary<SyntaxNodeId, ExpressionFact> Analyze(RenameContext context, RenameModule module)
    {
        var facts = new Dictionary<SyntaxNodeId, ExpressionFact>();
        foreach (var (declaration, scope, model) in ModelsOf(context, module))
        {
            foreach (var (node, fact) in model.Expressions)
            {
                facts[node] = fact;
            }

            // the name of the event a RaiseEvent raises is not an expression: the pass has no fact of it.
            foreach (var statement in declaration.Descendants().OfType<KeywordStatementNode>())
            {
                if (statement is { Token: Tokens.RaiseEvent, Inputs: [SimpleNameExpressionNode name, ..] })
                {
                    facts[name.Identity] = new ExpressionFact(name.Identity, name.SourceLocation, null, ExpressionClassification.Unknown,
                        StatementStaticSemanticsEvaluator.RaisedEventOf(scope, name)?.SemanticId, default);
                }
            }
        }

        return facts;
    }

    // what the static pass states of each procedure of the module, with its scope. arguments, where it is given, gets the parameter each argument of a call of
    // the module's own procedures is given.
    private static IEnumerable<(MemberDeclarationNode Declaration, LexicalScope Scope, ProcedureSemanticModel Model)> ModelsOf(
        RenameContext context, RenameModule module, ArgumentParameters? arguments = null)
    {
        foreach (var declaration in module.Syntax.Children.OfType<MemberDeclarationNode>().Where(declaration => declaration.MemberKind.IsProcedure()))
        {
            var origin = CompletionCandidates.OriginAt(context.ScopeTree, module.Module, declaration.SourceLocation.Range.Start, module.Document);
            var scope = context.ScopeTree.ScopeFor(origin);
            if (scope.Kind != LexicalScopeKind.Procedure)
            {
                continue;
            }

            yield return (declaration, scope, StatementStaticSemanticsEvaluator.Analyze(new SemanticId(origin), new StatementBlock([.. declaration.Children]),
                new StaticSemanticsOptions(Language: context.Language, DrawsOnMe: GraphicsStatementStaticSemantics.DrawsOnMe(module.Designer)),
                declaration.MemberKind,
                new StaticEvaluationContext(context.Resolver, scope, Environment: context.Environment) { Arguments = arguments }));
        }
    }

    // what the code of the module does with the parameters of its procedures, by the parameter, as DeclarationUsage counts it: an argument passed on to a
    // procedure of the module is followed there. No count is stated for a parameter of a procedure that was not fully analyzed.
    public static IReadOnlyDictionary<SemanticId, DeclarationFact> ParametersOf(RenameContext context, RenameModule module)
    {
        if (!LargeStackThread.IsCurrent)
        {
            return LargeStackThread.Run(() => ParametersOf(context, module));
        }

        if (!context.ScopeTree.TryGetScope(module.Module, out var scope))
        {
            return new Dictionary<SemanticId, DeclarationFact>();
        }

        // the members go with their parameters: that is how a Declare is known to have no code to follow.
        var declared = DeclarationUsage.DeclaredBy(scope.Declarations.OfType<VBTypeMemberSymbol>()).ToList();
        var arguments = new ArgumentParameters();
        var models = ModelsOf(context, module, arguments).Select(each => each.Model).ToList();
        return DeclarationUsage.Of(declared.OfType<VBParameterSymbol>(), models, byRefArguments: DeclarationUsage.ArgumentsOf(declared, models, arguments))
            .ToDictionary(fact => fact.Symbol);
    }

    // what the name refers to, the type it names, and whether that is known: a type is looked up as one and never as a value; for a value, the fact of the
    // pass, or the expression evaluated on its own where the pass did not evaluate it.
    private static (SemanticId? Binding, Symbol? Type, bool Known) BindingOf(
        RenameContext context, RenameModule module, WrittenName written, IReadOnlyDictionary<SyntaxNodeId, ExpressionFact> facts, LexicalScope scope)
    {
        if (written.Kind is OccurrenceKind.ModuleName)
        {
            return (new SemanticId(module.Module), null, true);
        }

        if (written.Kind is OccurrenceKind.Type)
        {
            var type = TypeNamed(context, written.Qualifier, written.Name, scope);
            return (type is StaticSymbol ? null : type?.SemanticId, type, true);
        }

        if (written.IsQualifier)
        {
            return (context.Resolver.ResolveQualifier(written.Name, ScopeKind.Global, scope.Uri).Symbol?.SemanticId, null, true);
        }

        var (binding, known) = ValueOf(context, module, written.Node, written.Parent, facts, scope);

        // a name that means no value where one is written can be a type's: a class with no default instance.
        return (binding, known && binding is null && written.Kind is OccurrenceKind.Name ? TypeNamed(context, null, written.Name, scope) : null, known);
    }

    // MS-VBAL §5.6.4: the type a name names in the code of a scope, as New binds the class it creates; none for a name that names no type.
    private static Symbol? TypeNamed(RenameContext context, string? qualifier, string name, LexicalScope scope)
    {
        Symbol? Named(string? qualifiedBy, string named) => VBProjectSymbol.ResolveQualifiedType(
            context.Resolver, qualifiedBy, named, scope.Uri, ProjectVisibility.Instance, ProjectVisibility.ProjectOf(scope)).Symbol;

        var type = Named(qualifier, name);
        if (type is not null || qualifier is null)
        {
            return type;
        }

        // an Enum named by its module (Pens.Color, Proof.Pens.Color) is not bound as a type, and the code of a ReDim, a Const or a field of a Type that names
        // it so is not refused: it is the Enum of that module that is meant.
        var (project, module) = VBProjectSymbol.SplitWrittenName(qualifier);
        var declaring = project is null ? context.Resolver.ResolveQualifier(module, ScopeKind.Global, scope.Uri).Symbol : Named(project, module);
        return declaring is VBModuleSymbol && context.ScopeTree.TryGetScope(declaring.Uri, out var members)
            ? members.DeclaredAs(name).OfType<VBEnumMemberSymbol>().FirstOrDefault()
            : null;
    }

    private static (SemanticId? Binding, bool Known) ValueOf(
        RenameContext context, RenameModule module, SyntaxNode node, SyntaxNode? parent, IReadOnlyDictionary<SyntaxNodeId, ExpressionFact> facts, LexicalScope scope)
    {
        switch (node)
        {
            case SimpleNameExpressionNode name:
                return FactOf(context, name, facts, scope) is { } simple ? (simple.Binding, true) : (null, false);

            case MemberAccessExpressionNode access:
                // the object of a With block is known only to the walk of the block: an access relative to it that the walk did not bind is not known.
                var member = facts.TryGetValue(access.Identity, out var walked) ? walked : access.Owner is null ? null : FactOf(context, access, facts, scope);
                return member is null ? (null, false) : (member.Binding, true);

            case NamedArgumentNode argument:
                if (CalleeOf(parent) is not { } callee || FactOf(context, callee, facts, scope) is not { } called)
                {
                    return (null, false);
                }

                // a named argument of a procedure that is called late-bound is no parameter the workspace declares.
                if (called.Binding is not { } procedure || !context.ScopeTree.TryGetScope(procedure.Uri, out var parameters))
                {
                    return (null, true);
                }

                var parameter = parameters.DeclaredAs(argument.Name).OfType<VBParameterSymbol>()
                    .FirstOrDefault(declared => declared.ParentUri.AbsoluteUri == procedure.Uri.AbsoluteUri);
                return (parameter?.SemanticId, true);

            case AttributeDirectiveNode attribute:
                return context.ScopeTree.TryGetScope(module.Module, out var members)
                    && members.DeclaredAs(attribute.Binding!).FirstOrDefault() is { } attributed
                    ? (attributed.SemanticId, true)
                    : (null, true);

            default:
                return (DeclaredSymbol(context, module, node, parent, scope)?.SemanticId, true);
        }
    }

    // what is called where a named argument is written, by the node that has the argument.
    private static ExpressionNode? CalleeOf(SyntaxNode? call) => call switch
    {
        IndexExpressionNode index => index.Callee,
        CallStatementNode statement => statement.Callee,
        _ => null,
    };

    private static ExpressionFact? FactOf(RenameContext context, ExpressionNode expression, IReadOnlyDictionary<SyntaxNodeId, ExpressionFact> facts, LexicalScope scope)
    {
        if (facts.TryGetValue(expression.Identity, out var fact))
        {
            return fact;
        }

        // an expression the pass did not evaluate - one outside of a procedure - is evaluated on its own, as deep as it is written.
        if (!LargeStackThread.IsCurrent)
        {
            return LargeStackThread.Run(() => FactOf(context, expression, facts, scope));
        }

        var evaluated = new ExpressionFactCollector();
        ExpressionStaticSemanticsEvaluator.Evaluate(new StaticEvaluationContext(context.Resolver, scope, Facts: evaluated, Environment: context.Environment), expression);
        return evaluated.TryGet(expression.Identity, out var standalone) ? standalone : null;
    }

    // the symbol a member of a module declares, from the scope tree: no body is analyzed. It is the one RenameBinding.SymbolAt finds at the member's name. A field of a Type has a parent that tells it apart, which this takes none of: it is for the members of a module.
    public static Symbol? DeclaredBy(RenameContext context, RenameModule module, MemberDeclarationNode member)
        => DeclaredSymbol(context, module, member, null, context.ScopeTree.ScopeFor(module.Module)) is { } declared
            ? SymbolOf(context, declared.SemanticId)
            : null;

    // the symbol a declaration declares: the one its scope declares by the name whose definition is where the declaration is.
    private static Symbol? DeclaredSymbol(RenameContext context, RenameModule module, SyntaxNode node, SyntaxNode? parent, LexicalScope scope)
    {
        var (name, start) = node switch
        {
            VariableDeclarationNode variable => (variable.Name, variable.NameRange?.Start),
            ConstantDeclarationNode constant => (constant.Name, constant.NameRange?.Start),
            ParameterDeclarationNode parameter => (parameter.Name, parameter.NameRange?.Start),
            MemberDeclarationNode member => (member.Name, member.NameRange?.Start),
            _ => (string.Empty, null),
        };

        if (start is not { } at || !context.ScopeTree.TryGetScope(module.Module, out var moduleScope))
        {
            return null;
        }

        switch (parent)
        {
            case MemberDeclarationNode { MemberKind: MemberKind.UserDefinedType } type:
                return moduleScope.DeclaredAs(type.Name).OfType<VBUserDefinedTypeMemberSymbol>().FirstOrDefault() is { } declaredType
                    ? FieldOf(declaredType, name)
                    : null;

            case MemberDeclarationNode { MemberKind: MemberKind.Enum } enumeration:
                var declaredEnum = moduleScope.DeclaredAs(enumeration.Name).OfType<VBEnumMemberSymbol>().FirstOrDefault();
                return moduleScope.DeclaredAs(name).OfType<VBEnumConstMemberSymbol>()
                    .FirstOrDefault(constant => declaredEnum is not null && constant.ParentUri.AbsoluteUri == declaredEnum.Uri.AbsoluteUri);
        }

        // a member is declared by its module, never by its own procedure: a parameter or a local of the member's name is not the member.
        foreach (var outer in (node is MemberDeclarationNode ? moduleScope : scope).SelfAndAncestors())
        {
            var declared = outer.DeclaredAs(name).ToList();
            if (declared.Count == 0)
            {
                continue;
            }

            return declared.OfType<WorkspaceSymbol>().FirstOrDefault(symbol => symbol.AllDefinitions.Any(definition => Contains(definition.Range, at) || Contains(definition.SelectionRange, at)))
                ?? (declared.Count == 1 ? declared[0] : null);
        }

        return null;
    }

    // a name a module writes, the node that writes it and that node's parent: the range has the brackets it is written in (MS-VBAL §3.3.5.3). The qualifier is
    // what is written before a type's name, and a name that is one, or a part of one, names a project or a module, and no value.
    private readonly record struct WrittenName(
        string Name, SourceRange Range, OccurrenceKind Kind, SyntaxNode Node, SyntaxNode? Parent, string? Qualifier, bool IsQualifier);

    // the names a module writes, each with what it is written for, in the order of its tree, and its own name last, which no node of the tree has. A label is
    // not a symbol: the operand of a jump is not one of them (LabelRename has it).
    private static IEnumerable<WrittenName> WrittenNames(RenameModule module)
    {
        var lines = LinesOf(module.Source);
        var qualifiers = new HashSet<SyntaxNode>(ReferenceEqualityComparer.Instance);
        foreach (var (node, parent) in module.Syntax.WrittenNodesWithParent())
        {
            var isQualifier = qualifiers.Remove(node);
            var isType = IsTypeName(node, parent);
            if ((isType || isQualifier) && node is MemberAccessExpressionNode { Owner: { } owner })
            {
                qualifiers.Add(owner);
            }

            if (NameWrittenBy(node, parent, lines) is var (name, range, kind))
            {
                yield return new WrittenName(name, IsBracketed(lines, range.Start) ? NameRange(range.Start, $"[{name}]") : range, isType ? OccurrenceKind.Type : kind,
                    node, parent, node is AsTypeExpressionNode clause ? WithoutBrackets(clause.QualifierName) : isType ? QualifierOf(node) : null, isQualifier);
            }
        }

        foreach (var range in OwnNamesOf(module))
        {
            yield return new WrittenName(SymbolUri.ModuleNameOf(module.Module), range, OccurrenceKind.ModuleName, module.Syntax, null, null, false);
        }
    }

    // where a module writes its own name (MS-VBAL §4.2): a block, in its header; a document's own module, between the quotes of its VB_Name
    // and, for a form, on the first Begin line of its designer (Begin VB.Form Form1) when that names it. A module its file names writes none.
    private static IEnumerable<SourceRange> OwnNamesOf(RenameModule module)
    {
        if (module.IsBlock)
        {
            return module.HeaderName is { } header ? [header] : [];
        }

        var names = new List<SourceRange>();
        if (ModuleHeader.NameRangeOf(module.Source) is { } attribute)
        {
            names.Add(attribute);
        }

        if (FormNameRangeOf(module.Source) is { } designed
            && string.Equals(TextAt(LinesOf(module.Source), designed.Start, designed.End.Character - designed.Start.Character),
                SymbolUri.ModuleNameOf(module.Module), StringComparison.OrdinalIgnoreCase))
        {
            names.Add(designed);
        }

        return names;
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

    // whether an expression names a type where it is written: after New (MS-VBAL §5.6.8), TypeOf ... Is (§5.6.7) and Implements (§5.2.4.2).
    private static bool IsTypeName(SyntaxNode node, SyntaxNode? parent)
        => parent is NewExpressionNode or ImplementsDirectiveNode || parent is TypeOfIsExpressionNode test && ReferenceEquals(test.TypeExpression, node);

    // what is written before the last name of a type's, which can be the name of a project and of its module.
    private static string? QualifierOf(SyntaxNode type) => type switch
    {
        MemberAccessExpressionNode { Owner: MemberAccessExpressionNode owner } => $"{QualifierOf(owner)}.{owner.Member.IdentifierName}",
        MemberAccessExpressionNode { Owner: SimpleNameExpressionNode owner } => owner.IdentifierName,
        MemberAccessExpressionNode => string.Empty,
        _ => null,
    };

    // MS-VBAL §3.3.5.3: an As clause keeps its qualifier as it is written, with the brackets of each of its names.
    private static string? WithoutBrackets(string? qualifier)
        => qualifier?.Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal);

    private static bool IsBracketed(IReadOnlyList<string> lines, SourcePosition start) => TextAt(lines, start, 1) == "[";

    // the name a node writes, and where it starts: none for a node that writes no name. The one string an index expression is given, and the key of a
    // dictionary access, are written by the expression, whose collection says what they name (ControlKeys).
    private static (string Name, SourceRange Range, OccurrenceKind Kind)? NameWrittenBy(SyntaxNode node, SyntaxNode? parent, IReadOnlyList<string> lines)
    {
        switch (node)
        {
            case SimpleNameExpressionNode name when parent is KeywordStatementNode { Token: Tokens.RaiseEvent } raise && ReferenceEquals(raise.Inputs[0], name):
                return (name.IdentifierName, NameRange(name.SourceLocation.Range.Start, name.IdentifierName), OccurrenceKind.RaisedEvent);

            case SimpleNameExpressionNode when parent is StatementNode jump && jump.JumpTargets().Any(target => ReferenceEquals(target, node)):
                return null;

            case SimpleNameExpressionNode name when parent is not (MemberAccessExpressionNode or DictionaryAccessExpressionNode) || IsOwner(parent, name):
                return (name.IdentifierName, NameRange(name.SourceLocation.Range.Start, name.IdentifierName), OccurrenceKind.Name);

            case MemberAccessExpressionNode access:
                return (access.Member.IdentifierName, NameRange(access.Member.SourceLocation.Range.Start, access.Member.IdentifierName), OccurrenceKind.Member);

            case DictionaryAccessExpressionNode { Member: var key }:
                return (key.IdentifierName, NameRange(key.SourceLocation.Range.Start, key.IdentifierName), OccurrenceKind.ControlKey);

            case IndexExpressionNode { Arguments: [var only] } when NameWrittenIn(LiteralOf(only), lines) is var (text, within):
                return (text, within, OccurrenceKind.ControlKey);

            // MS-VBAL §5.4.2.1: written without Call, the string is the statement's own, in parentheses or not (UserForms.Add "UserForm1").
            case CallStatementNode { Callee: MemberAccessExpressionNode member, Arguments: [var only] }
                when LoadedForms.IsAdd(member) && NameWrittenIn(LiteralOf(Ungrouped(only)), lines) is var (text, within):
                return (text, within, OccurrenceKind.ControlKey);

            // the clause's range runs from New, or a qualifier, to the name: the name is the last of what it writes.
            case AsTypeExpressionNode { TypeName: { Length: > 0 } name, SourceLocation.Range: var clause }
                when clause.Start.Line == clause.End.Line && clause.Start.Line >= 0 && clause.Start.Line < lines.Count:
                var end = Math.Min(clause.End.Character, lines[clause.Start.Line].Length);
                var start = end > 0 ? lines[clause.Start.Line].LastIndexOf(name, end - 1, StringComparison.OrdinalIgnoreCase) : -1;
                return start < clause.Start.Character ? null
                    : (name.Trim('[', ']'), NameRange(new SourcePosition(clause.Start.Line, start), name), OccurrenceKind.Type);

            case NamedArgumentNode argument when IsWrittenAt(lines, argument.SourceLocation.Range.Start, argument.Name)
                || IsWrittenAt(lines, argument.SourceLocation.Range.Start, $"[{argument.Name}]"):
                return (argument.Name, NameRange(argument.SourceLocation.Range.Start, argument.Name), OccurrenceKind.NamedArgument);

            case AttributeDirectiveNode { Binding: { } member } attribute
                when BindingRange(lines, attribute.SourceLocation.Range.Start.Line, member) is { } range:
                return (member, range, OccurrenceKind.Attribute);

            case VariableDeclarationNode { NameRange: { } range } variable:
                return (variable.Name, NameRange(range.Start, variable.Name), OccurrenceKind.Declaration);
            case ConstantDeclarationNode { NameRange: { } range } constant:
                return (constant.Name, NameRange(range.Start, constant.Name), OccurrenceKind.Declaration);
            case ParameterDeclarationNode { NameRange: { } range } parameter:
                return (parameter.Name, NameRange(range.Start, parameter.Name), OccurrenceKind.Declaration);
            case MemberDeclarationNode { NameRange: { } range } member:
                return (member.Name, NameRange(range.Start, member.Name), OccurrenceKind.Declaration);
        }

        return null;
    }

    // a simple name under a member access is its owner (`a` of `a.b`), or the member, whose name the access writes.
    private static bool IsOwner(SyntaxNode parent, SimpleNameExpressionNode name) => parent switch
    {
        MemberAccessExpressionNode access => !ReferenceEquals(access.Member, name) && access.Member.Identity != name.Identity,
        DictionaryAccessExpressionNode access => !ReferenceEquals(access.Member, name) && access.Member.Identity != name.Identity,
        _ => true,
    };

    // where `Attribute Foo.VB_Description` writes Foo, on its line.
    private static SourceRange? BindingRange(IReadOnlyList<string> lines, int line, string member)
    {
        if (line < 0 || line >= lines.Count
            || Regex.Match(lines[line], $@"^\s*Attribute\s+\[?({Regex.Escape(member)})\]?\s*\.", RegexOptions.IgnoreCase) is not { Success: true } match)
        {
            return null;
        }

        var group = match.Groups[1];
        return new SourceRange(line, group.Index, line, group.Index + group.Length);
    }

    private static bool IsWrittenAt(IReadOnlyList<string> lines, SourcePosition start, string text)
        => string.Equals(TextAt(lines, start, text.Length), text, StringComparison.OrdinalIgnoreCase);

    private static string? TextAt(IReadOnlyList<string> lines, SourcePosition start, int length)
        => start.Line >= 0 && start.Line < lines.Count && start.Character + length <= lines[start.Line].Length
            ? lines[start.Line].Substring(start.Character, length)
            : null;

    private static SourceRange NameRange(SourcePosition start, string name) => new(start, new SourcePosition(start.Line, start.Character + name.Length));

    private static LexicalScope ScopeAt(RenameContext context, RenameModule module, SourcePosition position)
        => context.ScopeTree.ScopeFor(CompletionCandidates.OriginAt(context.ScopeTree, module.Module, position, module.Document));

    private static IReadOnlyList<string> LinesOf(string source) => [.. source.Split('\n').Select(line => line.TrimEnd('\r'))];

    private static bool Contains(SourceRange range, SourcePosition position) => range.Start <= position && position <= range.End;

    // the strings written at a node that name `name` to a parameter of a library's member that is given the name of a procedure
    // (SymbolProperties.ProcedureName): an argument of a call, or the value assigned to a property whose Property Let's value parameter is one (OnAction's).
    private static IEnumerable<NameOccurrence> NamedByStrings(
        RenameContext context, RenameModule module, SyntaxNode node, IReadOnlyList<string> lines, string name)
    {
        var (callee, arguments, isAssignment) = node switch
        {
            IndexExpressionNode index => (index.Callee, index.Arguments, false),
            CallStatementNode call => (call.Callee, call.Arguments, false),
            AssignmentStatementNode { Target: MemberAccessExpressionNode target } assignment => ((ExpressionNode)target, [assignment.Value], true),
            _ => (null, default(ImmutableArray<ExpressionNode>), false),
        };

        if (callee is null || arguments.IsDefaultOrEmpty)
        {
            return [];
        }

        var named = arguments
            .Select((argument, position) => (Argument: argument, Position: position, Literal: LiteralOf(argument)))
            .Where(each => each.Literal is { StaticValue: VBStringValue text } && NamesProcedure(text.Value, name))
            .ToList();
        if (named.Count == 0)
        {
            return [];
        }

        var scope = ScopeAt(context, module, node.SourceLocation.Range.Start);
        var evaluation = new StaticEvaluationContext(context.Resolver, scope, Environment: context.Environment);
        var parameters = LargeStackThread.IsCurrent
            ? ParametersGiven(evaluation, callee, isAssignment)
            : LargeStackThread.Run(() => ParametersGiven(evaluation, callee, isAssignment));
        return named
            .Where(each => ParameterOf(each.Argument, each.Position, parameters)?.GetProperty(SymbolProperties.ProcedureName) is true)
            .Select(each => NameInString(module, each.Literal!, lines, name, scope))
            .OfType<NameOccurrence>()
            .ToList();
    }

    // the parameters what is written at a node gives its arguments to, as the static pass finds them for its own checks of the arguments: those of what a call
    // calls, without the object it is called on; for an assignment, the value parameter of the Property Let it calls.
    private static IReadOnlyList<VBParameterSymbol> ParametersGiven(StaticEvaluationContext evaluation, ExpressionNode callee, bool isAssignment)
    {
        if (isAssignment)
        {
            return StatementStaticSemanticsEvaluator.AccessorsOf(evaluation, callee)?.OfType<VBPropertyLetMemberSymbol>().FirstOrDefault()
                is { Parameters: [.., var value] } ? [value] : [];
        }

        return ObjectValueStaticSemantics.MemberOfCallee(evaluation, callee) is { } called ? ObjectValueStaticSemantics.ArgumentParametersOf(called) : [];
    }

    // where the name is written in the string, the last part of what it says, and what qualifies it there; none for a string the source writes over lines.
    private static NameOccurrence? NameInString(RenameModule module, LiteralExpressionNode literal, IReadOnlyList<string> lines, string name, LexicalScope scope)
    {
        var range = literal.SourceLocation.Range;
        if (range.Start.Line != range.End.Line || range.Start.Line >= lines.Count || range.End.Character > lines[range.Start.Line].Length)
        {
            return null;
        }

        var written = lines[range.Start.Line][range.Start.Character..range.End.Character];
        var at = written.LastIndexOf(name, StringComparison.OrdinalIgnoreCase);
        if (at <= 0)
        {
            return null;
        }

        var procedure = ((VBStringValue)literal.StaticValue).Value;
        procedure = procedure[(procedure.LastIndexOf('!') + 1)..].Trim();
        var parts = procedure.Split('.');
        var start = new SourcePosition(range.Start.Line, range.Start.Character + at);
        return new NameOccurrence(
            module.Module, NameRange(start, name), null, OccurrenceKind.String, scope, parts.Length > 1 ? parts[^2] : null, Document: module.Document);
    }

    // what a string says, and where it says it, between its quotes; none for one that writes a quote, which is in no name.
    private static (string Text, SourceRange Range)? NameWrittenIn(LiteralExpressionNode? literal, IReadOnlyList<string> lines)
        => literal is { StaticValue: VBStringValue { Value: { Length: > 0 } text }, SourceLocation.Range.Start: var start }
            && IsWrittenAt(lines, start, $"\"{text}\"")
                ? (text, NameRange(new SourcePosition(start.Line, start.Character + 1), text))
                : null;

    internal static LiteralExpressionNode? LiteralOf(ExpressionNode argument) => argument switch
    {
        LiteralExpressionNode literal => literal,
        NamedArgumentNode { Value: LiteralExpressionNode literal } => literal,
        _ => null,
    };

    // the parameter an argument is given to: the one it names, or the one at its position (MS-VBAL §5.3.1.11).
    private static VBParameterSymbol? ParameterOf(ExpressionNode argument, int position, IReadOnlyList<VBParameterSymbol> parameters)
        => argument is NamedArgumentNode named
            ? parameters.FirstOrDefault(parameter => string.Equals(parameter.Name, named.Name, StringComparison.OrdinalIgnoreCase))
            : position < parameters.Count ? parameters[position] : null;

    // whether a procedure's name, as a host is given it, is `name`: bare, qualified by its module, or by its workbook too ("'Book1.xlsm'!Module1.Foo").
    private static bool NamesProcedure(string text, string name)
    {
        var procedure = text[(text.LastIndexOf('!') + 1)..].Trim();
        return string.Equals(procedure[(procedure.LastIndexOf('.') + 1)..], name, StringComparison.OrdinalIgnoreCase);
    }

    public static Func<ExpressionNode, SemanticId?> BindingsOf(RenameContext context, RenameModule module)
    {
        var facts = FactsIn(context, module);
        return expression => facts(expression)?.Binding;
    }

    // what the static pass states of each expression of the module; none for one it cannot evaluate.
    public static Func<ExpressionNode, ExpressionFact?> FactsIn(RenameContext context, RenameModule module)
    {
        var facts = FactsOf(context, module);
        return expression => FactOf(context, expression, facts, ScopeAt(context, module, expression.SourceLocation.Range.Start));
    }
}
