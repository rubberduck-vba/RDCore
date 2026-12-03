using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Semantics.Flags;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00318</c>: a use of the <c>VBA</c> library's <c>vbObjectError</c> constant (<strong>MS-VBAL §6.1.2.2</strong>, <strong>RD-VBAL §6.1.2.2</strong>).
/// An error the program raises is an application error, a family of its own (<strong>RD-VBAL §2.6.3</strong>): its number never clashes with a run-time
/// error's, so code that runs only on RD-VBA does not need the constant. The constant keeps its value.
/// </summary>
/// <remarks>
/// The analyzer reads the expressions that the module's semantics bind to the library's constant, qualified or not: a constant of the project of that
/// name binds to the project's own, and hides the library's.
/// </remarks>
internal sealed class ObsoleteObjectErrorConstantAnalyzer : IModuleAnalyzer
{
    private const string LibraryConstant = "Constants.vbObjectError";

    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.ObsoleteObjectErrorConstant.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        if (context.Semantics is not { } semantics)
        {
            return [];
        }

        return semantics.Procedures.SelectMany(procedure => procedure.Expressions)
            .Where(fact => fact is { Binding: { } binding } && fact.Flags.HasFlag(ValueExpressionSemanticFlags.BoundToLibrary)
                && string.Equals(StdLibSymbolReader.QualifiedNameOf(binding), LibraryConstant, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(fact => fact.Location.Range)
            .Select(fact => new AnalyzerFinding(RDCoreDiagnosticId.ObsoleteObjectErrorConstant.ToCode(), fact.Location.Range,
                DiagnosticSeverity.Hint, RDCoreDiagnosticsResources.ObsoleteObjectErrorConstant_Message));
    }
}
