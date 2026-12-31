using RDCore.External.Automation;
using RDCore.External.Windows.Automation;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RDCore.Tests.External;

/// <summary>
/// A late-bound call to an object of a COM server: what is asked of the object to make it, each question being a round trip to the server's process, and whose
/// dispatch identifiers it is made with.
/// </summary>
[TestClass]
[SupportedOSPlatform("windows")]
public sealed class DispatchCallTests
{
    private static object? Get(ComAutomationServer server, object target, string member)
        => server.Invoke(target, member, AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture);

    // the dispatch identifiers of an object are its own: two objects whose type information describes the same interface can give one name two identifiers,
    // and an identifier of the first one's is another member of the second.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void TwoObjectsThatDescribeOneInterface_AreEachCalledWithTheirOwnIdentifiers()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        var calls = new ConcurrentQueue<string>();
        var described = Guid.NewGuid();
        var first = new CountedServerObject(calls, Members("Width", "Height"), described).SeenFrom(apartment);
        var second = new CountedServerObject(calls, Members("Height", "Width"), described).SeenFrom(apartment);

        Assert.AreEqual("Width", Get(server, first, "Width"));
        Assert.AreEqual("Width", Get(server, second, "Width"));
        Assert.AreEqual("Height", Get(server, second, "Height"));
        Assert.AreEqual("Height", Get(server, first, "Height"));

        server.Release(first);
        server.Release(second);
    }

    // a cell of a worksheet is a new object each time it is asked for, and is mostly used once: a call asks it for the name's identifier, and for nothing else.
    // An object that is used again is not asked again for a name it has answered.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void AnObject_IsAskedForTheIdentifierOfEachNameOnce_AndForNothingElse()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        var calls = new ConcurrentQueue<string>();
        var cell = new CountedServerObject(calls, Members("Value", "Row"), Guid.NewGuid()).SeenFrom(apartment);

        _ = Get(server, cell, "Value");
        _ = Get(server, cell, "value");
        _ = Get(server, cell, "Row");
        server.Release(cell);

        CollectionAssert.AreEqual(
            new[] { "GetIDsOfNames Value", "Invoke Value", "Invoke Value", "GetIDsOfNames Row", "Invoke Row" },
            calls.Where(call => !call.StartsWith("QueryInterface", StringComparison.Ordinal)).ToArray(),
            string.Join(" | ", calls));
    }

    // a VARIANT a server returns or fills: Nothing is not Empty, whether it holds a null IDispatch or a null IUnknown.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void AVariantThatHoldsNoObject_IsNothing_AndAnEmptyOneIsEmpty()
    {
        var location = NativeVariant.Allocate(1);
        try
        {
            NativeVariant.Write(null, location);
            Assert.IsNull(NativeVariant.Read(location));

            NativeVariant.Write(new DispatchWrapper(null), location);
            Assert.IsNull(Assert.IsInstanceOfType<DispatchWrapper>(NativeVariant.Read(location)).WrappedObject);

            NativeVariant.Clear(location);
            NativeVariant.Write(new UnknownWrapper(null), location);
            Assert.AreEqual(13, Marshal.ReadInt16(location), "VT_UNKNOWN");
            Assert.IsNull(Assert.IsInstanceOfType<DispatchWrapper>(NativeVariant.Read(location)).WrappedObject);
        }
        finally
        {
            NativeVariant.Clear(location);
            Marshal.FreeCoTaskMem(location);
        }
    }

    // a late-bound member that returns no object, alone or as an element of the array it returns: it is Nothing, and Empty only where the server gives Empty.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void AMemberThatReturnsNoObject_ReturnsNothing_AndOneThatReturnsEmpty_ReturnsEmpty()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        var members = new Dictionary<int, (string Name, Func<object?[], object?> Call)>
        {
            [1] = ("Comment", _ => new DispatchWrapper(null)),
            [2] = ("Value", _ => null),
            [3] = ("Both", _ => new object?[] { new DispatchWrapper(null), null }),
        };
        var cell = new CountedServerObject(new ConcurrentQueue<string>(), members, Guid.NewGuid()).SeenFrom(apartment);

        var comment = Get(server, cell, "Comment");
        var value = Get(server, cell, "Value");
        var both = Assert.IsInstanceOfType<object?[]>(Get(server, cell, "Both"));
        server.Release(cell);

        Assert.IsNull(Assert.IsInstanceOfType<DispatchWrapper>(comment).WrappedObject);
        Assert.IsNull(value);
        Assert.IsNull(Assert.IsInstanceOfType<DispatchWrapper>(both[0]).WrappedObject);
        Assert.IsNull(both[1]);
    }

    // what a call with named arguments keeps of the names it asked for answers no call of a member whose name is written like one.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void ANameWrittenLikeACallWithNamedArguments_IsNoMember_AfterThatCall()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);

        var dictionary = server.CreateObject("Scripting.Dictionary");
        var named = server.Invoke(dictionary, "Exists", AutomationInvocation.Method, ["k"], [false], ["Key"], CultureInfo.InvariantCulture);
        AutomationException? failure = null;
        try
        {
            _ = server.Invoke(dictionary, "Exists(Key)", AutomationInvocation.Method, ["k"], [false], CultureInfo.InvariantCulture);
        }
        catch (AutomationException exception)
        {
            failure = exception;
        }

        server.Release(dictionary);

        Assert.AreEqual(false, named);
        Assert.IsNotNull(failure);
    }

    // the members of the names given, whose identifiers are 1 and up in the order they are given: each answers its name.
    private static Dictionary<int, (string Name, Func<object?[], object?> Call)> Members(params string[] names)
        => names.Select((name, index) => (Identifier: index + 1, Name: name))
            .ToDictionary(member => member.Identifier, member => (member.Name, (Func<object?[], object?>)(_ => member.Name)));
}
