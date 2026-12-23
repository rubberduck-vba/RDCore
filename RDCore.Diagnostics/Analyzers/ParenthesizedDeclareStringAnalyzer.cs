using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Expressions;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC11059</c>: a <c>String</c> variable in parentheses given to a <c>Declare</c>'s <c>ByVal String</c> parameter
/// (<c>GetWindowsDirectoryA (s), 260</c>), which takes what the function writes as it does without them.
/// </summary>
/// <remarks>
/// MS-VBAL §5.6.6 has an argument in parentheses a value, and code may count on it; MS-VBA gives the variable back all the same (observed in Excel, RD-VBAL
/// §5.2.3.5). A hint: whether the function writes at all is not known, only that the parentheses change nothing.
/// </remarks>
internal sealed class ParenthesizedDeclareStringAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.ParenthesesDoNotProtectADeclareString.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        foreach (var (argument, variable) in ObjectVariableArguments.Of(context)?.DeclareStringsInParentheses() ?? [])
        {
            if (ExpressionWriter.Write(variable) is { } written)
            {
                yield return new AnalyzerFinding(
                    RDCoreDiagnosticId.ParenthesesDoNotProtectADeclareString.ToCode(), argument.SourceLocation.Range, DiagnosticSeverity.Hint,
                    AnalyzerMessages.Format(RDCoreDiagnosticsResources.ParenthesesDoNotProtectADeclareString_Message, written));
            }
        }
    }
}
