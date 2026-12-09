using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Semantics.SetCoercion;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics;

namespace RDCore.Tests.Semantics.Runtime;

[TestClass]
[TestCategory("MS-VBAL 5.5.2.2 Set-coercion")]
public sealed class SetCoercionRuntimeSemanticsTests
{
    private static readonly Uri Root = new("file://rdcore-test");
    private static readonly ExpressionNode ThrowawayExpression =
        new LiteralExpressionNode(new(TestUri.TestModuleUri().AbsolutePath, [1]), TestLocations.TestLocation, VBUnknownType.TypeInfo.DefaultValue);

    private sealed class Provider(Symbol[] symbols) : ISymbolProvider
    {
        public IEnumerable<Symbol> ProvideSymbols() => symbols;
    }

    private static IRuntimeSession ComposeSession(params Symbol[] symbols)
        => RuntimeSessionComposer.Compose(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), new Provider(symbols));

    private static SetCoercionRuntimeSemantics Sut() => new(Substitute.For<IErrorDetailsRecorder>());

    private static VBObjectValue CreateInstance(IRuntimeSession session, VBClassModuleSymbol classModule)
    {
        var objectId = session.Objects.CreateObject();
        session.Symbols.CreateInstance(objectId, classModule);
        return new VBObjectValue(objectId);
    }

    [TestMethod]
    public void NothingSource_ClassDestination_SucceedsAsNothing()
    {
        var widget = new VBClassModuleSymbol(Root, Root, "Widget");
        var session = ComposeSession(widget);

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, VBObjectValue.Nothing, new VBClassType(widget, []));

        Assert.IsTrue(result.IsSuccess, result.ErrorInfo?.Description);
        Assert.IsInstanceOfType<VBObjectValue>(result.Result);
        Assert.IsTrue(((VBObjectValue)result.Result!).IsNothing());
    }

    [TestMethod]
    public void NothingSource_ObjectDestination_SucceedsAsNothing()
    {
        var session = ComposeSession();

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, VBObjectValue.Nothing, VBObjectType.TypeInfo);

        Assert.IsTrue(result.IsSuccess, result.ErrorInfo?.Description);
        Assert.IsTrue(((VBObjectValue)result.Result!).IsNothing());
    }

    [TestMethod]
    public void NothingSource_VariantDestination_SucceedsAsNothing()
    {
        var session = ComposeSession();

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, VBObjectValue.Nothing, VBVariantType.TypeInfo);

        Assert.IsTrue(result.IsSuccess, result.ErrorInfo?.Description);
        Assert.IsInstanceOfType<VBVariantValue>(result.Result);
    }

    [TestMethod]
    public void SameClassSource_ClassDestination_SucceedsAsCopyOfReference()
    {
        var widget = new VBClassModuleSymbol(Root, Root, "Widget");
        var session = ComposeSession(widget);
        var instance = CreateInstance(session, widget);

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, instance, new VBClassType(widget, []));

        Assert.IsTrue(result.IsSuccess, result.ErrorInfo?.Description);
        Assert.AreEqual(instance.Value, ((VBObjectValue)result.Result!).Value);
    }

    [TestMethod]
    public void DifferentIncompatibleClassSource_ClassDestination_IsTypeMismatch()
    {
        var widget = new VBClassModuleSymbol(Root, Root, "Widget");
        var gadget = new VBClassModuleSymbol(Root, Root, "Gadget");
        var session = ComposeSession(widget, gadget);
        var instance = CreateInstance(session, widget);

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, instance, new VBClassType(gadget, []));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual((int)VBRuntimeErrorId.TypeMismatch, result.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void AnyClassSource_ObjectDestination_Succeeds()
    {
        var widget = new VBClassModuleSymbol(Root, Root, "Widget");
        var session = ComposeSession(widget);
        var instance = CreateInstance(session, widget);

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, instance, VBObjectType.TypeInfo);

        Assert.IsTrue(result.IsSuccess, result.ErrorInfo?.Description);
    }

    [TestMethod]
    public void AnyClassSource_VariantDestination_Succeeds()
    {
        var widget = new VBClassModuleSymbol(Root, Root, "Widget");
        var session = ComposeSession(widget);
        var instance = CreateInstance(session, widget);

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, instance, VBVariantType.TypeInfo);

        Assert.IsTrue(result.IsSuccess, result.ErrorInfo?.Description);
        Assert.IsInstanceOfType<VBVariantValue>(result.Result);
    }

    [TestMethod]
    public void NonObjectSource_ClassDestination_IsObjectRequired()
    {
        var widget = new VBClassModuleSymbol(Root, Root, "Widget");
        var session = ComposeSession(widget);

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, new VBLongValue(5), new VBClassType(widget, []));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual((int)VBRuntimeErrorId.ObjectRequired, result.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void NonObjectSource_ObjectDestination_IsObjectRequired()
    {
        var session = ComposeSession();

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, new VBLongValue(5), VBObjectType.TypeInfo);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual((int)VBRuntimeErrorId.ObjectRequired, result.ErrorInfo!.ErrorId);
    }

    [TestMethod]
    public void ImplementingClassSource_InterfaceClassDestination_Succeeds()
        // closes the loop this class's own remarks documented as a known limitation: Supertypes only
        // ever matched an exact same class until VBClassModuleSymbol.ImplementedInterfaces existed.
        // Widget Implements IWidget - an instance of Widget must now Set-coerce to IWidget's own
        // declared type, not just to Widget's.
    {
        var iWidget = new VBClassModuleSymbol(Root, Root, "IWidget");
        var widget = new VBClassModuleSymbol(Root, Root, "Widget") { ImplementedInterfaces = [iWidget] };
        var session = ComposeSession(iWidget, widget);
        var instance = CreateInstance(session, widget);

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, instance, VBClassType.FromClassModule(iWidget));

        Assert.IsTrue(result.IsSuccess, result.ErrorInfo?.Description);
    }

    // a reference alone Set-coerces exactly when a value of it does (MS-VBAL §5.5.2.2.1), and asking allocates nothing: to the class of its object, to an
    // interface the class implements, or that one of its interfaces does, to Object and to Variant; Nothing to any of them.
    [TestMethod]
    public void AReference_SetCoerces_WhenItsValueDoes_WithNothingAllocated()
    {
        var root = new VBClassModuleSymbol(Root, Root, "IRoot");
        var shape = new VBClassModuleSymbol(Root, Root, "IShape") { ImplementedInterfaces = [root] };
        var widget = new VBClassModuleSymbol(Root, Root, "Widget") { ImplementedInterfaces = [shape] };
        var gadget = new VBClassModuleSymbol(Root, Root, "Gadget");
        var session = ComposeSession(root, shape, widget, gadget);
        var instance = CreateInstance(session, widget);
        (VBType Type, bool Accepted)[] destinations =
        [
            (VBClassType.FromClassModule(widget), true), (VBClassType.FromClassModule(shape), true), (VBClassType.FromClassModule(root), true),
            (VBClassType.FromClassModule(gadget), false), (VBObjectType.TypeInfo, true), (VBVariantType.TypeInfo, true),
        ];
        var sut = Sut();

        foreach (var (type, accepted) in destinations)
        {
            Assert.AreEqual(accepted, sut.SetCoerces(session, instance.Value, type), type.Name);
            Assert.AreEqual(accepted, sut.EvaluateSetCoercion(session, ThrowawayExpression, instance, type).IsSuccess, type.Name);
            Assert.IsTrue(sut.SetCoerces(session, VBObjectValue.Nothing.Value, type), $"Nothing, {type.Name}");
        }

        var id = instance.Value;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            foreach (var (type, _) in destinations)
            {
                _ = sut.SetCoerces(session, id, type);
            }
        }

        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [TestMethod]
    public void VariantWrappingAnObjectSource_ObjectDestination_Succeeds()
        // regression: a Variant source's own TypeInfo mirrors its wrapped value's, but the `is
        // VBObjectValue` pattern-match at the top of EvaluateSetCoercion needs the real wrapped value,
        // not the box around it - Set x = variantHoldingObject used to fall into "not an object at all"
        // (Object required) instead of recognizing the object it actually held.
    {
        var widget = new VBClassModuleSymbol(Root, Root, "Widget");
        var session = ComposeSession(widget);
        var instance = CreateInstance(session, widget);

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, new VBVariantValue(instance), VBObjectType.TypeInfo);

        Assert.IsTrue(result.IsSuccess, result.ErrorInfo?.Description);
        Assert.AreEqual(instance.Value, ((VBObjectValue)result.Result!).Value);
    }

    [TestMethod]
    public void NonObjectSource_VariantDestination_IsTypeMismatch()
        // MS-VBAL 5.5.2.2.2's own table: unlike Object/Class (Object required), a Variant destination
        // for a non-object source is specifically a Type mismatch - counterintuitive, verified directly
        // against the authoritative Microsoft Learn mirror of this exact table.
    {
        var session = ComposeSession();

        var result = Sut().EvaluateSetCoercion(session, ThrowawayExpression, new VBLongValue(5), VBVariantType.TypeInfo);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual((int)VBRuntimeErrorId.TypeMismatch, result.ErrorInfo!.ErrorId);
    }
}
