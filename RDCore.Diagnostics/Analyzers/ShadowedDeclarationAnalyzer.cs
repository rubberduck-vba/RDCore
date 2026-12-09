using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Flags;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00208</c>: a declaration named like something else, which the code where the declaration is in scope does not see by that name
/// (<strong>MS-VBAL §5.6.10</strong>): a local or a parameter named like a member of its module, a <c>Public</c> member of another module, a member of a
/// library or a module; a declaration of the module named like a <c>Public</c> member of another module, a member of a library, or a member of the host's
/// class in a document module.
/// </summary>
/// <remarks>
/// A simple name is first matched in its procedure, then in its module, then in the project and the libraries it references: <c>Dim Left As Long</c> makes
/// <c>Left(s, 1)</c> an index of the variable in that procedure, and a module's <c>Public Function Replace</c> is what <c>Replace</c> calls in place of
/// <c>VBA.Strings.Replace</c>. What the name would mean without the declaration is a fact the host vouches for
/// (<see cref="SDK.Semantics.DeclarationFact.Hides"/>): only the host resolves names across modules and libraries.
/// </remarks>
internal sealed class ShadowedDeclarationAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.ShadowedDeclaration.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        var names = new Lazy<HashSet<SyntaxNodeId>>(() => SimpleNamesOf(context.ParseResult.SyntaxTree));
        return (context.Semantics?.Declarations ?? [])
            .Where(declaration => declaration.Hides is not null
                && (declaration.Hides.Kind is not DescribedSymbolKind.Class
                    || IsVisibleToTheProject(context, declaration) || IsNamedAsAValue(context.Semantics!, declaration, names.Value)))
            .Select(declaration => new AnalyzerFinding(
                RDCoreDiagnosticId.ShadowedDeclaration.ToCode(), declaration.Location.Range, DiagnosticSeverity.Information,
                AnalyzerMessages.Format(
                    IsLocal(context, declaration) ? RDCoreDiagnosticsResources.ShadowedDeclaration_Message : RDCoreDiagnosticsResources.ShadowedDeclaration_ModuleMessage,
                    declaration.Name, KindOf(declaration.Kind), declaration.Hides!.QualifiedName, KindOf(declaration.Hides.Kind))));
    }

    // a class's name is its default instance's, which is hidden only where the name is used as a value, so that it could mean either: a simple name the
    // host binds to the declaration, other than the assignment of the result of the function or property of that name.
    private static bool IsNamedAsAValue(ModuleSemanticsDto semantics, DeclarationFactDto declaration, HashSet<SyntaxNodeId> simpleNames)
        => semantics.Procedures
            .SelectMany(procedure => procedure.Expressions.Select(fact => (Procedure: (Uri?)procedure.Procedure, Fact: fact)))
            .Concat((semantics.Expressions ?? []).Select(fact => (Procedure: (Uri?)null, Fact: fact)))
            .Any(use => use.Fact.Binding is { } binding && IsSameDeclaration(binding, declaration.Symbol)
                && simpleNames.Contains(use.Fact.Node) && !IsResultAssignment(use.Procedure, use.Fact));

    // a Public or Global variable, constant or procedure of a standard module is seen from every module of the project, without a qualifier: the uses of
    // its name are in the code of the other modules, which this module's facts do not hold. The members of a class module (a form's and a document's too)
    // are reached as obj.Name from the outside, and a Private member, a parameter and a local are seen from this module only.
    private static bool IsVisibleToTheProject(ModuleAnalysisContext context, DeclarationFactDto declaration)
        => context.Semantics is { Class: null }
            && declaration.Kind is DeclarationKind.Variable or DeclarationKind.Constant or DeclarationKind.Procedure or DeclarationKind.Property
            && !IsLocal(context, declaration)
            && (declaration.Access is AccessModifier.Public or AccessModifier.Global
                || declaration.Access is AccessModifier.Implicit && declaration.Kind is DeclarationKind.Procedure or DeclarationKind.Property);

    // MS-VBAL §5.6.2.1: in a Function or a Property Get, its own simple name is its result variable. Assigned (`X = ...`, `Set X = ...`), it is the result of
    // the procedure; read, or written as a statement, it is a use of the name.
    private static bool IsResultAssignment(Uri? procedure, ExpressionFactDto fact)
        => procedure is not null && IsSameDeclaration(procedure, fact.Binding!) && fact.Flags.HasFlag(ValueExpressionSemanticFlags.AssignmentTarget);

    // the accessors of a property are one declaration, each with an address of its own.
    private static bool IsSameDeclaration(Uri one, Uri other)
        => SymbolUri.SameRoot(one, other)
            && string.Equals(SymbolUri.QualifiedNameOf(one), SymbolUri.QualifiedNameOf(other), StringComparison.OrdinalIgnoreCase);

    // what the syntax tree writes as a simple name, other than the name of a member (`Name` of `owner.Name` and of `.Name` in a With block).
    private static HashSet<SyntaxNodeId> SimpleNamesOf(ModuleNode? module)
    {
        var descendants = module?.Descendants().ToList() ?? [];
        var members = descendants.OfType<MemberAccessExpressionNode>().Select(access => access.Member.Identity).ToHashSet();
        return [.. descendants.OfType<SimpleNameExpressionNode>().Select(name => name.Identity).Where(identity => !members.Contains(identity))];
    }

    // what a declaration is, in the reader's language, its article included: the two are often named alike (a property PlayerFactory hides the class
    // PlayerFactory), and their kinds are what tells them apart. A kind of declaration has the name of the kind of symbol it is.
    private static string KindOf(DeclarationKind kind) => KindOf(kind.ToString());

    private static string KindOf(DescribedSymbolKind kind) => KindOf(kind.ToString());

    private static string KindOf(string kind)
        => RDCoreDiagnosticsResources.ResourceManager.GetString($"ShadowedDeclaration_Kind_{kind}", RDCoreDiagnosticsResources.Culture) ?? kind;

    // a parameter, or a variable or a constant that a procedure declares.
    private static bool IsLocal(ModuleAnalysisContext context, DeclarationFactDto declaration)
        => declaration.Kind is DeclarationKind.Parameter
            || declaration.Kind is DeclarationKind.Variable or DeclarationKind.Constant
                && context.ParseResult.SyntaxTree is { } module
                && UnusedDeclarations.ProcedureAt(module, declaration.Location.Range.Start) is not null;
}
