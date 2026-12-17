using RDCore.Runtime.LanguageCore.Refactoring;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Refactoring;
using RDCore.SDK.Workspace;

namespace RDCore.LanguageServer.Services.Refactoring.GenerateFromUse;

/// <summary>
/// The kind of module written from the uses of a name nothing declares.
/// </summary>
internal enum GeneratedModuleKind
{
    /// <summary>
    /// A standard module: its members are qualified by its name, and global.
    /// </summary>
    StandardModule,

    /// <summary>
    /// A class module with a default instance (<c>VB_PredeclaredId = True</c>): its name is a type, and its default instance's value.
    /// </summary>
    PredeclaredClass,

    /// <summary>
    /// A class module without a default instance: its name is a type.
    /// </summary>
    ClassModule,
}

/// <summary>
/// A module written from the uses of a name nothing declares: its name, its kind, its text, or why it is not written.
/// </summary>
/// <param name="Name">The module's name, as the use the action is asked on writes it.</param>
/// <param name="Kind">The kind of module.</param>
/// <param name="Text">The module's text, as its file holds it; empty when it is refused.</param>
/// <param name="Refusal">Why it is not written; <see langword="null"/> when it is.</param>
internal sealed record class GenerateModulePlan(string Name, GeneratedModuleKind Kind, string Text, GenerateFromUseRefusal? Refusal);

// a name nothing declares that the code uses as a module: its members qualified by it (`Foo.Bar`), as a value (`Process Foo`), or as a type (`New Foo`,
// `As Foo`, `TypeOf x Is Foo`). Its uses in every module of the project say the kinds of module that serve them all (RD-VBAL §2.4.4.6): a qualifier alone, a
// standard module or a class with a default instance; a type alone, a class; a value, or a qualifier and a type, a class with a default instance. Each member
// is written from every use of it, the way a member of a class the code has is (MemberShape): an assigned one as a pair of properties over the module's
// instance state (InstanceState), any other as a stub.
internal static partial class GenerateFromUsePlanner
{
    /// <summary>
    /// The modules that may be written from the uses of the name at a range, one of each kind that serves them all; none where the name is not used as a
    /// module, or something declares it.
    /// </summary>
    /// <param name="context">The workspace, bound.</param>
    /// <param name="source">The module the use is written in.</param>
    /// <param name="range">The range, in the text of the module.</param>
    /// <param name="parseOf">The parse of a module of the workspace.</param>
    /// <param name="referencing">The projects of the workspace that reference the module's, bound: their uses of the name are its uses too.</param>
    /// <param name="project">
    /// The name of the module's project, which a type of the module may be written with (<c>As ProjA.Foo</c>); none when it has none.
    /// </param>
    /// <param name="integerReported">Whether <c>RDC00201</c> reports a declaration <c>As Integer</c>.</param>
    /// <param name="todo">The comment written in a generated body, in the language of the user interface.</param>
    public static IReadOnlyList<GenerateModulePlan> Modules(RenameContext context, RenameModule source, SourceRange range,
        Func<RenameModule, ModuleParseResult?> parseOf, IReadOnlyList<RenameContext> referencing, string? project, bool integerReported, string todo)
    {
        if ((ClassAccessedAt(context, source, range.Start) ?? NameUsedAt(source, range.Start)) is not { } name || IsDeclared(context, source, name)
            || ModuleUsesOf(context, source, name, referencing, project, parseOf, integerReported, todo) is not { } uses)
        {
            return [];
        }

        GeneratedModuleKind[] kinds = uses switch
        {
            { Value: true } or { Qualifier: true, Type: true } => [GeneratedModuleKind.PredeclaredClass],
            { Type: true } => [GeneratedModuleKind.ClassModule],
            { Qualifier: true } => [GeneratedModuleKind.StandardModule, GeneratedModuleKind.PredeclaredClass],
            _ => [],
        };

        // a class another project uses is exposed to it, and is not creatable: a VBA project has no class another project can create (observed in Excel).
        var refusal = name.Length > SymbolRename.MaxModuleName ? new GenerateFromUseRefusal(GenerateFromUseRefusalKind.NameTooLong)
            : uses.Implements is { } implemented ? new GenerateFromUseRefusal(GenerateFromUseRefusalKind.Implemented, Where: implemented)
            : uses.CreatedElsewhere is { } elsewhere ? new GenerateFromUseRefusal(GenerateFromUseRefusalKind.NotCreatable, Where: elsewhere)
            : null;
        var instancing = uses.Exposed ? ClassInstancing.PublicNotCreatable : ClassInstancing.Private;
        var newLine = TextLines.Of(source.Source).NewLine;
        return [.. kinds.Select(kind => refusal is null && Planner.ModuleText(name, kind, instancing, uses.Members, uses.Bangs, newLine) is var (text, refused)
            ? new GenerateModulePlan(name, kind, refused is null ? text : string.Empty, refused)
            : new GenerateModulePlan(name, kind, string.Empty, refusal))];
    }

