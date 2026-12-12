using RDCore.External.Automation;
using RDCore.External.Client;
using NSubstitute;
using RDCore.External.Protocol;
using System.Runtime.CompilerServices;

namespace RDCore.Tests.External;

[TestClass]
public sealed class SessionHostLifetimeTests
{
    private sealed class Host : ISessionObjectHost
    {
        public object? Invoke(SessionObjectCall call) => null;

        public void Release(string sessionObject, int crossings)
        {
        }
    }

    // the server is made and told of the session's object here, so that nothing of the session is on the test's stack once it returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Remember(RemoteAutomationServer server, int crossings = 1)
    {
        var host = new Host();
        for (var crossing = 0; crossing < crossings; crossing++)
        {
            server.Remember(new SessionObjectReference("session-object", host));
        }

        return new WeakReference(host);
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [TestMethod]
    public void TheHostOfAnObjectThatWasLetGoOf_IsCollectable_WhileTheServerLives()
    {
        var external = ExternalHosts.New();
        var server = new RemoteAutomationServer(external);
        var weak = Remember(server);

        external.SessionRelease!(new SessionReleaseParams { SessionObject = "session-object", Crossings = 1 });
        Collect();

        Assert.IsFalse(weak.IsAlive, "the server holds the host of an object that was let go of");
        GC.KeepAlive(server);
    }

    [TestMethod]
    public void AnObjectHandedOverTwice_KeepsItsHostUntilEveryCrossingIsAccountedFor()
    {
        var external = ExternalHosts.New();
        var server = new RemoteAutomationServer(external);
        var weak = Remember(server, 2);
        var call = new SessionInvokeParams { SessionObject = "session-object", Name = "Member" };
        var incarnation = new Incarnation(1, Substitute.For<IExternalHostProcess>());

        // two handovers are remembered; the stand-in's release accounts for one.
        external.SessionRelease!(new SessionReleaseParams { SessionObject = "session-object", Crossings = 1 });
        var answered = external.SessionInvoke!(incarnation, call);
        Collect();
        var keptAlive = weak.IsAlive;
        external.SessionRelease!(new SessionReleaseParams { SessionObject = "session-object", Crossings = 1 });
        Collect();

        Assert.IsNull(answered.Failure, "a crossing the release did not account for was dropped, and the call on its object failed");
        Assert.IsTrue(keptAlive, "the host was let go of while a crossing was not accounted for");
        Assert.IsFalse(weak.IsAlive, "the host was kept once every crossing was accounted for");
        GC.KeepAlive(server);
    }

    [TestMethod]
    public void TheHostOfAnObjectThatIsHeld_StaysReachableThroughTheServer()
    {
        var external = ExternalHosts.New();
        var server = new RemoteAutomationServer(external);
        var weak = Remember(server);

        Collect();

        Assert.IsTrue(weak.IsAlive, "the server let go of the host of an object that is held");
        GC.KeepAlive(server);
    }
}
