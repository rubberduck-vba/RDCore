using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00304</c>: an <c>Error</c> statement, in a language where it is a relic of classic BASIC (<strong>MS-VBAL §5.4.4.3</strong>).
/// </summary>
/// <remarks>
/// <para>
/// <c>Err.Raise</c> raises the same error. Whether the language keeps the statement as the way to raise one (<see cref="SDK.Workspace.SupportedLanguage.UsesClassicBasicSyntax"/>)
/// is a fact the host that loaded the module vouches for: an analyzer that is not given it has nothing to say.
/// </para>
/// <para>
/// The fix writes <c>Err.Clear: Err.Raise</c> in place of the keyword. <c>Err.Raise</c> keeps the description, the source and the help context of an error
/// that <c>Err</c> still holds, where the <c>Error</c> statement takes those of the number it raises, so <c>Err</c> is cleared first. The number is written as
/// it was: the statement and <c>Err.Raise</c> both take a <c>Long</c>.
/// </para>
/// </remarks>
internal sealed class ObsoleteErrorStatementAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.ObsoleteErrorSyntax.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
        => ModuleLanguage.UsesClassicBasicSyntax(context) is false && context.ParseResult.SyntaxTree is { } module
            ? module.Descendants()
                .OfType<ErrorStatementNode>()
                .Select(statement => new AnalyzerFinding(
                    RDCoreDiagnosticId.ObsoleteErrorSyntax.ToCode(),
                    statement.SourceLocation.Range,
                    DiagnosticSeverity.Information,
                    RDCoreDiagnosticsResources.ObsoleteErrorSyntax_Message) { Fixes = FixOf(statement) })
            : [];

    private static DiagnosticFixes FixOf(ErrorStatementNode statement)
    {
        var keyword = ModuleLanguage.KeywordAt(statement.SourceLocation.Range, "Error".Length);
        return new DiagnosticFixes { Edits = [SyntaxEdits.Fix(RDCoreDiagnosticsResources.ObsoleteErrorSyntax_Fix, [SyntaxEdits.Replace(keyword, "Err.Clear: Err.Raise")])] };
    }
}
