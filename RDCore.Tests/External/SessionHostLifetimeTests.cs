using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using NSubstitute;
using RDCore.External.Protocol;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace RDCore.Tests.External;

[TestClass]
public sealed class SessionHostLifetimeTests
{
    private sealed class Host : ISessionObjectHost
    {
        // whether a call leaves an object of the session it is handed over with in its first argument, instead of the one it was passed.
        public bool Replaces { get; init; }

        public object? Invoke(SessionObjectCall call)
        {
            if (Replaces)
            {
                call.Arguments[0] = new SessionObjectReference("session-object", this);
            }

            return null;
        }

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

    // an object is handed over once, and its server passes it back to the session: in a call of the object, or in an event.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference PassBack(ExternalHost external, RemoteAutomationServer server, IAutomationServer servers, bool byEvent, bool replaces)
    {
        var host = new Host { Replaces = replaces };
        server.Remember(new SessionObjectReference("session-object", host));
        var weak = new WeakReference(host);
        if (!byEvent)
        {
            var passed = ExternalValues.ToWire(new SessionObjectIdentity("session-object"), _ => 0);
            var incarnation = new Incarnation(1, Substitute.For<IExternalHostProcess>());
            var answered = external.SessionInvoke!(incarnation, new SessionInvokeParams { SessionObject = "session-object", Name = "Member", Arguments = [passed] });
            Assert.IsNull(answered.Failure);
            return weak;
        }

        IAutomationEventSink? raising = null;
        servers.IsAvailable.Returns(true);
        servers.CreateObject(Arg.Any<string>()).Returns(new object());
        servers.When(called => called.Advise(Arg.Any<object>(), Arg.Any<IAutomationEventSink>())).Do(call => raising = call.Arg<IAutomationEventSink>());
        server.Advise(server.CreateObject("Rig.Valve"), new Handler(weak, replaces));
        raising!.OnEvent(new AutomationEvent("Offered", [new SessionObjectIdentity("session-object")], isSynchronous: true, _ => { }));
        return weak;
    }

    // the session's handlers, which hold nothing of the session for the server to be found holding.
    private sealed class Handler(WeakReference host, bool replaces) : IAutomationEventSink
    {
        public void OnEvent(AutomationEvent raised)
        {
            if (replaces)
            {
                raised.Arguments[0] = new SessionObjectReference("session-object", (Host)host.Target!);
            }
        }
    }

    // what a server passed the session is not handed over again by being left where it was: only what the session left in its place is one crossing more.
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void AnObjectItsServerPassesBack_IsHandedOverAgain_OnlyWhenTheSessionPutsOneInItsPlace(bool byEvent, bool replaces)
    {
        var servers = Substitute.For<IAutomationServer>();
        using var external = ExternalHosts.InThisProcess(servers, UnavailableFormHost.Instance);
        var server = new RemoteAutomationServer(external);
        var weak = PassBack(external, server, servers, byEvent, replaces);

        external.SessionRelease!(new SessionReleaseParams { SessionObject = "session-object", Crossings = 1 });
        Collect();
        Assert.AreEqual(replaces, weak.IsAlive, "the object is held after as many crossings as it was handed over");

        external.SessionRelease!(new SessionReleaseParams { SessionObject = "session-object", Crossings = 1 });
        Collect();
        Assert.IsFalse(weak.IsAlive, "the object is held once every crossing is accounted for");
        GC.KeepAlive(server);
    }

    // a variable that holds an object of the program's, given to a member by reference: the server reads the object and lets go of it before the call returns,
    // and what the variable holds is still the object it was given.
    [TestMethod]
    public void AnObjectPassedByReference_LeftWhereItWas_IsTheArgumentStill_ThoughItWasLetGoOf()
    {
        var servers = Substitute.For<IAutomationServer>();
        servers.IsAvailable.Returns(true);
        servers.CreateObject(Arg.Any<string>()).Returns(new object());
        using var external = ExternalHosts.InThisProcess(servers, UnavailableFormHost.Instance);
        var server = new RemoteAutomationServer(external);
        var given = new SessionObjectReference("session-object", new Host());
        object?[] arguments = [given];

        _ = server.Invoke(server.CreateObject("Rig.Valve"), "AddItem", AutomationInvocation.Method, arguments, [true], CultureInfo.InvariantCulture);

        Assert.AreSame(given, arguments[0]);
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
