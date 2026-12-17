using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Memory;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// Characterization matrix for <see cref="ObjectInstance"/> — the activation record of one live
/// object, holding every instance field its class module declares. Mirrors
/// <c>RDCore.Tests.Runtime.Execution.Frames.CallStackFrameTests</c>: an instance field is
/// <see cref="ObjectInstance.Push"/>ed, and is given an address in the same
/// <see cref="ISessionStorage"/> module/global symbols and call-stack frames use when one is asked for.
/// </summary>
[TestClass]
[TestCategory("RDCore.Runtime.Execution.ObjectInstance")]
public sealed class ObjectInstanceTests
{
    private static readonly Uri Root = new("file://rdcore-test");
    private static readonly SourceRange R = SourceRange.Empty;

    private static VBClassModuleSymbol ClassModule(string name = "Class1") => new(Root, Root, name);

    private static Symbol Field(Uri moduleUri, string name)
        => new VBInstanceFieldVariableMemberSymbol(Root, moduleUri, name, R, R, VBLongType.TypeInfo, AccessModifier.Implicit);

    private static ObjectInstance Sut(VBClassModuleSymbol classModule, out ISessionStorage storage)
    {
        storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        return new ObjectInstance(new VBRuntimeObjectId(), classModule, storage);
    }

    [TestMethod]
    public void Push_ThenGetValue_ReturnsTheBoundHandle()
    {
        var classModule = ClassModule();
        var sut = Sut(classModule, out _);
        var field = Field(classModule.Uri, "State");
        var value = new VBLongValue(5);

        sut.Push(field, value);

        // the field's cell holds the value: a cell of its own, which a field of a scalar type holds as a payload.
        Assert.AreEqual(value.Handle.Value, sut.GetValue(field).Value);
    }

    [TestMethod]
    public void Push_ThenTryResolve_ReturnsTheBoundHandle()
    {
        var classModule = ClassModule();
        var sut = Sut(classModule, out _);
        var field = Field(classModule.Uri, "State");
        var value = new VBLongValue(5);

        sut.Push(field, value);

        Assert.IsTrue(sut.TryResolve(field, out var handle));
        Assert.AreEqual(value.Handle.Value, handle!.Value);
    }

    [TestMethod]
    public void TryResolve_UndeclaredSymbol_ReturnsFalse()
    {
        var classModule = ClassModule();
        Assert.IsFalse(Sut(classModule, out _).TryResolve(Field(classModule.Uri, "State"), out _));
    }

    [TestMethod]
    public void GetValue_UndeclaredSymbol_Throws()
    {
        var classModule = ClassModule();
        Assert.ThrowsExactly<KeyNotFoundException>(() => Sut(classModule, out _).GetValue(Field(classModule.Uri, "State")));
    }

    [TestMethod]
    public void Push_TheSameSymbolTwice_Throws()
        // a compile-time DuplicateDeclaration should never reach a single instance at runtime.
    {
        var classModule = ClassModule();
        var sut = Sut(classModule, out _);
        var field = Field(classModule.Uri, "State");
        sut.Push(field, new VBLongValue(1));

        Assert.ThrowsExactly<InvalidOperationException>(() => sut.Push(field, new VBLongValue(2)));
    }

    [TestMethod]
    public void Push_DifferentSymbols_GetDistinctAddresses()
    {
        var classModule = ClassModule();
        var sut = Sut(classModule, out _);
        var first = Field(classModule.Uri, "First");
        var second = Field(classModule.Uri, "Second");

        sut.Push(first, new VBLongValue(1));
        sut.Push(second, new VBByteValue(2));

        Assert.AreNotSame(sut.GetValue(first), sut.GetValue(second));
    }

    [TestMethod]
    public void ReleaseAll_FreesEveryField_NotJustUnlinksThem()
    {
        var classModule = ClassModule();
        var sut = Sut(classModule, out var storage);
        var field = Field(classModule.Uri, "State");
        sut.Push(field, new VBLongValue(5));
        Assert.IsTrue(sut.TryGetAddress(field, out var address));
        Assert.IsTrue(storage.TryRead(address, out _), "the field is bound at its address");

        sut.ReleaseAll();

        Assert.IsFalse(sut.TryResolve(field, out _));
        // the address is genuinely free again in the underlying storage, not just unlinked here.
        Assert.IsFalse(storage.TryRead(address, out _));
    }

