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

        // the first time, the runtime keeps a reference for each interface it asks the object for, until the object is let go of.
        server.Advise(recordset, Substitute.For<IAutomationEventSink>());
        server.Unadvise(recordset);
        var before = apartment.Invoke(() => ReferencesTo(recordset));

        server.Advise(recordset, Substitute.For<IAutomationEventSink>());
        server.Unadvise(recordset);
        var after = apartment.Invoke(() => ReferencesTo(recordset));
        server.Release(recordset);

        Assert.AreEqual(before, after);
    }

    private static int ReferencesTo(object comObject)
    {
        var unknown = Marshal.GetIUnknownForObject(comObject);
        return Marshal.Release(unknown);
    }
}
