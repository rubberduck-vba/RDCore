using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;
using static RDCore.Runtime.LanguageCore.Static.DeferredUses;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.6.12: a member of an object whose declared type is Object or Variant is bound when the access runs, and a member a class of the project does not
// declare is a compile error. Either way, what the code does with the member is a fact for tooling (RD-VBA addition), never a declaration. A receiver is a
// name, or Me in a class (MS-VBAL §5.6.11): what a With block's target or another member gives is not one. The fact of a receiver declared As a type
// nothing declares names that type, as its As clause writes it.
public static class DeferredMemberAnalysis
{
    public static ImmutableArray<DeferredMemberFact> Of(
        StatementBlock block, IReadOnlyDictionary<SyntaxNodeId, ExpressionFact> facts, IReadOnlyList<ArgumentFact> arguments, bool is64Bit)
    {
        var parameterTypes = DeferredSymbolAnalysis.ParameterTypesOf(arguments, is64Bit);
        var roles = RolesOf(block, facts);

        var members = new Dictionary<(string Receiver, string Member), Builder>(ReceiverAndMember.Comparer);
        foreach (var access in Walk(block).OfType<MemberAccessExpressionNode>())
        {
            if (ReceiverOf(access) is not var (receiver, name, written)
                || !facts.TryGetValue(access.Identity, out var fact) || !facts.TryGetValue(receiver.Identity, out var receiverFact)
                || !IsDeferred(fact, receiverFact))
            {
                continue;
            }

            var role = roles.GetValueOrDefault(access.Identity) ?? new Role(DeferredUseKind.Read);
            if (role.Skip)
            {
                continue;
            }

            var key = (name, access.Member.IdentifierName);
            if (!members.TryGetValue(key, out var builder))
            {
                members[key] = builder = new Builder(written, access.Member.WrittenName, access.Member.SourceLocation, receiverFact);
            }

            builder.Uses.Add(Use(role, access.Member.SourceLocation, builder.Candidates, parameterTypes, access.Identity, facts));
        }

        return [.. members.Values.OrderBy(builder => builder.Location.Range.Start).Select(builder => builder.ToFact())];
    }

    // a name, or Me: the object the code of a class is, of that class.
    private static (ExpressionNode Receiver, string Name, string Written)? ReceiverOf(MemberAccessExpressionNode access) => access.Owner switch
    {
        SimpleNameExpressionNode name => (name, name.IdentifierName, name.WrittenName),
        InstanceExpressionNode me => (me, Me, Me),
        _ => null,
    };

    private const string Me = "Me";

    // late-bound on a declared object; not found on a class of the project; or on a name nothing declares, whose error is the access's too.
    private static bool IsDeferred(ExpressionFact access, ExpressionFact receiver)
        => access.Classification is ExpressionClassification.UnboundMember
            || (receiver.Error is null && access.Error?.ErrorId is (int)VBCompileErrorId.MethodOrDataMemberNotFound)
            || (receiver.Error?.ErrorId is (int)VBCompileErrorId.VariableNotDefined && access.Error?.ErrorId is (int)VBCompileErrorId.VariableNotDefined);

    private static class ReceiverAndMember
    {
        public static IEqualityComparer<(string Receiver, string Member)> Comparer { get; } = EqualityComparer<(string Receiver, string Member)>.Create(
            (x, y) => StringComparer.OrdinalIgnoreCase.Equals(x.Receiver, y.Receiver) && StringComparer.OrdinalIgnoreCase.Equals(x.Member, y.Member),
            pair => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(pair.Receiver), StringComparer.OrdinalIgnoreCase.GetHashCode(pair.Member)));
    }

    private sealed class Builder(string receiver, string member, SourceLocation location, ExpressionFact receiverFact)
    {
        public SourceLocation Location { get; } = location;

        public List<DeferredUseFact> Uses { get; } = [];

        public Candidates Candidates { get; } = new($"{receiver}.{member}");

        public DeferredMemberFact ToFact() => new(receiver, member, Location, [.. Uses], Candidates.Names)
        {
            ReceiverType = receiverFact.DeclaredType switch
            {
                VBUnresolvedType unresolved => unresolved.DeclaredName,
                VBUnknownType or null => null,
                var type => type.Name,
            },
            ReceiverVariable = receiverFact.Binding?.Uri,
            Resolved = Candidates.Resolved,
            CandidateTypes = Candidates.Types,
        };
    }
}
