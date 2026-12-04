using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Semantics;

namespace RDCore.LanguageServer.Services.Refactoring.GenerateFromUse;

internal static partial class GenerateFromUsePlanner
{
    // a procedure's uses of a member: the procedure's planner, which reads them where they are written, and the member's fact there.
    private sealed record class MemberUse(Planner Planner, DeferredMemberFact Fact);

    // what a member is written as, from every use of it: a pair of property accessors (Keyword "Property") of a Type, its setter Let or Set, when a use
    // assigns it; otherwise a Sub, or a Function of a Type, with the Parameters of its first call. Refusal says why it is not written.
    private sealed record class MemberShape(
        string Keyword, string? Type, string Setter, IReadOnlyList<string> Parameters, GenerateFromUseRefusal? Refusal);

    private sealed partial class Planner
    {
        // the shape of a member from its uses in one procedure or several, the first use's procedure first; null where its uses cannot write it: a use
        // that assigns it with an index, which an indexed property or an array would be, or a call with a missing argument.
        public static MemberShape? ShapeOf(string name, IReadOnlyList<MemberUse> uses)
        {
            var kinds = uses.SelectMany(use => use.Fact.Uses).Select(use => use.Kind).ToList();
            var resolved = uses.Select(use => use.Planner.Declarable(use.Fact.Resolved)).FirstOrDefault(type => type is not null);
            if (kinds.Any(kind => kind is DeferredUseKind.Let or DeferredUseKind.Set))
            {
                if (uses.Any(use => use.Planner.CallsOf(use.Fact.Uses.Where(each => each.Kind is DeferredUseKind.Let or DeferredUseKind.Set)
                    .Select(each => each.Location.Range)) is null))
                {
                    return null;
                }

                var setUsed = kinds.Contains(DeferredUseKind.Set);
                var type = resolved ?? (setUsed ? VBTypeNames.VBObject : VBTypeNames.VBVariant);
                var isObject = setUsed || IsObjectTypeName(type);
                var setter = isObject && !string.Equals(type, VBTypeNames.VBVariant, StringComparison.OrdinalIgnoreCase) ? "Set" : "Let";
                return new("Property", type, setter, [], null);
            }

            var called = new List<(Planner Planner, IReadOnlyList<Call> Calls)>();
            foreach (var use in uses)
            {
                if (use.Planner.CallsOf(use.Fact.Uses.Where(each => each.Kind is DeferredUseKind.Call).Select(each => each.Location.Range)) is not { } calls)
                {
                    return null;
                }

                called.Add((use.Planner, calls));
            }

            // a member whose value is read, or accessed a member of, is a Function too.
            var all = called.SelectMany(each => each.Calls).ToList();
            var isFunction = kinds.Any(kind => kind is DeferredUseKind.Read or DeferredUseKind.MemberAccess)
                || all.Any(call => call.Use is not CallUse.Discarded);
            var keyword = isFunction ? "Function" : "Sub";
            var returned = isFunction
                ? uses[0].Planner.ReturnTypeOf(resolved, all, accessed: kinds.Contains(DeferredUseKind.MemberAccess),
                    condition: uses.Any(use => use.Planner.ReadInCondition(use.Fact.Uses)))
                : null;
            if (returned is { Refusal: { } refused })
            {
                return new(keyword, null, string.Empty, [], refused);
            }

            // the parameters of its first call.
            var parameters = called.FirstOrDefault(each => each.Calls.Count > 0) is ({ } caller, { } first)
                ? caller.ParametersOf(first[0].Arguments, name)
                : new Parameters([], null);
            return parameters is null ? null : new(keyword, returned?.Type, string.Empty, parameters.Written, parameters.Refusal);
        }
    }
}
