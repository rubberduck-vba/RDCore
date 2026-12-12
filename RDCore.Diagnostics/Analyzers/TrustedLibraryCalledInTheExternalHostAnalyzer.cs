using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Semantics;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC01027</c>: a <c>Declare</c> statement (<strong>MS-VBAL §5.2.3.5</strong>) of a library the execution policy trusts, whose calls a program run in
/// its own process makes in the external host all the same: its profile is of another bitness, the project's code gives an address of its own, or the
/// project also declares what the settings do not trust (<see cref="RDCore.SDK.Platform.Protocol.ModuleSemanticsDto.TrustedDeclaresKeptExternal"/>).
/// </summary>
/// <remarks>
/// The environment host states the reason for each such <c>Declare</c>, as the session's code reads when it is asked; the finding is the name the statement
/// declares, or the declaration where the statement is not found in the module's tree.
/// </remarks>
internal sealed class TrustedLibraryCalledInTheExternalHostAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.TrustedLibraryCalledInTheExternalHost.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        if (context.Semantics is not { TrustedDeclaresKeptExternal: { IsDefaultOrEmpty: false } facts } semantics)
        {
            yield break;
        }

        var code = RDCoreDiagnosticId.TrustedLibraryCalledInTheExternalHost.ToCode();
        var statements = context.ParseResult.SyntaxTree?.Children.OfType<ExternalMemberDeclarationNode>().ToList() ?? [];
        foreach (var fact in facts)
        {
            if (semantics.Declarations.FirstOrDefault(declaration => declaration.Symbol == fact.Declare) is not { } declaration)
            {
                continue;
            }

            var statement = statements.FirstOrDefault(node => string.Equals(node.Name, declaration.Name, StringComparison.OrdinalIgnoreCase));
            var message = fact.Reason switch
            {
                TrustedDeclareHostReason.OtherBitness => RDCoreDiagnosticsResources.TrustedLibraryCalledInTheExternalHost_OtherBitness_Message,
                TrustedDeclareHostReason.GivesAnAddress => RDCoreDiagnosticsResources.TrustedLibraryCalledInTheExternalHost_GivesAnAddress_Message,
                _ => RDCoreDiagnosticsResources.TrustedLibraryCalledInTheExternalHost_UntrustedLibraryDeclared_Message,
            };
            yield return new AnalyzerFinding(code, statement?.NameRange ?? declaration.Location.Range, DiagnosticSeverity.Hint,
                AnalyzerMessages.Format(message, declaration.Name, fact.Library, fact.Detail ?? string.Empty));
        }
    }
}
