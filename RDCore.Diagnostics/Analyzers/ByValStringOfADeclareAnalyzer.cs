using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Directives;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Types;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC11060</c>: a <c>ByVal String</c> parameter of a <c>Declare</c> statement (<strong>MS-VBAL §5.2.3.5</strong>): a <c>String</c> variable given to it
/// takes what the function writes, <c>ByVal</c> or not.
/// </summary>
/// <remarks>
/// A hint, once, on the parameter, whatever the calls give it: whether the function writes at all is not known. Which parameters give a variable back is what
/// a call reads too (<see cref="DeclareStringArgument"/>, RD-VBAL §5.2.3.5).
/// </remarks>
internal sealed class ByValStringOfADeclareAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.ByValStringOfADeclareIsGivenBack.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
        => context.ParseResult.SyntaxTree is { } module
            ? module.Children.OfType<ExternalMemberDeclarationNode>()
                .SelectMany(declare => declare.HeaderChildren.OfType<ParameterDeclarationNode>())
                .Where(parameter => parameter is { IsArray: false, IsParamArray: false }
                    && TypeNameOf(module, parameter) is { } type && DeclareStringArgument.IsGivenBack(parameter.ParameterKind, type))
                .Select(parameter => new AnalyzerFinding(
                    RDCoreDiagnosticId.ByValStringOfADeclareIsGivenBack.ToCode(), parameter.SourceLocation.Range, DiagnosticSeverity.Hint,
                    AnalyzerMessages.Format(RDCoreDiagnosticsResources.ByValStringOfADeclareIsGivenBack_Message, parameter.Name)))
            : [];

    // the type its As clause names, its type-declaration character, or the Def<Type> directive that covers its name (MS-VBAL §5.2.2) says.
    private static string? TypeNameOf(ModuleNode module, ParameterDeclarationNode parameter)
        => parameter.Children.OfType<AsTypeExpressionNode>().FirstOrDefault() is { } clause ? clause.TypeName
            : parameter.TypeHint is { } hint ? IntrinsicVBTypes.TryResolveTypeHint(hint, out var hinted) ? hinted.Name : null
            : TypeDefDirectiveNode.Covering(module.Children.OfType<TypeDefDirectiveNode>(), parameter.Name)?.TypeName;
}
