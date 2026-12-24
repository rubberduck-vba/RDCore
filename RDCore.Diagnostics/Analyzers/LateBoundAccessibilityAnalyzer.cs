using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Facts;
using RDCore.SDK.Semantics.Flags;
using System.Collections.Immutable;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// <c>RDC11048</c> and <c>RDC11057</c>: a late-bound member access (<strong>MS-VBAL §5.6.12</strong>) that runs a member its code could not reach early-bound,
/// or that MS-VBA would not run (<strong>MS-VBAL §5.3.1.1</strong>, RD-VBAL §5.3.1.1). <c>RDC11048</c> is a <c>Friend</c> member called from its own
/// project; <c>RDC11057</c> is a <c>Private</c> accessor run from outside its class, or a <c>Friend</c> one from another project.
/// </summary>
/// <remarks>
/// The host states the members the access may reach (<c>OperatorFactDto.LateBoundCandidates</c>), when the classes the object can be of are known. A code is
/// reported only when what it says holds for every one of those classes. Which accessor an assignment runs is read off the syntax tree.
/// </remarks>
internal sealed class LateBoundAccessibilityAnalyzer : IModuleAnalyzer
{
    public IReadOnlyList<RDCoreDiagnosticCode> Codes =>
        [RDCoreDiagnosticId.LateBoundFriendMemberAccess.ToCode(), RDCoreDiagnosticId.LateBoundInaccessibleAccessor.ToCode()];

    public AnalysisPhase Phase => AnalysisPhase.Runtime;

    public IEnumerable<AnalyzerFinding> Analyze(ModuleAnalysisContext context)
    {
        if (context is not { ParseResult.SyntaxTree: { } module, Semantics: { } semantics })
        {
            yield break;
        }

        var accesses = semantics.Procedures
            .SelectMany(procedure => procedure.Runtime?.Operations ?? [])
            .Where(access => access is { Error: null, Member: not null, LateBoundCandidates: { IsEmpty: false } }
                && access.MemberAccessOpSemanticFlags is { } flags && flags.HasFlag(MemberAccessOperationSemanticFlags.LateBound))
            .DistinctBy(access => access.Location.Range)
            .ToArray();
        if (accesses.Length == 0)
        {
            yield break;
        }

        // the member accesses an assignment writes, each with the accessor the assignment asks for. A Let or Set of `o.N(1)` writes `o.N`.
        var writes = new Dictionary<SyntaxNodeId, PropertyAccessors>();
        foreach (var assignment in module.Descendants().OfType<AssignmentStatementNode>()
            .Where(assignment => assignment.Kind is AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet or AssignmentKind.Set))
        {
            var target = assignment.Target is IndexExpressionNode { Callee: var callee } ? callee : assignment.Target;
            writes[target.Identity] = assignment.Kind is AssignmentKind.Set ? PropertyAccessors.Set : PropertyAccessors.Let;
        }

        foreach (var access in accesses)
        {
            var candidates = access.LateBoundCandidates!.Value;
            var writer = writes.GetValueOrDefault(access.Node, PropertyAccessors.None);
            if (RunIn(candidates, writer) is not { } run)
            {
                continue;
            }

            if (candidates.All(candidate => candidate.Access is AccessModifier.Friend))
            {
                yield return Hint(RDCoreDiagnosticId.LateBoundFriendMemberAccess, access,
                    AnalyzerMessages.Format(RDCoreDiagnosticsResources.LateBoundFriendMemberAccess_Message, access.Member!));
            }
            else if (run.All(candidate => IsOutOfReach(candidate, semantics.Module)))
            {
                var kind = SymbolUri.AccessorOf(run[0].Member) switch
                {
                    PropertyAccessors.Let => "Property Let",
                    PropertyAccessors.Set => "Property Set",
                    _ => "Property Get",
                };
                yield return Hint(RDCoreDiagnosticId.LateBoundInaccessibleAccessor, access, AnalyzerMessages.Format(
                    RDCoreDiagnosticsResources.LateBoundInaccessibleAccessor_Message, kind, access.Member!, run[0].Access));
            }
        }
    }

    private static AnalyzerFinding Hint(RDCoreDiagnosticId id, OperatorFactDto access, string message)
        => new(id.ToCode(), access.Location.Range, DiagnosticSeverity.Hint, message);

    // the member of each class that the access runs: the Property Let or Set an assignment asks for, and otherwise the member of the bare name, which a Let
    // runs too where there is no Property Let. Null when a class has none: a Set with no Property Set reaches nothing the analyzer speaks of.
    private static LateBoundCandidate[]? RunIn(ImmutableArray<LateBoundCandidate> candidates, PropertyAccessors writer)
    {
        var run = candidates
            .GroupBy(candidate => (SymbolUri.ProjectRootOf(candidate.Member).AbsoluteUri, SymbolUri.ModuleNameOf(candidate.Member)))
            .Select(members => members.FirstOrDefault(member => SymbolUri.AccessorOf(member.Member) == writer)
                ?? (writer is PropertyAccessors.Set
                    ? null
                    : members.FirstOrDefault(member => SymbolUri.AccessorOf(member.Member) is PropertyAccessors.None)))
            .ToArray();
        var found = run.OfType<LateBoundCandidate>().ToArray();
        return found.Length == run.Length ? found : null;
    }

    // MS-VBAL §5.3.1.1: a Private member is accessible in its own module, a Friend member in its own project.
    private static bool IsOutOfReach(LateBoundCandidate candidate, Uri module) => candidate.Access switch
    {
        AccessModifier.Private => !(SymbolUri.SameRoot(candidate.Member, module)
            && string.Equals(SymbolUri.ModuleNameOf(candidate.Member), SymbolUri.ModuleNameOf(module), StringComparison.OrdinalIgnoreCase)),
        AccessModifier.Friend => !SymbolUri.SameRoot(candidate.Member, module),
        _ => false,
    };
}
