using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.External.Interaction;

namespace RDCore.Tests.External;

/// <summary>
/// A form's <c>StartUpPosition</c> written in code reaches the host that made the form: through the routing host of an external host, and over the wire to an
/// external host, over a named pipe (Slow). The form hosts are stand-ins: these run on any platform.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class StartUpPositionHostingTests
{
    [TestMethod]
    public void TheRoutingHost_PassesStartUpPosition_ToTheHostOfTheForm()
    {
        var userForms = Substitute.For<IFormHost>();
        var (_, forms) = RDFormsHosting.Compose(UnavailableAutomationServer.Instance, userForms, ProgramCoercion.Of, new FormsOptions { Headless = true });
        var form = new object();

        forms.SetStartUpPosition(form, FormStartUpPosition.CenterScreen);

        userForms.Received(1).SetStartUpPosition(form, FormStartUpPosition.CenterScreen);
    }

    // Manual is the enum's zero and WindowsDefault is not: a position lost on the way reads as the one and not the other.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(FormStartUpPosition.Manual)]
    [DataRow(FormStartUpPosition.WindowsDefault)]
    public void StartUpPosition_ReachesTheExternalHostsForm(FormStartUpPosition position)
    {
        var forms = Substitute.For<IFormHost>();
        var form = new object();
        forms.Create(Arg.Any<FormDefinition>()).Returns(form);
        using var host = ExternalHostFirstWindowTests.HostOf(forms, Substitute.For<IUserInteraction>());
        IFormHost servers = new RemoteAutomationServer(host);
        var remote = servers.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty));

        servers.SetStartUpPosition(remote, position);

        forms.Received(1).SetStartUpPosition(form, position);
    }
}
