using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Semantics.Flags;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00427</c>: code uses a member that RDForms adds to VB6's <c>Form</c> or to one of its controls (<c>Me.ScrollTop</c>, <c>Command1.Opacity</c>). It
/// runs in RD-VBA, and does not work in VB6: a form that needs RDForms' members is one to port.
/// </summary>
/// <remarks>
/// The host states that a member is an addition (<see cref="ValueExpressionSemanticFlags.BoundToLibraryAddition"/>). A ported form is an object of the
/// <c>RDForms</c> library, whose members are its own: none is an addition.
/// </remarks>
internal sealed class UnportedFormUsesAdditionAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.UnportedFormUsesAddition.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        if (context is not { ParseResult.SyntaxTree: { } module, Semantics: { } semantics })
        {
            return [];
        }

        var uses = semantics.Procedures
            .SelectMany(procedure => procedure.Expressions)
            .Where(fact => fact.Binding is not null && fact.Flags.HasFlag(ValueExpressionSemanticFlags.BoundToLibraryAddition))
            .Select(fact => (Fact: fact, Class: FormOrControlOf(fact.Binding!)))
            .Where(use => use.Class is not null)
            .ToArray();
        if (uses.Length == 0)
        {
            return [];
        }

        // a call with arguments (List1.ItemIcon(0)) and the member it calls are two expressions of one use: the name is written once.
        var nodes = module.Descendants().OfType<ExpressionNode>().GroupBy(node => node.Identity).ToDictionary(group => group.Key, group => group.First());
        return uses
            .Select(use => (use.Fact, use.Class, Range: nodes.TryGetValue(use.Fact.Node, out var node) ? NameRangeOf(node) : use.Fact.Location.Range))
            .DistinctBy(use => use.Range)
            .OrderBy(use => use.Range.Start)
            .Select(use => new AnalyzerFinding(
                RDCoreDiagnosticId.UnportedFormUsesAddition.ToCode(),
                use.Range,
                DiagnosticSeverity.Hint,
                AnalyzerMessages.Format(RDCoreDiagnosticsResources.UnportedFormUsesAddition_Message, SymbolUri.NameOf(use.Fact.Binding!), use.Class)));
    }

    // the form or the class of control whose member an addition is: a form of a project has its class's members as its own (Form1.ScrollTop), and a class of
    // the VB library is addressed under the library (VB.CommandButton.Opacity). App is an object of the application, and VBScript's WScript is of another
    // library: porting a form gives neither.
    private static string? FormOrControlOf(Uri addition)
        => SymbolUri.QualifiedNameOf(addition).Split('.') switch
        {
            [var form, _] => form,
            ["VB", var declared, _] when declared != "App" => declared,
            _ => null,
        };

    private static SourceRange NameRangeOf(ExpressionNode node)
        => node switch
        {
            IndexExpressionNode index => NameRangeOf(index.Callee),
            MemberAccessExpressionNode access => access.Member.SourceLocation.Range,
            _ => node.SourceLocation.Range,
        };
}
