using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Types;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00117</c>: a constant declared with no <c>As</c> clause and no type-declaration character (<strong>MS-VBAL §5.2.3.2</strong>): it has a declared type
/// all the same, which the reader works out from its value.
/// </summary>
/// <remarks>
/// <para>
/// A member of an <c>Enum</c> is no such constant: it is a <c>Long</c>, which no clause can state (<strong>MS-VBAL §5.2.3.4</strong>), and is not reported.
/// </para>
/// <para>
/// The fix writes the declared type of the value after the name (<strong>RD-VBAL §2.4.4</strong>), when the value is a literal, a number with its minus
/// sign included (<strong>MS-VBAL §5.6.5</strong>): <c>Const C = 40000</c> is a <c>Long</c>, <c>Const S = "a"</c> a <c>String</c>.
/// Any other value has no fix: its type is not stated here. Nor has an <c>Integer</c> while <c>RDC00201</c> is enabled, which reports <c>As Integer</c>.
/// </para>
/// </remarks>
internal sealed class ImplicitConstantTypeAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.ImplicitConstantType.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
        => (context.ParseResult.SyntaxTree?.Descendants() ?? [])
            .OfType<ConstantDeclarationNode>()
            .Where(constant => constant.ConstKind is not ConstKind.EnumMember && !ImplicitTypes.IsTypeStated(constant, constant.TypeHint))
            .Select(constant => new AnalyzerFinding(
                RDCoreDiagnosticId.ImplicitConstantType.ToCode(),
                constant.NameRange ?? constant.SourceLocation.Range,
                DiagnosticSeverity.Information,
                AnalyzerMessages.Format(RDCoreDiagnosticsResources.ImplicitConstantType_Message, constant.Name))
            {
                Fixes = constant.NameRange is { } name && MaterializedTypes.Declarable(context, TypeOf(constant, context.Semantics?.Is64Bit ?? true)) is { } type
                    ? new DiagnosticFixes
                    {
                        Edits = [SyntaxEdits.Fix(
                            AnalyzerMessages.Format(RDCoreDiagnosticsResources.ImplicitConstantType_Fix, constant.Name, type),
                            SyntaxEdits.Insert(name.End, $" As {type}"))],
                    }
                    : null,
            });

    // the declared type of a literal value (a number with its minus sign is one literal): a declaration states it; null for any other value.
    private static string? TypeOf(ConstantDeclarationNode constant, bool is64Bit)
        => constant.Children is [LiteralExpressionNode literal]
            && IntrinsicVBTypes.TryResolve(literal.StaticValue.TypeInfo.Name, is64Bit, out var type) && type is not (VBVariantType or VBObjectType)
                ? type.Name
                : null;
}
