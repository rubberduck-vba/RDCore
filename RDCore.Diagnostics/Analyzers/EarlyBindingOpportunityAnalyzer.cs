using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Semantics;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Refactoring;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00311</c>: a <c>CreateObject</c> call that creates an object of a class a referenced library declares, which could be declared as that class and
/// created with <c>New</c>.
/// </summary>
/// <remarks>
/// The class is a fact of the call (<see cref="ExpressionFact.Creates"/>), which is what this reads: it does not look at the syntax tree. A class the platform
/// implements itself is not one: in MS-VBA it is a class of a library that the project would have to reference.
/// </remarks>
internal sealed class EarlyBindingOpportunityAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.EarlyBindingOpportunity.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
        => (context.Semantics?.Procedures ?? [])
            .SelectMany(procedure => procedure.Expressions)
            .Where(fact => fact.Creates is { Source: ObjectClassSource.ReferencedLibrary })
            .Select(fact => new AnalyzerFinding(
                RDCoreDiagnosticId.EarlyBindingOpportunity.ToCode(), fact.Location.Range, DiagnosticSeverity.Information,
                string.Format(RDCoreDiagnosticsResources.EarlyBindingOpportunity_Message, fact.Creates!.ProgId, fact.Creates.Library, fact.Creates.ClassName))
            {
                // the language server declares the local the call is Set to as the class, and writes the call as New, when nothing it does changes.
                Fixes = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = RefactoringKinds.DeclareAsClass } },
            });
}