    // what the code does with a name in the modules of its project: its members qualified by it, its value, its type, and the members of it, each with the
    // uses of each procedure; Implements, where a class implements it.
    private sealed class ModuleUses
    {
        public bool Qualifier { get; set; }

        public bool Value { get; set; }

        public bool Type { get; set; }

        public (Uri Module, SourcePosition At)? Implements { get; set; }

        public List<(string Name, MemberUse Use)> Members { get; } = [];

        public List<BangUse> Bangs { get; } = [];

        // a project that references the module's uses it: a class is exposed to it.
        public bool Exposed { get; set; }

        // where a project that references the module's makes an object of it with New.
        public (Uri Module, SourcePosition At)? CreatedElsewhere { get; set; }
    }

    // the name the use at a position writes: a name in an expression, the type of an As clause, or the interface of an Implements directive.
    private static string? NameUsedAt(RenameModule source, SourcePosition position)
    {
        var nodes = source.Syntax.Descendants().Where(node => Contains(node.SourceLocation.Range, position)).ToList();
        var raised = StatementStaticSemanticsEvaluator.RaisedNamesIn(nodes);
        return nodes.OfType<SimpleNameExpressionNode>().Where(name => !raised.Contains(name))
                .OrderByDescending(node => node.SourceLocation.Range.Start).FirstOrDefault()?.IdentifierName
            ?? nodes.OfType<AsTypeExpressionNode>().FirstOrDefault(node => node.QualifierName is null)?.TypeName;
    }

    // the type nothing declares that the innermost member access at a position is accessed on a variable of: Thing, at `c.Run` where `Dim c As Thing`
    // declares c. Its class is written from the uses of Thing, as it is at the As clause.
    private static string? ClassAccessedAt(RenameContext context, RenameModule source, SourcePosition position)
        => source.Syntax.Descendants().OfType<MemberAccessExpressionNode>()
            .Where(access => access.Owner is SimpleNameExpressionNode && Contains(access.SourceLocation.Range, position))
            .OrderByDescending(access => access.SourceLocation.Range.Start)
            .FirstOrDefault()?.Owner is SimpleNameExpressionNode variable
            ? DeclaredAs(context, source, variable)
            : null;

    // whether the project has a module of the name, or the name is a type its module sees.
    private static bool IsDeclared(RenameContext context, RenameModule source, string name)
        => context.Modules.Any(module => Is(SymbolUri.ModuleNameOf(module.Module), name)) || TypeIn(context, source.Module, name) is not null;

    // the type a name is where a module writes it: a class, an Enum or a Type its project declares or a library has; null where it is none.
    private static Symbol? TypeIn(RenameContext context, Uri module, string name)
        => NameOccurrences.SymbolOf(context, new SemanticId(module)) is { } symbol
            && VBProjectSymbol.ResolveQualifiedType(context.Resolver, null, name, symbol.Uri, ProjectVisibility.Instance, symbol.WorkspaceRoot) is
                { IsResolved: true } resolved
            ? resolved.Symbol
            : null;

