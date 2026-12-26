using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00222</c>: an event handler with no <c>On Error</c> statement that handles errors: an error that leaves it ends the program.
/// </summary>
/// <remarks>
/// <para>
/// Which procedures are handlers is the host's answer (<see cref="DeclarationRole.EventHandler"/>), and so is whether one leaves errors unhandled
/// (<see cref="ProcedureSemanticModel.LeavesErrorsUnhandled"/>). A class's <c>Class_Initialize</c> and a form's <c>Initialize</c> handler are not
/// reported: their error goes to the caller of the object's creation.
/// </para>
/// </remarks>
internal sealed class UnhandledErrorInEventHandlerAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.UnhandledErrorInEventHandler.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        var unhandled = (context.Semantics?.Procedures ?? [])
            .Where(procedure => procedure.LeavesErrorsUnhandled)
            .Select(procedure => procedure.Procedure.AbsoluteUri)
            .ToHashSet(StringComparer.Ordinal);
        if (unhandled.Count == 0)
        {
            return [];
        }

        var declarations = context.Semantics!.Declarations;
        return declarations
            .Where(declaration => declaration.Role is DeclarationRole.EventHandler && unhandled.Contains(declaration.Symbol.AbsoluteUri)
                                  && !IsInitialize(declaration, declarations))
            .Select(declaration => new AnalyzerFinding(
                RDCoreDiagnosticId.UnhandledErrorInEventHandler.ToCode(),
                declaration.Location.Range,
                DiagnosticSeverity.Hint,
                AnalyzerMessages.Format(RDCoreDiagnosticsResources.UnhandledErrorInEventHandler_Message, declaration.Name)));
    }

    // the Initialize of the module's own class or of its form. An event named Initialize that a WithEvents variable or a control of the form raises is
    // an event like any other.
    private static bool IsInitialize(DeclarationFactDto handler, IEnumerable<DeclarationFactDto> declarations)
        => handler.Binding is { Bound: { } bound, IsSourceAControl: false } binding
           && string.Equals(SymbolUri.NameOf(bound), ClassLifecycleInterface.InitializeName, StringComparison.OrdinalIgnoreCase)
           && !declarations.Any(source => source.Kind is DeclarationKind.Variable && source.Symbol.AbsoluteUri == binding.Source.AbsoluteUri);
}
