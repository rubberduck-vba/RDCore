using System.Runtime.Versioning;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.External.Windows.Automation;

namespace RDCore.Tests.External;

/// <summary>
/// The names registered for a class (<see cref="IAutomationServer.RegisteredNamesOf"/>), as the runtime's rules for a class are given them.
/// </summary>
[TestClass]
public sealed class RegisteredNamesTests
{
    // a class with no names is not a name of no class.
    private static void AssertTells(IAutomationServer server)
    {
        CollectionAssert.AreEqual(new[] { "Lab.Held.1", "Lab.Held" }, server.RegisteredNamesOf("Lab.Held")!.ToArray());
        Assert.IsEmpty(server.RegisteredNamesOf("Lab.Unnamed")!);
        Assert.IsNull(server.RegisteredNamesOf("Lab.Nothing"));
    }

    [TestMethod]
    [TestCategory("External host")]
    public void TheNames_AreTheExternalHosts()
    {
        using var host = new HeldExternalHost();

        AssertTells(host.World.Automation);
    }

    // where RDForms hosts the forms, the platform's server is still the one that knows the machine's classes.
    [TestMethod]
    [TestCategory("External host")]
    public void TheNames_AreThePlatforms_WhereRDFormsHostsTheForms()
    {
        using var host = new HeldExternalHost();

        AssertTells(RDFormsHosting.Compose(host.World.Automation, UnavailableFormHost.Instance, new FormsOptions { Headless = true }).Automation);
    }

    // reads this machine's registry, and makes no object. Windows Script Host is a part of Windows, and registers its shell under two class identifiers.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    [DataRow("WScript.Shell")]
    [DataRow("wscript.shell.1")]
    [DataRow("WScript.Shell\\")]
    [DataRow("{72C24DD5-D70A-438B-8A42-98424B88AFB8}")]
    [DataRow("{F935DC22-1CF0-11D0-ADB9-00C04FD58A0B}")]
    public void OnWindows_AClassHasTheNamesItIsRegisteredUnder_WhicheverAsks(string name)
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);

        var names = server.RegisteredNamesOf(name)!.ToArray();

        CollectionAssert.IsSubsetOf(new[] { "WScript.Shell", "WScript.Shell.1" }, names);
        Assert.IsNull(server.RegisteredNamesOf("No.Such.Class.Quack"));
    }

    // MSXML's older name for the class that registers itself as Microsoft.XMLDOM.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void OnWindows_ANameTheClassDoesNotList_IsOneOfItsNames()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);

        CollectionAssert.Contains(server.RegisteredNamesOf("Microsoft.XMLDOM")!.ToArray(), "MSXML.DOMDocument");
    }
}
