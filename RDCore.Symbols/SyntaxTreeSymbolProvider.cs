using RDCore.SDK.Model;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Platform;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Semantics;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Immutable;

namespace RDCore.Symbols;

/// <summary>
/// Produces the member symbols a module declares, resolved from its parsed declaration AST. The tree
/// carries every conditional-compilation branch, so a name declared in more than one branch
/// (<c>#If VBA7 Then … #Else … #End If</c>) is collapsed into a single symbol whose
/// <see cref="WorkspaceSymbol.Definitions"/> lists each branch's declaration site. The symbol is what the
/// live branch declares when the parse says which branches are dead (<see cref="ModuleParseResult.DeadBranches"/>),
/// and what the first one written declares when it does not.
/// </summary>
/// <remarks>
/// The containing module symbol is the project symbol provider's responsibility; library reference
/// symbols are the library symbol provider's. Procedure-local <c>Dim</c>/<c>Static</c>/<c>Const</c>
/// declarations — and the dynamic-array local an unresolved <c>ReDim</c> target implicitly declares —
/// are yielded as children of their procedure symbol.
/// </remarks>
/// <param name="withImplicitDeclarations">
/// Whether a reference to an undeclared name declares it (<strong>MS-VBAL §5.6.10</strong>). Only a
/// pass whose <paramref name="resolver"/> can actually answer "does this name resolve anywhere" may
/// do that: a workspace composition's first pass runs with the intrinsics alone, where nothing
/// resolves and every reference would declare a local, so it passes <c>false</c> and exists only to
/// discover what the workspace declares.
/// </param>
/// <param name="implicitScope">
/// Where the variable such a reference declares lives: a local of the procedure, as <strong>MS-VBAL §5.6.10</strong>
/// has it, or a variable of the module, as a BASIC does.
/// </param>
public sealed class SyntaxTreeSymbolProvider(
    Uri workspaceRoot, Uri moduleUri, ModuleType moduleType, ModuleParseResult parseResult, ISymbolResolver resolver,
    bool withImplicitDeclarations = true,
    ImplicitDeclarationScope implicitScope = ImplicitDeclarationScope.Procedure) : ISymbolProvider
{
    // on a thread whose stack has room for the deepest expression a parse has (LargeStackThread): the names of an expression are found by recursion, once or
    // more for each level of it, and a module whose expression is nested too deeply to run (VBC00060) still declares what it declares.
    public IEnumerable<Symbol> ProvideSymbols()
        => LargeStackThread.Run(() => ProvideDeclaredSymbols().Select(WithUserMemId).Select(WithDescription).ToList());

    // what a member's or a module variable's own module says it is (its VB_Description or VB_VarDescription attribute, else its '@Description or
    // '@VariableDescription annotation, in its own file): what a hover, a completion list and a signature help show of it.
    private Symbol WithDescription(Symbol member)
        => member is VBTypeMemberSymbol typeMember && parseResult.GetMemberDescription(typeMember.Name) is { } description
            ? typeMember.With(SymbolProperties.DocString, description)
            : member;

    // the id a member's own module gave it (`Attribute Item.VB_UserMemId = 0`): what marks the default member of a class and its enumeration member
    // (`_NewEnum`, -4). It is stamped here, on what the provider yields, so that both of its consumers have it - the resolver that binds the workspace, and the
    // host the symbols are defined to, which reads no source of its own to find it in.
    private Symbol WithUserMemId(Symbol member)
        => member is VBTypeMemberSymbol typeMember && parseResult.SyntaxTree?.GetMemberUserMemId(typeMember.Name) is { } userMemId
            ? typeMember.With(SymbolProperties.UserMemId, userMemId)
            : member;

    private IEnumerable<Symbol> ProvideDeclaredSymbols()
    {
        // one identity (same uri) can be declared once per #If branch — such sites are alternatives of one another, and fuse into one, carrying every
        // site in Definitions and what each other declares in Alternatives. a site that is not an alternative of the others is not another branch of the same
        // declaration but a second declaration of the name, which is an error for whoever reads the symbols to find, and not one to hide in a fusion.
        // the accessors of one property, and an Enum, a Type or an Event beside a namesake of the module, have identities of their own (Symbol.UriSuffix),
        // so they never fuse here. the identity is the uri alone, not the
        // symbol's type: a header written once per branch may declare a Sub in one and a Function in the other.
        var blocks = ConditionalCompilationBlocks.Of(parseResult.PrecompilerTrivia);
        foreach (var group in EnumerateDeclaredSymbols().GroupBy(symbol => symbol.Uri.ToString()))
        {
            var sites = group.ToList();
            if (sites.Count == 1)
            {
                yield return sites[0];
                continue;
            }

            var bound = sites.OfType<WorkspaceSymbol>().OrderBy(symbol => symbol.Range).ToList();
            if (bound.Count != sites.Count)
            {
                // unbound duplicates aren't expected from the ast — pass them through untouched.
                foreach (var site in sites)
                {
                    yield return site;
                }
                continue;
            }

            foreach (var alternatives in ClusterAlternatives(bound, blocks))
            {
                yield return alternatives.Count == 1 ? alternatives[0] : Fused(alternatives);
            }
        }
    }

    // MS-VBAL §3.4: the one symbol of the sites of a declaration written once per branch, in source order: the live site's, when the parse says which it is,
    // with what each other site declares beside it. It is the first site's when no branch is known to be dead, and when every one is.
    private WorkspaceSymbol Fused(List<WorkspaceSymbol> sites)
    {
        var first = sites[0] with
        {
            Definitions = [.. sites.Select(site => new SymbolDefinition(site.Range, site.SelectionRange, DefinitionState.Unknown))],
            Alternatives = [.. sites.Skip(1)],
        };
        if (!sites.Exists(IsDead))
        {
            return first;
        }

        return first.LiveDeclaration(IsDead) is { } live
            ? live with { Alternatives = [.. sites.Where(site => site.Range != live.Range)] }
            : first with { Definitions = [.. first.Definitions.Select(site => site with { State = DefinitionState.Dead })] };
    }

    // whether a symbol, or what is written at a location, is of a dead branch of the module.
    private bool IsDead(WorkspaceSymbol symbol) => !parseResult.DeadBranches.IsEmpty && IsDead(StartOf(symbol));

    private bool IsDead(SourceLocation location) => parseResult.DeadBranchAt(location) is not null;

    // the members a type is given: the live ones first, so that a name written in two branches finds the live one's. Those of the dead branches stay, for the
    // editor to bind what the dead code names.
    private IReadOnlyList<T> LiveFirst<T>(IReadOnlyList<T> members) where T : WorkspaceSymbol
        => parseResult.DeadBranches.IsEmpty ? members : [.. members.OrderBy(IsDead)];

    // where a symbol starts, in the file it is written in: the #If blocks are keyed by file and range.
    private SourceLocation StartOf(WorkspaceSymbol symbol)
        => new(symbol.DocumentUri ?? parseResult.SyntaxTree?.SourceLocation.Uri ?? moduleUri, new SourceRange(symbol.Range.Start, symbol.Range.Start));

    // The sites of one declaration, in source order, in groups of sites that are each alternatives of every other site in the group: a site joins the first group
    // whose every site is in another branch than it, and begins a group of its own when none is - which is what a second declaration in the same branch is.
    // A site of a branch known to be dead declares nothing beside another, whichever block it is in: #If A ... #End If, then #If Not A ... #End If.
    // A name that every procedure of a module declares by mentioning it (the implicit variable of a module-scoped environment) is declared by none of
    // them in particular, and is the one variable however many sites there are.
    private List<List<WorkspaceSymbol>> ClusterAlternatives(List<WorkspaceSymbol> sites, ConditionalCompilationBlocks blocks)
    {
        var groups = new List<List<WorkspaceSymbol>>();
        foreach (var site in sites)
        {
            var group = groups.FirstOrDefault(candidate => candidate.All(other
                => (IsImplicit(other) && IsImplicit(site)) || IsDead(other) || IsDead(site) || blocks.AreAlternatives(StartOf(other), StartOf(site))));
            if (group is null)
            {
                groups.Add([site]);
            }
            else
            {
                group.Add(site);
            }
        }

        return groups;
    }

    private static bool IsImplicit(WorkspaceSymbol symbol) => symbol.GetProperty(SymbolProperties.ImplicitlyDeclared);

    private IEnumerable<Symbol> EnumerateDeclaredSymbols()
    {
        if (parseResult.SyntaxTree is not { } module)
        {
            yield break;
        }

        // a standard module's members are module-scoped; a class module's are instance-scoped, and a document module is a class module.
        var memberScope = moduleType.IsClass() ? ScopeKind.Instance : ScopeKind.Module;
        // MS-VBAL 5.2.3.1.5: a declaration that names no type is implicitly a Variant, unless a
        // Def<Type> directive covers the first letter of its name (MS-VBAL 5.2.2).
        var builder = new SymbolBuilder(workspaceRoot, moduleUri, memberScope, resolver, VBVariantType.TypeInfo, [.. module.Children.OfType<TypeDefDirectiveNode>()], parseResult);

        // MS-VBAL 5.2.1.3: Option Explicit sets the module's variable declaration mode. Without it the
        // module is in implicit mode, where a reference to an undeclared name declares it (5.6.10).
        var directives = new ModuleDirectives(Explicit: module.HasOptionExplicit());

        // module-level names are order-independent, so collect them before walking the members — a
        // ReDim in one procedure may re-dimension a field declared further down the module.
        var moduleScopeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sites = new Dictionary<string, List<SourceLocation>>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in module.Children)
        {
            var name = child switch
            {
                VariableDeclarationNode field => field.Name,
                ConstantDeclarationNode { ConstKind: ConstKind.ModuleMember } constant => constant.Name,
                _ => null,
            };

            if (name is not null)
            {
                moduleScopeNames.Add(name);
                (sites.TryGetValue(name, out var locations) ? locations : sites[name] = []).Add(child.SourceLocation);
            }
        }

        // MS-VBAL §3.4: a variable or a constant the module declares only in the branches of #If blocks is declared only where one of them is live, which the
        // host knows and this does not. A name of one is matched here; where each is dead, the name matches nothing, and what a procedure declares by it is
        // declared then (SymbolProperties.UnlessLive).
        var blocks = ConditionalCompilationBlocks.Of(parseResult.PrecompilerTrivia);
        var conditional = sites.Where(site => site.Value.TrueForAll(blocks.IsConditional))
            .ToDictionary(site => site.Key, site => site.Value.ToImmutableArray(), StringComparer.OrdinalIgnoreCase);

        // and so a procedure, by each of its headers.
        var conditionalProcedures = module.Children.SelectMany(child => child switch
            {
                MemberDeclarationNode member => member.WithEachHeader().Select(header => (header.Name, header.SourceLocation)),
                _ => [],
            })
            .GroupBy(site => site.Name, site => site.SourceLocation, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.All(blocks.IsConditional))
            .ToDictionary(group => group.Key, group => group.ToImmutableArray(), StringComparer.OrdinalIgnoreCase);

        moduleScopeNames.UnionWith(parseResult.Designer?.DeclaredControls().Select(control => control.Name) ?? []);
        foreach (var control in parseResult.Designer?.DeclaredControls() ?? [])
        {
            conditional.Remove(control.Name);
        }

        // a form's controls are members of its class that its designer declares, not its code. A name the code declares too is a compile error of the code's
        // declaration (DeclarationStaticSemanticsEvaluator.CheckDesigner); the code's declaration is the symbol of that name, so that each name has one. The
        // designer declares the form's own members alongside them: a UserForm's are the VBA form object's and the Microsoft Forms UserForm's, a VB6 form's are
        // the VB.Form's (SymbolBuilder.BuildFormMembers).
        var taken = DeclaredNamesOf(module);
        var controls = (parseResult.Designer?.DeclaredControls() ?? []).Where(control => taken.Add(control.Name)).ToList();
        var formMembers = parseResult.Designer is { } designer ? builder.BuildFormMembers(designer, taken).ToList() : [];

        // the procedures are read knowing the names of the form's own members, which the resolver of a composition's second pass does not find: it is made of
        // what the first pass declared, where no library resolves. A member RD-VBA adds to the library's class (SymbolProperties.LibraryAddition) is not one
        // of them: VB6 has no such name, and declares a variable by it (RD-VBAL §5.6.10).
        var formMemberNames = formMembers.Where(member => !member.GetProperty(SymbolProperties.LibraryAddition)).Select(member => member.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // a script's code (ProgramEntryPoint.ScriptName) is the file's own: what it declares (by a Dim or a Const anywhere in it, a ReDim, or a name it
        // uses) is the module's, as a VBScript global is, and every procedure of the module sees it. It is read first, so the procedures know those names.
        var script = module.Children.OfType<MemberDeclarationNode>().FirstOrDefault(IsScript);
        var scriptSymbols = script is null
            ? []
            : FromMember(builder, script, moduleScopeNames, conditional, blocks.IsConditional, directives, withImplicitDeclarations, implicitScope,
                formMemberNames, conditionalProcedures, ofTheModule: true)
                .ToList();
        moduleScopeNames.UnionWith(scriptSymbols.Where(symbol => symbol is VBModuleFieldVariableMemberSymbol or VBConstantMemberSymbol)
            .Select(symbol => symbol.Name));

        // a symbol is written in the file of the node that declares it, with what it holds (WorkspaceSymbol.DocumentUri).
        foreach (var child in module.Children)
        {
            var document = child.SourceLocation.Uri;
            switch (child)
            {
                case MemberDeclarationNode member when ReferenceEquals(member, script):
                    foreach (var symbol in scriptSymbols)
                    {
                        yield return symbol.InDocument(document);
                    }
                    break;

                case ExternalMemberDeclarationNode external:
                    yield return builder.BuildExternal(external).InDocument(document);
                    break;

                // a procedure whose header is written once in each branch of a #If block is declared by each of its headers, in its own branch: alternatives,
                // which fuse into one symbol below as any declaration written once per branch does.
                // The locals are the body's, which every header shares: an alternative of the same name declares the procedure, and not them again.
                case MemberDeclarationNode member:
                    foreach (var declared in member.WithEachHeader())
                    {
                        var symbols = FromMember(
                            builder, declared, moduleScopeNames, conditional, blocks.IsConditional, directives, withImplicitDeclarations, implicitScope,
                            formMemberNames, conditionalProcedures);
                        var isRepeat = !ReferenceEquals(declared, member) && string.Equals(declared.Name, member.Name, StringComparison.OrdinalIgnoreCase);
                        foreach (var symbol in isRepeat ? symbols.Take(1) : symbols)
                        {
                            yield return symbol.InDocument(document);
                        }
                    }
                    break;

                case VariableDeclarationNode field:
                    yield return builder.BuildModuleField(field).InDocument(document);
                    break;

                case ConstantDeclarationNode constant when constant.ConstKind == ConstKind.ModuleMember:
                    yield return builder.BuildConstant(constant).InDocument(document);
                    break;
            }
        }

        foreach (var control in controls)
        {
            yield return builder.BuildDesignerControl(control, parseResult.Designer!.Name).InDocument(module.SourceLocation.Uri);
        }

        foreach (var member in formMembers)
        {
            yield return member.InDocument(module.SourceLocation.Uri);
        }
    }

    private static HashSet<string> DeclaredNamesOf(ModuleNode module)
        => new(module.Children.Select(child => child switch
        {
            VariableDeclarationNode variable => variable.Name,
            ConstantDeclarationNode constant => constant.Name,
            ExternalMemberDeclarationNode external => external.Name,
            MemberDeclarationNode member => member.Name,
            _ => string.Empty,
        }).Where(name => name.Length > 0), StringComparer.OrdinalIgnoreCase);

    private static bool IsScript(MemberDeclarationNode member)
        => member.MemberKind == MemberKind.Procedure && member.Name == ProgramEntryPoint.ScriptName;

    private IEnumerable<Symbol> FromMember(
        SymbolBuilder builder, MemberDeclarationNode member, IReadOnlySet<string> moduleScopeNames,
        IReadOnlyDictionary<string, ImmutableArray<SourceLocation>> conditional, Func<SourceLocation, bool> isConditional,
        ModuleDirectives directives, bool withImplicitDeclarations, ImplicitDeclarationScope implicitScope, IReadOnlySet<string> formMemberNames,
        IReadOnlyDictionary<string, ImmutableArray<SourceLocation>> conditionalProcedures, bool ofTheModule = false)
    {
        switch (member.MemberKind)
        {
            case MemberKind.Procedure:
            case MemberKind.Function:
            case MemberKind.PropertyGet:
            case MemberKind.PropertyLet:
            case MemberKind.PropertySet:
                var procedure = member.MemberKind switch
                {
                    MemberKind.Procedure => builder.BuildProcedure(member),
                    MemberKind.Function => builder.BuildFunction(member),
                    MemberKind.PropertyGet => builder.BuildPropertyGet(member),
                    MemberKind.PropertyLet => builder.BuildPropertyLet(member),
                    MemberKind.PropertySet => builder.BuildPropertySet(member),
                    _ => throw new NotSupportedException($"{nameof(FromMember)} reached its procedure branch with a non-procedure {nameof(MemberKind)} '{member.MemberKind}'."),
                };
                yield return procedure;

                // names already visible from outside the body: this module's fields/consts, plus the
                // procedure's own parameters. a ReDim of one of these is a re-dimension, not a new local.
                var outerScopeNames = new HashSet<string>(moduleScopeNames, StringComparer.OrdinalIgnoreCase);
                foreach (var parameter in member.Children.OfType<ParameterDeclarationNode>())
                {
                    outerScopeNames.Add(parameter.Name);
                }

                // procedure-local Dim/Static/Const + ReDim-introduced symbols parent to the procedure symbol. An
                // implicit declaration does too, unless the environment has it declared at module level - then it
                // is a member of the module like any other variable of it, and arrives here with the rest.
                var conditionalOuter = conditional.Where(site => !member.Children.OfType<ParameterDeclarationNode>()
                    .Any(parameter => string.Equals(parameter.Name, site.Key, StringComparison.OrdinalIgnoreCase)))
                    .ToDictionary(site => site.Key, site => site.Value, StringComparer.OrdinalIgnoreCase);
                var locals = builder.BuildLocals(
                    member, procedure.Uri, outerScopeNames, directives, withImplicitDeclarations, implicitScope, conditionalOuter, isConditional, ofTheModule,
                    formMemberNames, conditionalProcedures);
                foreach (var local in locals)
                {
                    yield return local;
                }
                break;
            case MemberKind.Event:
                yield return builder.BuildEvent(member);
                break;
            case MemberKind.UserDefinedType:
                var userDefinedType = (VBUserDefinedTypeMemberSymbol)builder.BuildUserDefinedType(member);
                var udtFields = member.Children.OfType<MemberDeclarationNode>()
                    .Where(field => field.MemberKind == MemberKind.UserDefinedTypeField)
                    .Select(field => builder.BuildUserDefinedTypeField(field, userDefinedType.Uri))
                    .ToArray();
                // the fields ride on the type symbol (so a resolver returns a whole VBUserDefinedType)
                // and are also yielded on their own, parented to it.
                yield return userDefinedType with { Members = [.. LiveFirst([.. udtFields.Cast<VBTypeMemberSymbol>()])] };
                foreach (var udtField in udtFields)
                {
                    yield return udtField;
                }
                break;
            case MemberKind.Enum:
                var enumSymbol = (VBEnumMemberSymbol)builder.BuildEnum(member);
                var enumConsts = builder.BuildEnumMembers(member, enumSymbol.Uri).Cast<VBEnumConstMemberSymbol>().ToArray();
                // the type carries its members, as a library's and the environment host's do: the name of the Enum qualifies them (MS-VBAL §5.6.12).
                yield return enumSymbol with { ResolvedType = new VBEnumType(enumSymbol, LiveFirst(enumConsts)) };
                foreach (var enumConst in enumConsts)
                {
                    yield return enumConst;
                }
                break;
        }
    }
}
