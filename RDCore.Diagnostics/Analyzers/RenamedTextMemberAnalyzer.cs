using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Platform.Protocol;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00426</c>: <c>.Text</c> on a <c>TextBox</c>, <c>ComboBox</c> or <c>ListBox</c> of RDForms, whose text is its <c>Value</c>. The library's class is
/// extensible (<strong>MS-VBAL §5.6.12</strong>), so the code compiles, and the access raises run-time error 438 when it runs.
/// </summary>
/// <remarks>
/// The wire has the declared type's name alone, so the class of RDForms is told apart by its default member, which its description writes as <c>Value</c>.
/// The classes of VB and of Microsoft Forms declare <c>Text</c>, and their accesses are bound. The facts are the static ones, which code no run reaches has too.
/// </remarks>
internal sealed class RenamedTextMemberAnalyzer : IModuleAnalyzer
{
    private const string Text = "Text";
    private const string Value = "Value";

    private static readonly HashSet<string> Classes = new(StringComparer.OrdinalIgnoreCase) { "TextBox", "ComboBox", "ListBox" };

    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.RenamedTextMember.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        if (context is not { ParseResult.SyntaxTree: { } module, Semantics: { } semantics })
        {
            return [];
        }

        var facts = FactsOf(semantics);
        return module.Descendants().OfType<MemberAccessExpressionNode>()
            .Select(access => (Name: access.Member.SourceLocation.Range, Class: ClassOfRenamedText(module, access, facts)))
            .Where(found => found.Class is not null)
            .DistinctBy(found => found.Name)
            .Select(found => new AnalyzerFinding(
                RDCoreDiagnosticId.RenamedTextMember.ToCode(),
                found.Name,
                DiagnosticSeverity.Warning,
                AnalyzerMessages.Format(RDCoreDiagnosticsResources.RenamedTextMember_Message, found.Class!, Text, Value))
            {
                Fixes = new DiagnosticFixes
                {
                    Edits = [SyntaxEdits.Fix(AnalyzerMessages.Format(RDCoreDiagnosticsResources.RenamedTextMember_Fix, Value), SyntaxEdits.Replace(found.Name, Value))],
                },
            });
    }

    internal static Dictionary<SyntaxNodeId, ExpressionFactDto> FactsOf(ModuleSemanticsDto semantics)
        => semantics.Procedures.SelectMany(procedure => procedure.Expressions).DistinctBy(fact => fact.Node).ToDictionary(fact => fact.Node);

    // the class of the object, for an access of the Text that its class of RDForms does not have; null for any other access.
    internal static string? ClassOfRenamedText(
        ModuleNode module, MemberAccessExpressionNode access, IReadOnlyDictionary<SyntaxNodeId, ExpressionFactDto> facts)
    {
        if (!string.Equals(access.Member.IdentifierName, Text, StringComparison.OrdinalIgnoreCase)
            || !facts.TryGetValue(access.Identity, out var fact) || fact.Binding is not null
            || (access.Owner ?? module.WithExpressionAround(access.SourceLocation)) is not { } owner
            || !facts.TryGetValue(owner.Identity, out var of))
        {
            return null;
        }

        return of is { DeclaredType: { } declared, DefaultMember.WrittenAs.WithoutArguments: Value } && Classes.Contains(declared) ? declared : null;
    }
}
