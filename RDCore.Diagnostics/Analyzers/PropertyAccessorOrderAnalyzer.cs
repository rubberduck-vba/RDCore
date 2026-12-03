using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Refactoring;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC00319</c>: the accessors of a property written in an order other than <c>Get</c>, <c>Let</c>, <c>Set</c>
/// (<strong>MS-VBAL §5.3.1.7</strong>). A property with a <c>Get</c> and a <c>Set</c> and no <c>Let</c> counts too: its <c>Get</c> reads best before its
/// <c>Set</c>.
/// </summary>
/// <remarks>
/// <para>
/// The hint is about readability and consistency only. Which accessor a call reaches is decided by how the property is used, never by the order the accessors
/// are written in, and the order changes nothing the program does.
/// </para>
/// <para>
/// The accessors of a name are those of the module's syntax tree. Two of them in different branches of one <c>#If</c> block are alternatives, of which
/// at most one is compiled, so neither is judged against the other. The finding is at the name of the first accessor that is written after one that reads
/// best after it. The fix is to move that accessor up, which the language server makes: it goes above the first accessor that reads best after it, and the
/// hint is raised again at the next accessor out of place, until the accessors are in order.
/// </para>
/// </remarks>
internal sealed class PropertyAccessorOrderAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes => [RDCoreDiagnosticId.PropertyAccessorOrder.ToCode()];

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        if (context is not { ParseResult: { SyntaxTree: { } module } parse })
        {
            yield break;
        }

        var blocks = ConditionalCompilationBlocks.Of(parse.PrecompilerTrivia);
        var properties = module.Children.OfType<MemberDeclarationNode>().Where(member => member is not ExternalMemberDeclarationNode && RankOf(member) >= 0);
        foreach (var accessors in properties.GroupBy(member => member.Name, StringComparer.OrdinalIgnoreCase))
        {
            var written = accessors.ToList();
            var misplaced = written.Where((accessor, index) => written.Take(index).Any(earlier => RankOf(earlier) > RankOf(accessor)
                && !blocks.AreAlternatives(earlier.SourceLocation, accessor.SourceLocation))).FirstOrDefault();
            if (misplaced is not null)
            {
                yield return new AnalyzerFinding(
                    RDCoreDiagnosticId.PropertyAccessorOrder.ToCode(),
                    misplaced.NameRange ?? misplaced.SourceLocation.Range,
                    DiagnosticSeverity.Hint,
                    AnalyzerMessages.Format(RDCoreDiagnosticsResources.PropertyAccessorOrder_Message, misplaced.Name))
                {
                    Fixes = new DiagnosticFixes { Refactoring = new RefactoringFix { Kind = RefactoringKinds.MoveMemberUp } },
                };
            }
        }
    }

    // where an accessor reads best: Get, then Let, then Set; negative for a member that is no accessor.
    private static int RankOf(MemberDeclarationNode member) => member.MemberKind switch
    {
        MemberKind.PropertyGet => 0,
        MemberKind.PropertyLet => 1,
        MemberKind.PropertySet => 2,
        _ => -1,
    };
}
