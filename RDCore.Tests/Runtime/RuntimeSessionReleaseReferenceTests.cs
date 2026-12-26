using NSubstitute;
using RDCore.Runtime.Execution;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests.Runtime;

/// <summary>
/// Characterization matrix for <see cref="IRuntimeSession.ReleaseReference"/> — the only correct way
/// to drop an object reference: it bundles <c>ISessionObjects.RemoveRef</c>/<c>TryRemoveObject</c>
/// with <c>ISessionSymbols.DestroyInstance</c> so a reference count reaching zero can never leave an
/// instance's field storage allocated forever.
/// </summary>
[TestClass]
public sealed class RuntimeSessionReleaseReferenceTests
{
    private static readonly Uri Root = new("file://rdcore-test");
    private static readonly SourceRange R = SourceRange.Empty;

    private sealed class Provider(Symbol[] symbols) : ISymbolProvider
    {
        public IEnumerable<Symbol> ProvideSymbols() => symbols;
    }

    private static IRuntimeSession ComposeSession(params Symbol[] symbols)
        => RuntimeSessionComposer.Compose(new RuntimeEnvironmentProfile(Is64Bit: true, 0, 1252, false), new Provider(symbols));

    private static VBClassModuleSymbol ClassModule(string name = "Class1") => new(Root, Root, name);

    private static VBInstanceFieldVariableMemberSymbol Field(Uri moduleUri, string name)
        => new(Root, moduleUri, name, R, R, VBLongType.TypeInfo, AccessModifier.Implicit);

    private static IBindingHandle Handle() => Substitute.For<IBindingHandle>();

    [TestMethod]
    public void ReleaseReference_LastReference_DestroysTheObject_AndFreesItsInstanceStorage()
    {
        var classModule = ClassModule();
        var field = Field(classModule.Uri, "State");
        var session = ComposeSession(classModule, field);
        var objectId = session.Objects.CreateObject();
        session.Symbols.CreateInstance(objectId, classModule);
        var handle = Handle();
        session.Objects.AddRef(objectId, handle);

        var destroyed = session.ReleaseReference(objectId, handle);

        Assert.IsTrue(destroyed);
        Assert.IsFalse(session.Symbols.TryGetInstance(objectId, out _), "the instance's storage must be freed, not just forgotten by Objects");
    }

    [TestMethod]
    public void ReleaseReference_OneOfSeveralReferences_DoesNotDestroyTheObject()
    {
        var classModule = ClassModule();
        var session = ComposeSession(classModule);
        var objectId = session.Objects.CreateObject();
        session.Symbols.CreateInstance(objectId, classModule);
        var first = Handle();
        var second = Handle();
        session.Objects.AddRef(objectId, first);
        session.Objects.AddRef(objectId, second);

        var destroyed = session.ReleaseReference(objectId, first);

        Assert.IsFalse(destroyed);
        Assert.IsTrue(session.Symbols.TryGetInstance(objectId, out _), "still referenced by 'second' - must stay alive");
    }

    [TestMethod]
    public void ReleaseReference_UnreferencedObject_DestroysIt()
        // CreateObject starts with zero roots - releasing a reference that was never added still
        // finds the count already at zero and tears the (never-referenced) object down.
    {
        var classModule = ClassModule();
        var session = ComposeSession(classModule);
        var objectId = session.Objects.CreateObject();
        session.Symbols.CreateInstance(objectId, classModule);

        var destroyed = session.ReleaseReference(objectId, Handle());

        Assert.IsTrue(destroyed);
        Assert.IsFalse(session.Symbols.TryGetInstance(objectId, out _));
    }

    [TestMethod]
    public void ReleaseReference_UnknownObject_ReturnsFalse_DoesNotThrow()
        => Assert.IsFalse(ComposeSession().ReleaseReference(new(), Handle()));

    // enough objects alive together that some are in the way of others wherever the session looks first: each is found with its own instance and its own
    // count, asked for in turn, whichever of them were destroyed.
    [TestMethod]
    public void ManyObjects_DestroyedOneByOne_LeaveTheOthersTheirInstancesAndCounts()
    {
        var classModule = ClassModule();
        var session = ComposeSession(classModule);
        var made = Enumerable.Range(0, 40).Select(number =>
        {
            var id = session.Objects.CreateObject();
            var instance = session.Symbols.CreateInstance(id, classModule);
            var holders = Enumerable.Range(0, 1 + number % 3).Select(_ => Handle()).ToArray();
            foreach (var holder in holders)
            {
                session.Objects.AddRef(id, holder);
            }

            return (Id: id, Instance: instance, Holders: holders);
        }).ToArray();

        // every third first, then every third of the others: neither the order they were made in nor its reverse.
        var order = Enumerable.Range(0, made.Length).OrderBy(number => number % 3).ToArray();
        for (var gone = 0; gone <= order.Length; gone++)
        {
            for (var at = 0; at < order.Length; at++)
            {
                var (id, instance, holders) = made[order[at]];
                var found = session.Symbols.TryGetInstance(id, out var live);

                Assert.AreEqual(at >= gone, found, $"object {order[at]}, {gone} destroyed");
                Assert.AreSame(at >= gone ? instance : null, live, $"object {order[at]}, {gone} destroyed");
                Assert.AreEqual(at >= gone ? holders.Length : 0, session.Objects.RefCount(id), $"object {order[at]}, {gone} destroyed");
            }

            if (gone < order.Length)
            {
                var (id, _, holders) = made[order[gone]];
                foreach (var holder in holders)
                {
                    Assert.AreEqual(ReferenceEquals(holder, holders[^1]), session.ReleaseReference(id, holder), $"object {order[gone]}");
                }
            }
        }
    }

