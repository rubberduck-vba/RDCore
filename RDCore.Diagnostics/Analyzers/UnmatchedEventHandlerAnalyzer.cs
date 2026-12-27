using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.SDK.Extensibility.Diagnostics;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00407</c>: a procedure named as the handler of an event of a form, of one of its controls (<c>TextBox1_Change</c>) or of a <c>WithEvents</c> variable
/// that does not match the event, has nothing in it, and that nothing calls: it is dead code.
/// </summary>
/// <remarks>
/// <para>
/// MS-VBA and Visual Basic 6.0 compile a handler that is not a subroutine, or whose parameter list is not the event's, when it has nothing in it, and the event
/// never calls it. With anything in it, they refuse it (<c>VBC09326</c>), and it is not reported here too. What it is, the host says
/// (<see cref="DeclarationRole.UnmatchedEventHandler"/>), and whether the module's own code calls it as the procedure it also is
/// (<see cref="DeclarationFact.References"/>): a Private one that nothing calls is dead, and is reported over the whole of its declaration, tagged
/// <see cref="DiagnosticTag.Unnecessary"/>, which a client renders as it renders code that cannot be reached. A Public one can be called through its object, by
/// code the pass does not see, and is not reported.
/// </para>
/// </remarks>
internal sealed class UnmatchedEventHandlerAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.UnmatchedEventHandler.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
        => (context.Semantics?.Declarations ?? [])
            .Where(declaration => declaration is { Role: DeclarationRole.UnmatchedEventHandler, References.Total: 0 } && !IsRefused(context, declaration))
            .Select(declaration => new AnalyzerFinding(
                RDCoreDiagnosticId.UnmatchedEventHandler.ToCode(),
                RangeOf(context, declaration),
                DiagnosticSeverity.Hint,
                AnalyzerMessages.Format(RDCoreDiagnosticsResources.UnmatchedEventHandler_Message, declaration.Name))
            {
                Tags = [DiagnosticTag.Unnecessary],
            });

    private static bool IsRefused(ModuleAnalysisContext context, DeclarationFactDto declaration)
        => context.Semantics!.DeclarationErrors.Any(error => error.Code == VBCompileErrorId.InvalidEventHandler.ToCode() && error.Location.Range == declaration.Location.Range);

    // the whole of the procedure is dead, and not only its name
    private static SDK.Model.Source.SourceRange RangeOf(ModuleAnalysisContext context, DeclarationFactDto declaration)
        => context.ParseResult.SyntaxTree?.Children.OfType<MemberDeclarationNode>()
            .FirstOrDefault(member => string.Equals(member.Name, declaration.Name, StringComparison.OrdinalIgnoreCase))?.SourceLocation.Range
           ?? declaration.Location.Range;
}
