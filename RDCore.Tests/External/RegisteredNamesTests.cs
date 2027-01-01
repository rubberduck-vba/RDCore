using System.Runtime.Versioning;
using Microsoft.Win32;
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

        AssertTells(RDFormsHosting.Compose(host.World.Automation, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { Headless = true }).Automation);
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

    // the classes this machine's registry forwards to a class that lists a name: the class, the name it lists that is registered for it where it has one,
    // and the name of the class it is forwarded to.
    [SupportedOSPlatform("windows")]
    private static IEnumerable<(string ClassId, string? Name, string ForwardedTo)> Forwarded()
    {
        static string? ValueOf(string path)
        {
            using var key = Registry.ClassesRoot.OpenSubKey(path);
            return key?.GetValue(null) as string;
        }

        using var classes = Registry.ClassesRoot.OpenSubKey("CLSID")!;
        foreach (var classId in classes.GetSubKeyNames().Where(name => Guid.TryParseExact(name, "B", out _)))
        {
            if (ValueOf($@"CLSID\{classId}\TreatAs") is { } next && ValueOf($@"CLSID\{next}\ProgID") is { } forwardedTo)
            {
                var name = ValueOf($@"CLSID\{classId}\ProgID");
                var isRegistered = name is not null && string.Equals(ValueOf($@"{name}\CLSID"), classId, StringComparison.OrdinalIgnoreCase);
                yield return (classId, isRegistered ? name : null, forwardedTo);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void AssertNames(ComAutomationServer server, string asked, string expected)
    {
        var names = server.RegisteredNamesOf(asked)!;

        Assert.IsTrue(names.Contains(expected, StringComparer.OrdinalIgnoreCase), $"{asked}: {string.Join(", ", names)}, without {expected}");
    }

    // Windows makes another class for an identifier it forwards: that one's names are the identifier's too. Makes no object.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void OnWindows_AnIdentifierThatIsForwarded_HasTheNamesOfTheClassThatIsMade()
    {
        if (Forwarded().FirstOrDefault() is not { ClassId: { } classId, ForwardedTo: { } forwardedTo })
        {
            Assert.Inconclusive("this machine forwards no class to one with a name");
            return;
        }

        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);

        AssertNames(server, classId, forwardedTo);
    }

    // two names Windows makes one class for are each other's, whichever a rule has and whichever a program gives.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void OnWindows_ANameThatIsForwarded_AndTheNameOfTheClassThatIsMade_AreNamesOfOneClass()
    {
        if (Forwarded().FirstOrDefault(known => known.Name is not null) is not { Name: { } name, ForwardedTo: { } forwardedTo })
        {
            Assert.Inconclusive("this machine forwards no class with a name to another");
            return;
        }

        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);

        AssertNames(server, name, forwardedTo);
        AssertNames(server, forwardedTo, name);
    }
}
