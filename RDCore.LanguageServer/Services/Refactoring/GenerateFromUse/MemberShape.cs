using RDCore.Runtime.LanguageCore.Static;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics;

namespace RDCore.LanguageServer.Services.Refactoring.GenerateFromUse;

internal static partial class GenerateFromUsePlanner
{
    // a procedure's uses of a member: the procedure's planner, which reads them where they are written, and the member's fact there.
    private sealed record class MemberUse(Planner Planner, DeferredMemberFact Fact);

    // what a member is written as, from every use of it: a pair of property accessors (Keyword "Property") of a Type, its setter Let or Set, when a use
    // assigns it; otherwise a Sub, or a Function of a Type, with the Parameters of its first call. Refusal says why it is not written. Declared is the type
    // a property's Type names (TypeNamed).
    private sealed record class MemberShape(
        string Keyword, string? Type, string Setter, IReadOnlyList<string> Parameters, GenerateFromUseRefusal? Refusal, VBType? Declared = null);

    private sealed partial class Planner
    {
        // the type a name is where the use is written: an intrinsic type; an object, for a class of the project or a library, or a class nothing declares;
        // the Long an Enum holds. Null for a Type (a record), which a property of a module the code has, or creates, is not written as.
        public VBType? TypeNamed(string name)
            => IntrinsicVBTypes.TryResolve(name, context.Environment?.Is64Bit ?? true, out var intrinsic) ? intrinsic
                : TypeIn(context, source.Module, name) switch
                {
                    VBUserDefinedTypeMemberSymbol => null,
                    VBEnumMemberSymbol => VBLongType.TypeInfo,
                    _ => VBObjectType.TypeInfo,
                };

        // the setter of a property of a declared type: Set for an object, and for a type a Set gives other than a Variant (a class); Let otherwise.
        public static string SetterOf(VBType declared, bool setUsed) => declared is VBObjectType || setUsed && declared is not VBVariantType ? "Set" : "Let";

        // the shape of a member from its uses in one procedure or several, the first use's procedure first; null where its uses cannot write it: a use
        // that assigns it with an index, which an indexed property or an array would be, or a Type, or a call with a missing argument.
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
                if (uses[0].Planner.TypeNamed(type) is not { } declared)
                {
                    return null;
                }

                return new("Property", type, SetterOf(declared, setUsed), [], null, declared);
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
