using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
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
        => (context.Semantics?.Declarations ?? [])
            .Where(declaration => declaration.Hides is not null
                && (declaration.Hides.Kind is not DescribedSymbolKind.Class || IsNamedAsAValue(context.Semantics!, declaration)))
            .Select(declaration => new AnalyzerFinding(
                RDCoreDiagnosticId.ShadowedDeclaration.ToCode(), declaration.Location.Range, DiagnosticSeverity.Information,
                AnalyzerMessages.Format(
                    IsLocal(context, declaration) ? RDCoreDiagnosticsResources.ShadowedDeclaration_Message : RDCoreDiagnosticsResources.ShadowedDeclaration_ModuleMessage,
                    declaration.Name, KindOf(declaration.Kind), declaration.Hides!.QualifiedName, KindOf(declaration.Hides.Kind))));

    // a class's name is its default instance's, which is hidden only where the name is used as a value, so that it could mean either: a simple name the
    // host binds to the declaration, other than the result of the function or property of that name that the procedure assigns. A member access names a
    // member and a type position names a type, and neither is bound to a declaration as a value.
    private static bool IsNamedAsAValue(ModuleSemanticsDto semantics, DeclarationFactDto declaration)
        => semantics.Procedures
            .SelectMany(procedure => procedure.Expressions.Select(fact => (Procedure: (Uri?)procedure.Procedure, Fact: fact, All: procedure.Expressions)))
            .Concat((semantics.Expressions ?? []).Select(fact => (Procedure: (Uri?)null, Fact: fact, All: semantics.Expressions!.Value)))
            .Any(use => use.Fact.Binding is { } binding && IsSameDeclaration(binding, declaration.Symbol)
                && !IsQualified(use.Fact, use.All) && !IsResultOf(use.Procedure, use.Fact));

    // MS-VBAL §5.6.2.1: in a Function or a Property Get, its own simple name is its result variable: read or assigned, it is not the name of anything else.
    private static bool IsResultOf(Uri? procedure, ExpressionFactDto fact)
        => procedure is not null && IsSameDeclaration(procedure, fact.Binding!)
            && fact.Classification is ExpressionClassification.Function or ExpressionClassification.Property
            && !fact.Flags.HasFlag(ValueExpressionSemanticFlags.ResultDiscarded);

    // the accessors of a property are one declaration, each with an address of its own.
    private static bool IsSameDeclaration(Uri one, Uri other)
        => string.Equals(WithoutAccessor(one), WithoutAccessor(other), StringComparison.OrdinalIgnoreCase);

    private static string WithoutAccessor(Uri address)
    {
        var text = Uri.UnescapeDataString(address.AbsoluteUri);
        return text.EndsWith("]Let", StringComparison.OrdinalIgnoreCase) || text.EndsWith("]Set", StringComparison.OrdinalIgnoreCase) ? text[..^4] : text;
    }

    // the name of a member access, or what is qualified: the expression holds another that starts where it does and ends before it (the owner, `Me` of
    // `Me.Name`), which a simple name never holds; or it is relative to a With block (`.Name`).
    private static bool IsQualified(ExpressionFactDto fact, IEnumerable<ExpressionFactDto> all)
        => fact.Flags.HasFlag(ValueExpressionSemanticFlags.WithBlockRelative)
            || all.Any(other => other.Location.Uri == fact.Location.Uri && other.Location.Range.Start == fact.Location.Range.Start
                && other.Location.Range.End < fact.Location.Range.End);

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