    // an object made after one was destroyed starts with nothing of it.
    [TestMethod]
    public void CreateObject_AfterOneIsDestroyed_HasNoInstanceUntilItIsGivenOne()
    {
        var classModule = ClassModule();
        var session = ComposeSession(classModule);
        var first = session.Objects.CreateObject();
        session.Symbols.CreateInstance(first, classModule);
        Assert.IsTrue(session.ReleaseReference(first, Handle()));

        var second = session.Objects.CreateObject();

        Assert.IsFalse(session.Symbols.TryGetInstance(second, out _));
        var instance = session.Symbols.CreateInstance(second, classModule);
        Assert.IsTrue(session.Symbols.TryGetInstance(second, out var live));
        Assert.AreSame(instance, live);
        Assert.IsFalse(session.Symbols.TryGetInstance(first, out _));
    }

    // an object whose creation failed gives its instance back before its identity: the identity is still an object's in between.
    [TestMethod]
    public void DestroyInstance_BeforeTheObjectIsRemoved_LeavesTheObjectToBeRemoved()
    {
        var classModule = ClassModule();
        var session = ComposeSession(classModule);
        var objectId = session.Objects.CreateObject();
        session.Symbols.CreateInstance(objectId, classModule);

        Assert.IsTrue(session.Symbols.DestroyInstance(objectId));

        Assert.IsFalse(session.Symbols.TryGetInstance(objectId, out _));
        Assert.IsTrue(session.Objects.TryRemoveObject(objectId));
        Assert.IsFalse(session.Objects.TryRemoveObject(objectId));
    }

    // a wipe forgets the references first, then the instances, and an object made after it is as new.
    [TestMethod]
    public void ClearThenResetStorage_ForgetTheReferences_ThenTheInstances()
    {
        var classModule = ClassModule();
        var field = Field(classModule.Uri, "State");
        var session = ComposeSession(classModule, field);
        var objectId = session.Objects.CreateObject();
        var instance = session.Symbols.CreateInstance(objectId, classModule);
        var handle = Handle();
        session.Objects.AddRef(objectId, handle);

        session.Objects.Clear();

        Assert.AreEqual(0, session.Objects.RefCount(objectId));
        Assert.IsFalse(session.Objects.TryBeginTerminate(objectId), "no Terminate runs for an object of a program that ended");
        Assert.IsTrue(session.Symbols.TryGetInstance(objectId, out _));

        session.Symbols.ResetStorage();

        Assert.IsFalse(session.Symbols.TryGetInstance(objectId, out _));
        Assert.IsFalse(instance.TryResolve(field, out _));
        var next = session.Objects.CreateObject();
        Assert.AreEqual(0, session.Objects.RefCount(next));
        Assert.IsFalse(session.Objects.IsHeldBy(next, handle));
        Assert.IsFalse(session.Symbols.TryGetInstance(next, out _));
    }

    // an instance is kept with what the session keeps of its object already: giving a thousand objects theirs makes the instances, and nothing beside them.
    [TestMethod]
    public void CreateInstance_OfAThousandObjects_AllocatesTheInstancesAlone()
    {
        const int Objects = 1000;
        var classModule = ClassModule();
        var session = ComposeSession(classModule);
        var made = Enumerable.Range(0, Objects + 2).Select(_ => session.Objects.CreateObject()).ToArray();

        // the first finds the layout of the class; the second is what one instance takes.
        _ = AllocatedByInstances(session, classModule, made.AsSpan(0, 1));
        var one = AllocatedByInstances(session, classModule, made.AsSpan(1, 1));
        var all = AllocatedByInstances(session, classModule, made.AsSpan(2));

        Assert.IsGreaterThan(0L, one);
        Assert.AreEqual(Objects * one, all);
    }

    private static long AllocatedByInstances(IRuntimeSession session, VBClassModuleSymbol classModule, ReadOnlySpan<VBRuntimeObjectId> objects)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var id in objects)
        {
            _ = session.Symbols.CreateInstance(id, classModule);
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    // a release reads the session's external objects, to tell their provider: after the first read, a read is the same object.
    [TestMethod]
    public void ExternalObjects_ReadAfterTheFirstRead_IsTheSameObject()
    {
        var session = ComposeSession();
        var first = session.ExternalObjects;

        var again = session.ExternalObjects;
        for (var i = 0; i < 99; i++)
        {
            again = session.ExternalObjects;
        }

        Assert.AreSame(first, again);
    }
}
