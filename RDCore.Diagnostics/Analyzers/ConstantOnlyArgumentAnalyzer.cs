using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Symbols;

namespace RDCore.Diagnostics.Analyzers;

// RDC11056: an argument given to a parameter its library marks constant-only (the SQL a database library's Execute runs), which is not a constant
// expression (MS-VBAL §5.6.16.1): a variable, a parameter, a function's result, or text joined with one. The static pass states both of each argument of a
// call it binds (ArgumentFact.IsConstantOnly, IsConstantExpression); a late-bound call has no such fact, and is not reported.
internal sealed class ConstantOnlyArgumentAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.ArgumentOfAConstantOnlyParameterNotConstant.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        if (context.Semantics is not { } semantics || context.ParseResult.SyntaxTree is not { } module)
        {
            return [];
        }

        var flagged = semantics.Procedures.SelectMany(procedure => procedure.Arguments ?? [])
            .Where(argument => argument is { IsConstantOnly: true, IsConstantExpression: false })
            .DistinctBy(argument => argument.Argument)
            .ToDictionary(argument => argument.Argument);
        if (flagged.Count == 0)
        {
            return [];
        }

        return module.Descendants().OfType<ExpressionNode>()
            .Where(node => flagged.ContainsKey(node.Identity))
            .DistinctBy(node => node.Identity)
            .Select(node => new AnalyzerFinding(
                RDCoreDiagnosticId.ArgumentOfAConstantOnlyParameterNotConstant.ToCode(),
                node.SourceLocation.Range,
                DiagnosticSeverity.Warning,
                AnalyzerMessages.Format(RDCoreDiagnosticsResources.ArgumentOfAConstantOnlyParameterNotConstant_Message,
                    SymbolUri.NameOf(flagged[node.Identity].Parameter))));
    }
}
