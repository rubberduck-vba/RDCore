using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Windows.Automation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RDCore.Tests.External;

/// <summary>
/// Listening to a COM object's events, then not, leaves the object with the references it had: one more keeps a server that ends when nobody holds an object of
/// it, as Excel does after <c>Quit</c>, from ending.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.9 WithEvents")]
[SupportedOSPlatform("windows")]
public sealed class EventSubscriptionTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void AnObjectThatWasListenedTo_IsHeldAsManyTimesAsBefore()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        var recordset = server.CreateObject("ADODB.Recordset");
        var before = apartment.Invoke(() => ReferencesTo(recordset));

        server.Advise(recordset, Substitute.For<IAutomationEventSink>());
        var listenedTo = apartment.Invoke(() => ReferencesTo(recordset));
        server.Unadvise(recordset);
        var after = apartment.Invoke(() => ReferencesTo(recordset));
        server.Release(recordset);

        Assert.IsGreaterThan(before, listenedTo, "the object is listened to");
        Assert.AreEqual(before, after);
    }

    private static int ReferencesTo(object comObject)
    {
        var unknown = Marshal.GetIUnknownForObject(comObject);
        return Marshal.Release(unknown);
    }
}