    // the uses of a name in the modules of the project, the asking module's first, then in those of the projects that reference it; null where the code
    // assigns it or calls it, which makes it no module. A type written with the project's name (As ProjA.Foo) is the module's too.
    private static ModuleUses? ModuleUsesOf(RenameContext asking, RenameModule source, string name, IReadOnlyList<RenameContext> referencing,
        string? project, Func<RenameModule, ModuleParseResult?> parseOf, bool integerReported, string todo)
    {
        bool IsTheType(string? written) => Is(written, name) || project is not null && Is(written, $"{project}.{name}");
        var uses = new ModuleUses();
        var modules = asking.Modules.OrderBy(module => module.Key == source.Key ? 0 : 1).ThenBy(module => module.Module.AbsoluteUri, StringComparer.Ordinal)
            .Select(module => (Context: asking, Module: module))
            .Concat(referencing.SelectMany(context => context.Modules.OrderBy(module => module.Module.AbsoluteUri, StringComparer.Ordinal)
                .Select(module => (Context: context, Module: module))));
        foreach (var (context, module) in modules)
        {
            if (parseOf(module) is not { } parse || !Writes(module.Syntax, name))
            {
                continue;
            }

            // a type position is a use where the name is not a type the module sees: a module's own Enum or Type of the name is what it writes there.
            var nodes = module.Syntax.Descendants().ToList();
            var typed = TypeIn(context, module.Module, name) is null;
            var positions = typed ? nodes.Where(node => node switch
            {
                AsTypeExpressionNode asType => IsTheType(asType.QualifierName is { } qualifier ? $"{qualifier}.{asType.TypeName}" : asType.TypeName),
                NewExpressionNode { TypeExpression: var type } => IsTheType(TypeWritten(type)),
                TypeOfIsExpressionNode { TypeExpression: var type } => IsTheType(TypeWritten(type)),
                _ => false,
            }).ToList() : [];
            uses.Type |= positions.Count > 0;
            if (typed && nodes.OfType<ImplementsDirectiveNode>().FirstOrDefault(node => IsTheType(TypeWritten(node.NameExpression))) is { } directive)
            {
                uses.Type = true;
                uses.Implements ??= (module.Module, directive.SourceLocation.Range.Start);
            }

            // a project that references the module's sees a class only where it is exposed, and makes an object of it with New only where it is
            // creatable (MS-VBAL §5.2.4.1.1).
            var elsewhere = !ReferenceEquals(context, asking);
            var (members, bangs, found) = (uses.Members.Count, uses.Bangs.Count, positions.Count > 0);
            if (elsewhere && positions.FirstOrDefault(node => node is NewExpressionNode or AsTypeExpressionNode { AsAutoObject: true }) is { } created)
            {
                uses.CreatedElsewhere ??= (module.Module, created.SourceLocation.Range.Start);
            }

            foreach (var procedure in module.Syntax.Children.OfType<MemberDeclarationNode>().Where(member => member is not ExternalMemberDeclarationNode))
            {
                if (procedure.Descendants().OfType<SimpleNameExpressionNode>().FirstOrDefault() is not { } first)
                {
                    continue;
                }

                var scope = NameOccurrences.ScopeOf(context, module, first.SourceLocation.Range.Start);
                var (model, _) = NameCandidates.Analyze(context, module, procedure, scope);
                var planner = new Planner(context, module, parse, procedure, scope, parseOf, integerReported, todo);
                var symbol = model.DeferredSymbols.FirstOrDefault(fact => Is(fact.Name, name));
                if (symbol is not null)
                {
                    if (symbol.Uses.Any(use => use.Kind is DeferredUseKind.Let or DeferredUseKind.Set or DeferredUseKind.Call))
                    {
                        return null;
                    }

                    uses.Qualifier |= symbol.Uses.Any(use => use.Kind is DeferredUseKind.MemberAccess);
                    uses.Value |= symbol.Uses.Any(use => use.Kind is DeferredUseKind.Read);
                    found |= symbol.Uses.Any(use => use.Kind is DeferredUseKind.MemberAccess or DeferredUseKind.Read);
                }

                foreach (var member in model.DeferredMembers)
                {
                    // a member of the name itself, or of the implicit local it is without Option Explicit; of a variable declared as it; or of an Object or
                    // a Variant every Set of which is a New object of it.
                    var qualified = Is(member.Receiver, name)
                        && (member.ReceiverVariable is null || member.ReceiverVariable.AbsoluteUri == symbol?.Variable?.AbsoluteUri);
                    if (qualified
                        || typed && (IsTheType(member.ReceiverType) || member.ReceiverVariable is not null && IsCreated(procedure, member.Receiver, IsTheType)))
                    {
                        uses.Qualifier |= qualified;
                        uses.Members.Add((member.Member, new MemberUse(planner, member)));
                    }
                }

                // a bang access of the name itself, or of a variable declared as it or every Set of which is a New object of it, calls its default member.
                foreach (var bang in procedure.Descendants().OfType<DictionaryAccessExpressionNode>())
                {
                    if (bang.Owner is SimpleNameExpressionNode owner
                        && (Is(owner.IdentifierName, name) ? symbol is not null
                            : typed && (IsTheType(DeclaredAs(context, module, owner)) || IsCreated(procedure, owner.IdentifierName, IsTheType))))
                    {
                        uses.Bangs.Add(new BangUse(planner, bang));
                    }
                }
            }

            uses.Exposed |= elsewhere && (found || uses.Members.Count > members || uses.Bangs.Count > bangs);
        }

        return uses.Qualifier || uses.Value || uses.Type ? uses : null;
    }

    /// <summary>
    /// Whether a module writes a name: as a name in an expression, or the type of an As clause.
    /// </summary>
    /// <param name="module">The module's syntax.</param>
    /// <param name="name">The name.</param>
    public static bool Writes(SyntaxNode module, string name) => module.Descendants().Any(node => Names(node, name));

