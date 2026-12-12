using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.LanguageCore.Plans;

// where a planner keeps its plans. A plan names the types it is of, and a class, a user-defined type or an enumeration is a symbol of the session that
// declared it, with the members and the program it holds: a table every session of the process shares, with such a type in a key, holds each session
// that was ever planned over for as long as the process lives. A plan over such a type is kept with it instead - the first of the types that is not
// shared, held weakly, and what is kept with it holds the type, which is what a weak key allows - and a plan over the types every session shares (the
// intrinsic ones, and arrays of them) is kept once, for all.
internal sealed class PlanScopes<TPlans> where TPlans : class, new()
{
    private readonly TPlans _shared = new();
    private readonly ConditionalWeakTable<VBType, TPlans> _owned = new();

    public TPlans Shared => _shared;

    // the plans of the types given: the shared ones when every type is, else those kept with the one that is not. Two that are not, and are not the same
    // type, are kept nowhere (null): one of them may outlive every session - a type of the standard library - and would hold the other.
    public TPlans? Of(VBType first, VBType? second = null)
    {
        var owner = OwnerOf(first);
        var other = second is null ? null : OwnerOf(second);
        if (owner is not null && other is not null && !owner.Equals(other))
        {
            return null;
        }

        owner ??= other;
        return owner is null ? _shared : _owned.GetOrCreateValue(owner);
    }

    // the type that is not shared a type is, or nothing for a type that is: an array is of its items, a Variant of what it holds.
    private static VBType? OwnerOf(VBType type)
    {
        while (true)
        {
            switch (type)
            {
                case VBArrayType array:
                    type = array.ItemType;
                    break;
                case VBVariantType variant:
                    type = variant.SubType;
                    break;
                case VBIntrinsicType or VBUnknownType:
                    return null;
                default:
                    return type;
            }
        }
    }
}