    // a Long is held as a payload cell, which knows the address it is bound at; a Variant holding a String is not.
    [TestMethod]
    [DataRow(false, DisplayName = "a Long")]
    [DataRow(true, DisplayName = "a Variant")]
    public void TryGetAddress_IsTheSameAddressEachTime_WhereTheFieldsBindingIs(bool variant)
    {
        var classModule = ClassModule();
        var sut = Sut(classModule, out var storage);
        var field = Field(classModule.Uri, "State");
        sut.Push(field, variant ? new VBVariantValue(new VBStringValue("x")) : new VBLongValue(5));
        var before = sut.GetValue(field);

        Assert.IsTrue(sut.TryGetAddress(field, out var first));
        Assert.IsTrue(sut.TryGetAddress(field, out var second));

        Assert.AreEqual(first, second);
        Assert.IsTrue(storage.TryRead(first, out var bound));
        Assert.AreSame(before, bound, "the field is bound at its address as the binding it was before it had one");
        Assert.AreSame(before, sut.GetValue(field));
    }

    [TestMethod]
    public void TryGetBinding_IsNone_UntilTheFieldsBindingIsAskedFor_ThenIsThatBinding()
    {
        var classModule = ClassModule();
        var sut = Sut(classModule, out _);
        var field = Field(classModule.Uri, "State");
        sut.Push(field, new VBLongValue(0));

        // a field holds its initial value, which holds no object, until something asks for its binding.
        Assert.IsFalse(sut.TryGetBinding(field, out _));

        var binding = sut.GetValue(field);

        Assert.IsTrue(sut.TryGetBinding(field, out var made));
        Assert.AreSame(binding, made);
        Assert.AreSame(binding, sut.GetValue(field), "the binding made is the field's from then on");
    }

    [TestMethod]
    public void TryResolve_ByIndex_IsTheBindingOfTheFieldAtThatIndexInFields()
    {
        var classModule = ClassModule();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var first = Field(classModule.Uri, "First");
        var counter = new VBLocalVariableSymbol(Root, classModule.Uri, "Counter", ScopeKind.Local, R, R, IsStatic: true, ResolvedType: VBLongType.TypeInfo);
        var second = Field(classModule.Uri, "Second");

        // a field of the class's layout, then a Static local of a member and a field the class was given since: the object holds the Static, but it is
        // none of its Fields.
        var sut = new ObjectInstance(new VBRuntimeObjectId(), new ObjectLayout(classModule, storage, table: null, [first], _ => new VBLongValue(1)));
        sut.Push(counter, new VBLongValue(7));
        sut.Push(second, new VBLongValue(2));

        CollectionAssert.AreEqual(new[] { first, second }, sut.Fields.ToArray());
        Assert.IsTrue(sut.TryResolve(0, out var atFirst));
        Assert.IsTrue(sut.TryResolve(1, out var atSecond));
        Assert.AreSame(sut.GetValue(first), atFirst);
        Assert.AreSame(sut.GetValue(second), atSecond);
        Assert.IsFalse(sut.TryResolve(2, out _), "no field is at an index past Fields");
    }

    [TestMethod]
    public void TwoInstancesOfTheSameClass_GetIndependentBindingsForTheSameDeclaredField()
        // the whole point: the "same" declared field, on two separate instances, must never alias.
    {
        var classModule = ClassModule();
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var field = Field(classModule.Uri, "State");
        var first = new ObjectInstance(new VBRuntimeObjectId(), classModule, storage);
        var second = new ObjectInstance(new VBRuntimeObjectId(), classModule, storage);
        var firstValue = new VBLongValue(1);
        var secondValue = new VBLongValue(2);

        first.Push(field, firstValue);
        second.Push(field, secondValue);

        Assert.AreEqual(firstValue.Handle.Value, first.GetValue(field).Value);
        Assert.AreEqual(secondValue.Handle.Value, second.GetValue(field).Value);

        first.GetValue(field).SetValue(Substitute.For<IRuntimeSymbolResolver>(), new VBLongValue(42).RuntimeValue);

        Assert.AreEqual(42, first.GetValue(field).Value.BoxedValue);
        Assert.AreEqual(2, second.GetValue(field).Value.BoxedValue, "unaffected by the write to the other instance");
    }

    [TestMethod]
    public void ClassModule_IsTheClassAsTheTableDeclaresIt_EachTimeTheTableChanges()
    {
        var table = new SymbolTable();
        var created = ClassModule();
        table.TryAdd(created, created.ScopeKind);
        var storage = new SessionStorage(new SessionMemory(new FreeListManager(), PointerSize.x86));
        var sut = new ObjectInstance(new VBRuntimeObjectId(), new ObjectLayout(created, storage, table, [], _ => new VBLongValue(0)));
        Assert.AreSame(created, sut.ClassModule, "the class is read, and kept, before the table changes");

        var edited = created with { };
        table.Replace(edited, edited.ScopeKind);
        Assert.AreSame(edited, sut.ClassModule);

        table.Remove(edited, edited.ScopeKind);
        Assert.AreSame(created, sut.ClassModule, "a class the table no longer declares is the one the object was created as");

        var again = created with { };
        table.TryAdd(again, again.ScopeKind);
        Assert.AreSame(again, sut.ClassModule);
    }
}