    // a name, or the member of a qualified type (ProjA.Foo), or the type of an As clause.
    private static bool Names(SyntaxNode node, string name) => node switch
    {
        SimpleNameExpressionNode simple => Is(simple.IdentifierName, name),
        MemberAccessExpressionNode { Owner: SimpleNameExpressionNode, Member: var member } => Is(member.IdentifierName, name),
        AsTypeExpressionNode asType => Is(asType.TypeName, name),
        _ => false,
    };

    // the type an expression writes: a name, or a name qualified with another (ProjA.Foo); null for any other expression.
    private static string? TypeWritten(SyntaxNode? type) => type switch
    {
        SimpleNameExpressionNode simple => simple.IdentifierName,
        MemberAccessExpressionNode { Owner: SimpleNameExpressionNode qualifier, Member: var member } => $"{qualifier.IdentifierName}.{member.IdentifierName}",
        _ => null,
    };

    // whether a variable of a procedure is Set, and every Set of it is a New object of a type that is the module's.
    private static bool IsCreated(MemberDeclarationNode procedure, string variable, Func<string?, bool> isTheType)
    {
        var sets = procedure.Descendants().OfType<AssignmentStatementNode>()
            .Where(assignment => assignment.Kind is AssignmentKind.Set
                && assignment.Target is SimpleNameExpressionNode target && Is(target.IdentifierName, variable))
            .ToList();
        return sets.Count > 0 && sets.All(assignment => assignment.Value is NewExpressionNode { TypeExpression: var type } && isTheType(TypeWritten(type)));
    }

    // the type a variable is declared As that nothing declares, as its As clause writes it; null for a variable of another type.
    private static string? DeclaredAs(RenameContext context, RenameModule module, SimpleNameExpressionNode variable)
        => RenameBinding.SymbolAt(context, module.Module, variable.SourceLocation.Range.Start, module.Document)?.Symbol is
            ITypedSymbol { ResolvedType: VBUnresolvedType { DeclaredName: var declared } }
            ? declared
            : null;

    private static bool Is(string? one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    private sealed partial class Planner
    {
        // the text of a module of a kind, as the VBE exports one: its header, Option Explicit, the record of its stored properties and its variable, then its
        // members in the order of their first use, and its default member last where a bang access calls it; or why a member of it is not written.
        public static (string Text, GenerateFromUseRefusal? Refusal) ModuleText(string name, GeneratedModuleKind kind, ClassInstancing instancing,
            IReadOnlyList<(string Name, MemberUse Use)> members, IReadOnlyList<BangUse> bangs, string newLine)
        {
            var stored = new List<string>();
            var written = new List<string>();
            foreach (var group in members.GroupBy(member => member.Name, StringComparer.OrdinalIgnoreCase))
            {
                // the default member, written out: it is written from the bang accesses too, last.
                if (bangs.Count > 0 && Is(group.Key, DefaultMemberName))
                {
                    continue;
                }

                var uses = group.Select(member => member.Use).ToList();
                var memberName = uses[0].Fact.Member;
                if (ShapeOf(memberName, uses) is not { } shape)
                {
                    var at = uses[0].Fact.Uses[0].Location;
                    return (string.Empty, new(GenerateFromUseRefusalKind.MemberNotWritten, Member: memberName, Where: (at.Uri, at.Range.Start)));
                }

                if (shape.Refusal is { } refused)
                {
                    return (string.Empty, refused with { Member = memberName, Keyword = shape.Keyword });
                }

                if (shape.Keyword == "Property")
                {
                    stored.Add($"{memberName} As {shape.Type}");
                    var properties = InstanceState.Properties(memberName, shape.Declared!, shape.Type!, $"{InstanceState.Variable}.{memberName}",
                        readOnly: false, (AccessModifier.Public, AccessModifier.Public), newLine);
                    written.Add(properties[..^newLine.Length]);
                }
                else
                {
                    written.Add(uses[0].Planner.Stub("Public", shape.Keyword, memberName, shape.Parameters, shape.Type));
                }
            }

            if (bangs.Count > 0)
            {
                var items = members.Where(member => Is(member.Name, DefaultMemberName)).Select(member => member.Use).ToList();
                var (item, refused) = DefaultMember(bangs, items, newLine);
                if (refused is not null)
                {
                    return (string.Empty, refused);
                }

                written.Add(item!);
            }

            var header = kind is GeneratedModuleKind.StandardModule
                ? ModuleHeader.NameAttribute(name, newLine)
                : ModuleHeader.OfClassModule(name, instancing, predeclaredId: kind is GeneratedModuleKind.PredeclaredClass, newLine);
            IEnumerable<string> blocks = stored.Count == 0
                ? written
                : [InstanceState.Declarations(InstanceState.HolderTypeOf(name), stored, newLine), .. written];
            return (header + "Option Explicit" + newLine + string.Concat(blocks.Select(block => newLine + block + newLine)), null);
        }
    }
}
