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
    /// <param name="integerReported">Whether <c>RDC00201</c> reports a declaration <c>As Integer</c>.</param>
    /// <param name="todo">The comment written in a generated body, in the language of the user interface.</param>
    public static IReadOnlyList<GenerateModulePlan> Modules(
        RenameContext context, RenameModule source, SourceRange range, Func<RenameModule, ModuleParseResult?> parseOf, bool integerReported, string todo)
    {
        if (NameUsedAt(source, range.Start) is not { } name || IsDeclared(context, source, name)
            || ModuleUsesOf(context, source, name, parseOf, integerReported, todo) is not { } uses)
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

        var refusal = name.Length > SymbolRename.MaxModuleName ? new GenerateFromUseRefusal(GenerateFromUseRefusalKind.NameTooLong)
            : uses.Implements is { } implemented ? new GenerateFromUseRefusal(GenerateFromUseRefusalKind.Implemented, Where: implemented)
            : null;
        var newLine = TextLines.Of(source.Source).NewLine;
        return [.. kinds.Select(kind => refusal is null && Planner.ModuleText(name, kind, uses.Members, uses.Bangs, newLine) is var (text, refused)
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
    }

    // the name the use at a position writes: a name in an expression, the type of an As clause, or the interface of an Implements directive.
    private static string? NameUsedAt(RenameModule source, SourcePosition position)
    {
        var nodes = source.Syntax.Descendants().Where(node => Contains(node.SourceLocation.Range, position)).ToList();
        return nodes.OfType<SimpleNameExpressionNode>().OrderByDescending(node => node.SourceLocation.Range.Start).FirstOrDefault()?.IdentifierName
            ?? nodes.OfType<AsTypeExpressionNode>().FirstOrDefault(node => node.QualifierName is null)?.TypeName;
    }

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

    // the uses of a name in the modules of the project, the asking module's first; null where the code assigns it or calls it, which makes it no module.
    private static ModuleUses? ModuleUsesOf(
        RenameContext context, RenameModule source, string name, Func<RenameModule, ModuleParseResult?> parseOf, bool integerReported, string todo)
    {
        var uses = new ModuleUses();
        var modules = context.Modules.OrderBy(module => module.Key == source.Key ? 0 : 1).ThenBy(module => module.Module.AbsoluteUri, StringComparer.Ordinal);
        foreach (var module in modules)
        {
            if (parseOf(module) is not { } parse || !Writes(module.Syntax, name))
            {
                continue;
            }

            // a type position is a use where the name is not a type the module sees: a module's own Enum or Type of the name is what it writes there.
            var nodes = module.Syntax.Descendants().ToList();
            var typed = TypeIn(context, module.Module, name) is null;
            uses.Type |= typed && nodes.Any(node => node switch
            {
                AsTypeExpressionNode { QualifierName: null } asType => Is(asType.TypeName, name),
                NewExpressionNode { TypeExpression: SimpleNameExpressionNode type } => Is(type.IdentifierName, name),
                TypeOfIsExpressionNode { TypeExpression: SimpleNameExpressionNode type } => Is(type.IdentifierName, name),
                _ => false,
            });
            if (typed && nodes.OfType<ImplementsDirectiveNode>().FirstOrDefault(node => node.NameExpression is SimpleNameExpressionNode implemented
                && Is(implemented.IdentifierName, name)) is { } directive)
            {
                uses.Type = true;
                uses.Implements ??= (module.Module, directive.SourceLocation.Range.Start);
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
                }

                foreach (var member in model.DeferredMembers)
                {
                    // a member of the name itself, or of the implicit local it is without Option Explicit; of a variable declared as it; or of an Object or
                    // a Variant every Set of which is a New object of it.
                    var qualified = Is(member.Receiver, name)
                        && (member.ReceiverVariable is null || member.ReceiverVariable.AbsoluteUri == symbol?.Variable?.AbsoluteUri);
                    if (qualified
                        || typed && (Is(member.ReceiverType, name) || member.ReceiverVariable is not null && IsCreated(procedure, member.Receiver, name)))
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
                            : typed && (IsDeclaredAs(context, module, owner, name) || IsCreated(procedure, owner.IdentifierName, name))))
                    {
                        uses.Bangs.Add(new BangUse(planner, bang));
                    }
                }
            }
        }

        return uses.Qualifier || uses.Value || uses.Type ? uses : null;
    }

    /// <summary>
    /// Whether a module writes a name: as a name in an expression, or the type of an As clause.
    /// </summary>
    /// <param name="module">The module's syntax.</param>
    /// <param name="name">The name.</param>
    public static bool Writes(SyntaxNode module, string name) => module.Descendants().Any(node => Names(node, name));

    private static bool Names(SyntaxNode node, string name) => node switch
    {
        SimpleNameExpressionNode simple => Is(simple.IdentifierName, name),
        AsTypeExpressionNode asType => Is(asType.TypeName, name),
        _ => false,
    };

    // whether a variable of a procedure is Set, and every Set of it is a New object of the class of a name.
    private static bool IsCreated(MemberDeclarationNode procedure, string variable, string name)
    {
        var sets = procedure.Descendants().OfType<AssignmentStatementNode>()
            .Where(assignment => assignment.Kind is AssignmentKind.Set
                && assignment.Target is SimpleNameExpressionNode target && Is(target.IdentifierName, variable))
            .ToList();
        return sets.Count > 0 && sets.All(assignment
            => assignment.Value is NewExpressionNode { TypeExpression: SimpleNameExpressionNode type } && Is(type.IdentifierName, name));
    }

    // whether a name is of a variable declared As a type of the name that nothing declares.
    private static bool IsDeclaredAs(RenameContext context, RenameModule module, SimpleNameExpressionNode variable, string name)
        => RenameBinding.SymbolAt(context, module.Module, variable.SourceLocation.Range.Start, module.Document)?.Symbol is
            ITypedSymbol { ResolvedType: VBUnresolvedType { DeclaredName: var declared } } && Is(declared, name);

    private static bool Is(string? one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    private sealed partial class Planner
    {
        // the text of a module of a kind, as the VBE exports one: its header, Option Explicit, the record of its stored properties and its variable, then its
        // members in the order of their first use, and its default member last where a bang access calls it; or why a member of it is not written.
        public static (string Text, GenerateFromUseRefusal? Refusal) ModuleText(
            string name, GeneratedModuleKind kind, IReadOnlyList<(string Name, MemberUse Use)> members, IReadOnlyList<BangUse> bangs, string newLine)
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
                : ModuleHeader.OfClassModule(name, ClassInstancing.Private, predeclaredId: kind is GeneratedModuleKind.PredeclaredClass, newLine);
            IEnumerable<string> blocks = stored.Count == 0
                ? written
                : [InstanceState.Declarations(InstanceState.HolderTypeOf(name), stored, newLine), .. written];
            return (header + "Option Explicit" + newLine + string.Concat(blocks.Select(block => newLine + block + newLine)), null);
        }
    }
}
