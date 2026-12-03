using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Source;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00106</c>: a variable or a parameter that is declared without a type, and is a <c>Variant</c> (<strong>MS-VBAL §5.2.3.1.5</strong>).
/// </summary>
/// <remarks>
/// <para>
/// A name that a <c>Def&lt;Type&gt;</c> directive covers is given that type and not a <c>Variant</c>, which <see cref="TypeDefDirectiveAnalyzer"/> reports at the directive.
/// A constant is not among them: its type is the type of its value. The fix writes an <c>As</c> clause after the name and its array bounds, before the default
/// value of an optional parameter.
/// </para>
/// <para>
/// The clause states the type the subtypes of a local's writes resolve to (<strong>RD-VBAL §2.4.4</strong>,
/// <see cref="SDK.Semantics.Flow.VariantSubtypes.Resolve"/>), when the subtype of every write is known and no read can find the local's initial value,
/// which a <c>Variant</c> holds as <c>Empty</c> and no other type does. It states <c>Variant</c> otherwise, and for anything but a local: the variable is
/// the <c>Variant</c> it was. An <c>Integer</c> is stated only while <c>RDC00201</c>, which reports <c>As Integer</c>, is disabled.
/// </para>
/// </remarks>
internal sealed class ImplicitVariantDeclarationAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.ImplicitVariantDeclaration.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        if (context.ParseResult.SyntaxTree is not { } module)
        {
            yield break;
        }

        foreach (var node in module.Descendants())
        {
            var (name, typeHint, range, asClauseAt) = node switch
            {
                VariableDeclarationNode variable => (variable.Name, variable.TypeHint, variable.NameRange ?? variable.SourceLocation.Range, variable.SourceLocation.Range.End),
                ParameterDeclarationNode parameter => (parameter.Name, parameter.TypeHint, parameter.SourceLocation.Range, AsClauseOf(parameter)),
                _ => (null, null, default, null),
            };

            if (name is not null && !ImplicitTypes.IsTypeStated(node, typeHint) && ImplicitTypes.IsVariant(module, name))
            {
                yield return new AnalyzerFinding(
                    RDCoreDiagnosticId.ImplicitVariantDeclaration.ToCode(), range, DiagnosticSeverity.Information,
                    AnalyzerMessages.Format(RDCoreDiagnosticsResources.ImplicitVariantDeclaration_Message, name))
                {
                    Fixes = asClauseAt is { } at ? new DiagnosticFixes { Edits = [FixOf(name, at, TypeOf(context, node, name))] } : null,
                };
            }
        }
    }

    private static EditFix FixOf(string name, SourcePosition at, string? type)
        => type is null
            ? SyntaxEdits.Fix(AnalyzerMessages.Format(RDCoreDiagnosticsResources.ImplicitVariantDeclaration_Fix, name), SyntaxEdits.Insert(at, " As Variant"))
            : SyntaxEdits.Fix(
                AnalyzerMessages.Format(RDCoreDiagnosticsResources.ImplicitVariantDeclaration_FixAs, name, type), SyntaxEdits.Insert(at, $" As {type}"));

    // the type a local declared here can state (MaterializedTypes); null for any other variable, and when it can state none.
    private static string? TypeOf(ModuleAnalysisContext context, SyntaxNode node, string name)
        => node is VariableDeclarationNode
            && context.Semantics?.Declarations.FirstOrDefault(declaration => declaration.AssignedSubtypes is not null
                && string.Equals(declaration.Name, name, StringComparison.OrdinalIgnoreCase)
                && Within(node.SourceLocation.Range, declaration.Location.Range.Start)) is { } local
            ? MaterializedTypes.Of(context, local)
            : null;

    private static bool Within(SourceRange range, SourcePosition position)
        => range.Start.CompareTo(position) <= 0 && position.CompareTo(range.End) <= 0;

    // where a parameter's As clause goes: where the parameter ends, or right after its name when a default value follows it (an optional parameter's is its
    // only child, with no As clause). An array parameter takes no default value.
    private static SourcePosition? AsClauseOf(ParameterDeclarationNode parameter)
        => parameter.Children.IsDefaultOrEmpty ? parameter.SourceLocation.Range.End
            : parameter.IsArray ? null
            : parameter.NameRange?.End;
}
