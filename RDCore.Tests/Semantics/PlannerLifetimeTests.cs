using RDCore.Runtime.LanguageCore.Plans;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using System.Runtime.CompilerServices;

namespace RDCore.Tests.Semantics;

/// <summary>
/// The planners' tables are the process's, and a type a session declares leads to the whole session: a plan over such a type holds it no longer than the
/// session does. <c>PlannerCacheLifetimeTests</c> checks the same of whole sessions.
/// </summary>
[TestClass]
public sealed class PlannerLifetimeTests
{
    private static readonly Uri Root = TestUri.WorkspaceRoot();

    // a type that outlives every session, as a class of the standard library does.
    private static readonly VBType Library = new VBClassType(new VBClassModuleSymbol(Root, Root, "Library"), []);

    private static readonly (string Planned, Action<VBType> Plan)[] Plans =
    [
        ("a let-coercion to it", type => ConversionPlanner.ForValue(VBObjectType.TypeInfo, type)),
        ("a let-coercion from it", type => ConversionPlanner.ForValue(type, VBLongType.TypeInfo)),
        ("a let-coercion to an array of it", type => ConversionPlanner.ForValue(VBObjectType.TypeInfo, new VBResizableArrayType(type))),
        ("a let-coercion from it to a type that outlives it", type => ConversionPlanner.ForValue(type, Library)),
        ("a let-coercion to it from a type that outlives it", type => ConversionPlanner.ForValue(Library, type)),
        ("an operation with it on the left", type => OperationPlanner.ForValues(Tokens.CompareIsOp, type, VBObjectType.TypeInfo)),
        ("an operation with it on the right", type => OperationPlanner.ForValues(Tokens.CompareIsOp, VBObjectType.TypeInfo, type)),
        ("an operation with a type that outlives it", type => OperationPlanner.ForValues(Tokens.CompareIsOp, Library, type)),
        ("an operation of it alone", type => OperationPlanner.ForValue(Tokens.LogicalNotOp, type)),
    ];

    [TestMethod]
    public void APlan_HoldsNoTypeOfASession_OnceTheSessionLetsGoOfIt()
    {
        var planned = Plans.SelectMany(plan => new[]
        {
            (plan.Planned + ", a class", Symbol: PlannedOver(plan.Plan, isClass: true)),
            (plan.Planned + ", a user-defined type", Symbol: PlannedOver(plan.Plan, isClass: false)),
        }).ToArray();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.AreEqual(string.Empty, string.Join("; ", planned.Where(each => each.Symbol.IsAlive).Select(each => each.Item1)), "what still holds its type");
    }

    // plans over a type of its own, twice, as a loop does, and returns a weak reference to the type's symbol: no local of the test holds it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference PlannedOver(Action<VBType> plan, bool isClass)
    {
        Symbol symbol;
        VBType type;
        if (isClass)
        {
            var widget = new VBClassModuleSymbol(Root, Root, "Widget");
            (symbol, type) = (widget, new VBClassType(widget, []));
        }
        else
        {
            var point = new VBUserDefinedTypeMemberSymbol(Root, Root, "Point", ScopeKind.Module, SourceRange.Empty, SourceRange.Empty, AccessModifier.Public);
            (symbol, type) = (point, new VBUserDefinedType(point, []));
        }

        plan(type);
        plan(type);
        return new WeakReference(symbol);
    }
}
