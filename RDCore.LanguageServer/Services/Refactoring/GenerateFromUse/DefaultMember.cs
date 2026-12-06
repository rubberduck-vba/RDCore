using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics;

namespace RDCore.LanguageServer.Services.Refactoring.GenerateFromUse;

internal static partial class GenerateFromUsePlanner
{
    // the name of a module's default member, which `Foo!Key` calls with "Key" (MS-VBAL §5.6.14): the default member of every keyed container a bang reads.
    private const string DefaultMemberName = "Item";

    // a bang access of a module's default member (`Foo!Key`, `d!Key`): the procedure's planner, and the access.
    private sealed record class BangUse(Planner Planner, DictionaryAccessExpressionNode Access);

    private sealed partial class Planner
    {
        // the default member of a module from its bang accesses and the uses that write it out (`Foo.Item("Key")`): a Property Get Item(ByVal key As String)
        // with the default member's attribute, of the type its reads give it as a Function's (ReturnTypeOf), then a Property Let or Set of it where a bang
        // access is assigned; refused where a use written out is assigned or does not pass one String, or its type is a Type. There is a bang access.
        public static (string? Text, GenerateFromUseRefusal? Refusal) DefaultMember(
            IReadOnlyList<BangUse> bangs, IReadOnlyList<MemberUse> written, string newLine)
        {
            var calls = new List<Call>();
            foreach (var use in written)
            {
                // a use assigned with its key is not a call (CallsOf), as for any member assigned with an index (ShapeOf).
                var ranges = use.Fact.Uses.Select(each => each.Location.Range).ToList();
                var at = use.Fact.Uses[0].Location;
                if (use.Planner.CallsOf(ranges) is not { } called)
                {
                    return (null, new(GenerateFromUseRefusalKind.MemberNotWritten, Member: DefaultMemberName, Where: (at.Uri, at.Range.Start)));
                }

                if (called.Any(call => !use.Planner.IsKey(call.Arguments)))
                {
                    return (null, new(GenerateFromUseRefusalKind.DefaultMember, Where: (at.Uri, at.Range.Start)));
                }

                calls.AddRange(called);
            }

            // an access Set is an object, as a member Set is (ShapeOf).
            var accesses = bangs.Select(bang => (bang.Planner, Access: bang.Planner.AccessOf(bang.Access))).ToList();
            calls.AddRange(accesses.Where(each => each.Access.Assigned is not DeferredUseKind.Let)
                .Select(each => new Call(each.Access.Assigned is DeferredUseKind.Set ? CallUse.SetTo : each.Access.Use, [])));
            var resolved = written.Select(use => use.Planner.Declarable(use.Fact.Resolved))
                .Concat(accesses.Select(each => each.Access.Type))
                .FirstOrDefault(type => type is not null);
            var planner = bangs[0].Planner;
            var accessed = accesses.Any(each => each.Access.Accessed)
                || written.Any(use => use.Fact.Uses.Any(each => each.Kind is DeferredUseKind.MemberAccess));
            var type = planner.ReturnTypeOf(resolved, calls, accessed, condition: false).Type!;
            if (planner.TypeNamed(type) is not { } declared)
            {
                var at = bangs[0].Access.SourceLocation;
                return (null, new(GenerateFromUseRefusalKind.MemberNotWritten, Member: DefaultMemberName, Where: (at.Uri, at.Range.Start)));
            }

            const string key = "ByVal key As String";
            List<string> blocks =
            [
                string.Join(newLine, [$"Public Property Get {DefaultMemberName}({key}) As {type}", $"Attribute {DefaultMemberName}.{Tokens.VB_UserMemId} = 0",
                    .. planner.Body(), "End Property"]),
            ];
            var assigned = accesses.Select(each => each.Access.Assigned).OfType<DeferredUseKind>().ToList();
            if (assigned.Count > 0)
            {
                var setter = SetterOf(declared, assigned.Contains(DeferredUseKind.Set));
                blocks.Add(string.Join(newLine,
                    [$"Public Property {setter} {DefaultMemberName}({key}, ByVal value As {type})", .. planner.Body(), "End Property"]));
            }

            return (string.Join(newLine + newLine, blocks), null);
        }

        // what a bang access is to the statement it is in: the target of a Let or a Set, with the type of the value assigned; or a value, assigned to a
        // target of its type, Set, a condition, accessed a member of, or any other expression.
        private (CallUse Use, DeferredUseKind? Assigned, string? Type, bool Accessed) AccessOf(DictionaryAccessExpressionNode access)
        {
            var nodes = procedure.Descendants().ToList();
            if (nodes.OfType<AssignmentStatementNode>().FirstOrDefault(assignment => assignment.Target.Identity == access.Identity) is { } target)
            {
                var kind = target.Kind is AssignmentKind.Set ? DeferredUseKind.Set : DeferredUseKind.Let;
                return (CallUse.Expression, kind, Typed(target.Value), false);
            }

            if (nodes.OfType<AssignmentStatementNode>().FirstOrDefault(assignment => assignment.Value.Identity == access.Identity) is { } into)
            {
                return (into.Kind is AssignmentKind.Set ? CallUse.SetTo : CallUse.Assigned, null, Typed(into.Target), false);
            }

            var accessed = nodes.OfType<MemberAccessExpressionNode>().Any(member => member.Owner?.Identity == access.Identity);
            var use = ConditionsOf(nodes).Any(condition => condition.Identity == access.Identity) ? CallUse.Condition : CallUse.Expression;
            return (use, null, null, accessed);
        }

        // the type of a value an access is given or assigned to, where it has one; null for a Variant, which says nothing.
        private string? Typed(ExpressionNode value) => TypeOf(value) is { } type and not (VBVariantType or VBUnknownType) ? Declarable(NameOfType(type)) : null;

        // whether the arguments of a use written out are a key: one String.
        private bool IsKey(IReadOnlyList<ExpressionNode> arguments)
            => arguments is [var argument] && argument is not (MissingArgumentNode or NamedArgumentNode) && TypeOf(argument) is VBStringType;
    }
}
