using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;

namespace RDCore.Runtime.LanguageCore.Static;

// what the statements of a procedure do with each name and each member access they are made of, and the types those uses give it: what a name nothing
// declares (DeferredSymbolAnalysis) and a member no declared type has (DeferredMemberAnalysis) are inferred from. Declared types only, from the static pass.
internal static class DeferredUses
{
    internal sealed record class Role(DeferredUseKind Kind, VBType? Candidate = null, bool Skip = false)
    {
        public ImmutableArray<string> ArgumentTypes { get; init; } = [];
    }

    // a name, or a member of an object a name or another member gives.
    internal static bool IsNamed(ExpressionNode expression) => expression is SimpleNameExpressionNode or MemberAccessExpressionNode { Owner: not null };

    // what each name and member access the statements are made of is to them, where it is anything but a read; a read is also given the type of what it
    // is assigned to, and so is a call whose value is.
    internal static Dictionary<SyntaxNodeId, Role> RolesOf(StatementBlock block, IReadOnlyDictionary<SyntaxNodeId, ExpressionFact> facts)
    {
        VBType? TypeOf(ExpressionNode? expression)
            => expression is not null && facts.TryGetValue(expression.Identity, out var fact) && fact.DeclaredType is { } type
                and not (VBVariantType or VBUnknownType)
                ? type
                : null;

        // an empty argument list, `F()`, is parsed as one missing argument.
        ImmutableArray<string> TypesOf(ImmutableArray<ExpressionNode> arguments)
            => arguments is [MissingArgumentNode] ? [] : [.. arguments.Select(argument => (TypeOf(argument) ?? VBUnknownType.TypeInfo).Name)];

        var roles = new Dictionary<SyntaxNodeId, Role>();
        void ReadInto(ExpressionNode value, ExpressionNode target)
        {
            if (IsNamed(value))
            {
                roles[value.Identity] = new Role(DeferredUseKind.Read, TypeOf(target));
            }
            else if (value is IndexExpressionNode { Callee: var callee } index && IsNamed(callee))
            {
                roles[callee.Identity] = new Role(DeferredUseKind.Call, TypeOf(target)) { ArgumentTypes = TypesOf(index.Arguments) };
            }
        }

        foreach (var node in Walk(block))
        {
            switch (node)
            {
                case AssignmentStatementNode assignment:
                    if (IsNamed(assignment.Target))
                    {
                        var kind = assignment.Kind is AssignmentKind.Set ? DeferredUseKind.Set : DeferredUseKind.Let;
                        roles[assignment.Target.Identity] = new Role(kind, TypeOf(assignment.Value));
                    }

                    ReadInto(assignment.Value, assignment.Target);
                    break;
                case ForStatementNode loop:
                    if (loop.ControlExpression is SimpleNameExpressionNode control)
                    {
                        roles[control.Identity] = new Role(DeferredUseKind.Let, TypeOf(loop.StartExpression));
                    }

                    // the Next of a loop names its control variable again, and is no use of its own.
                    if (loop.NextExpression is SimpleNameExpressionNode next)
                    {
                        roles[next.Identity] = new Role(DeferredUseKind.Read, Skip: true);
                    }

                    break;
                case ForEachStatementNode loop:
                    if (loop.ControlExpression is SimpleNameExpressionNode element)
                    {
                        roles[element.Identity] = new Role(DeferredUseKind.Let);
                    }

                    if (loop.NextExpression is SimpleNameExpressionNode nextElement)
                    {
                        roles[nextElement.Identity] = new Role(DeferredUseKind.Read, Skip: true);
                    }

                    break;
                case CallStatementNode { Callee: var callee } call when IsNamed(callee):
                    roles[callee.Identity] = new Role(DeferredUseKind.Call) { ArgumentTypes = TypesOf(call.Arguments) };
                    break;
                case IndexExpressionNode { Callee: var callee } index when IsNamed(callee) && !roles.ContainsKey(callee.Identity):
                    roles[callee.Identity] = new Role(DeferredUseKind.Call) { ArgumentTypes = TypesOf(index.Arguments) };
                    break;
                case MemberAccessExpressionNode { Owner: { } owner } when IsNamed(owner):
                    roles[owner.Identity] = new Role(DeferredUseKind.MemberAccess);
                    break;
            }
        }

        return roles;
    }

    // every node of the block, statements of nested blocks included, in the order they are written.
    internal static IEnumerable<SyntaxNode> Walk(StatementBlock block)
        => block.Children.SelectMany(child => (IEnumerable<SyntaxNode>)[child, .. child.Descendants()]);

    // the type of a parameter an argument is passed to, by the name the argument's fact gives it; none for a Variant or a type that is not intrinsic.
    internal static VBType? TypeNamed(string name)
        => IntrinsicVBTypes.TryResolve(name, out var type) && type is not (VBVariantType or VBUnknownType) ? type : null;

    // the candidates of one name or member, and the type they resolve to.
    internal sealed class Candidates(string name)
    {
        private IVBInferableType _candidates = new VBDeferredModuleType(name, new Uri($"rdcore://deferred/{Uri.EscapeDataString(name)}"));

        public void Add(VBType? candidate)
        {
            if (candidate is not null)
            {
                _candidates = _candidates.WithCandidateType(candidate);
            }
        }

        public ImmutableArray<string> Names => [.. _candidates.CandidateTypes.Select(type => type.Name).Distinct().Order(StringComparer.Ordinal)];

        public string? Resolved => _candidates.Resolve()?.Name;
    }

    // a use of a name or a member, with the candidates it gives.
    internal static DeferredUseFact Use(Role role, SourceLocation location, Candidates candidates, IReadOnlyDictionary<SyntaxNodeId, string> parameterTypes,
        SyntaxNodeId node)
    {
        candidates.Add(role.Candidate);
        if (role.Kind is DeferredUseKind.Read && parameterTypes.TryGetValue(node, out var parameterType))
        {
            candidates.Add(TypeNamed(parameterType));
        }

        return new DeferredUseFact(role.Kind, location) { ArgumentTypes = role.ArgumentTypes };
    }
}
