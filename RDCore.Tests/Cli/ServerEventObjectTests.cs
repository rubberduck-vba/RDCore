using RDCore.CLI.Host.Handlers;
using RDCore.External.Automation;
using RDCore.Runtime.Execution;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The objects a server's event passes are let go of once the event is handled, unless the program keeps them: a server that ends when nobody holds an object of
/// it, as Excel does after <c>Quit</c>, ends when the program is done with it.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.9 WithEvents")]
public sealed class ServerEventObjectTests
{
    private static ParameterDescription Part(string name) => new() { Name = name, Type = "Part", IsByVal = true };

    private static readonly LibraryDescription Rig = new()
    {
        Name = "Rig",
        Classes =
        [
            new ClassDescription
            {
                Name = "Valve",
                ProgId = "Rig.Valve",
                IsCreatable = true,
                Members =
                [
                    new MemberDescription { Name = "Join", Kind = MemberKind.Method, Type = "String" },
                    new MemberDescription { Name = "Held", Kind = MemberKind.Method, Type = "Long" },
                ],
                Events =
                [
                    new EventDescription { Name = "Joining", Parameters = [Part("Item")] },
                    new EventDescription { Name = "Joined", Parameters = [Part("Item"), Part("Other")] },
                    new EventDescription { Name = "Listed", Parameters = [new ParameterDescription { Name = "Items", Type = "Variant", IsByVal = true }] },
                ],
            },
            new ClassDescription { Name = "Part", Members = [new MemberDescription { Name = "Label", Kind = MemberKind.Method, Type = "String" }] },
        ],
    };

    private sealed class RigPart(string label)
    {
        public string Label() => label;
    }

    // raises three events in one call, each with new objects of its own: one, two, and an array of two.
    private sealed class Valve(FakeServer server)
    {
        public string Join()
        {
            server.Raise(this, "Joining", [server.Hand("a")]);
            server.Raise(this, "Joined", [server.Hand("b"), server.Hand("c")]);
            server.Raise(this, "Listed", [new[] { new UnknownWrapper(server.Hand("d")), new UnknownWrapper(server.Hand("e")) }]);
            return "joined";
        }

        public int Held() => server.HeldParts.Count;
    }

    private sealed class FakeServer : IAutomationServer
    {
        private readonly Dictionary<object, IAutomationEventSink> _sinks = new(ReferenceEqualityComparer.Instance);

        // the parts handed to the session that it has not let go of.
        public HashSet<object> HeldParts { get; } = new(ReferenceEqualityComparer.Instance);

        public int Handed { get; private set; }

        public object Hand(string label)
        {
            var part = new RigPart(label);
            _ = HeldParts.Add(part);
            Handed++;
            return part;
        }

        public void Raise(object source, string name, object?[] arguments)
            => _sinks[source].OnEvent(new AutomationEvent(name, arguments, isSynchronous: true, _ => { }));

        public bool IsAvailable => true;

        public object CreateObject(string progId) => new Valve(this);

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            Assert.IsTrue(target is Valve || HeldParts.Contains(target), "a part that was let go of is called");
            return target.GetType().InvokeMember(
                member, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase | BindingFlags.InvokeMethod, null, target, arguments, CultureInfo.InvariantCulture);
        }

        public string? ClassNameOf(object target) => target is Valve ? "Rig.Valve" : "Rig.Part";

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink) => _sinks[source] = sink;

        public void Unadvise(object source) => _ = _sinks.Remove(source);

        public void Release(object handle) => _ = HeldParts.Remove(handle);
    }

    private static (string, string)[] Classes(string[] handler) =>
    [
        ("Watcher", ClassModule("Watcher",
        [
            "Private WithEvents Source As Rig.Valve",
            "Public Sub Watch(ByVal valve As Rig.Valve)",
            "    Set Source = valve",
            "End Sub",
            .. handler,
        ])),
    ];

    private static string Program(params string[] lines) => string.Join("\r\n",
    [
        "Attribute VB_Name = \"Program\"",
        "Public Kept As Rig.Part",
        "Public Sub Main()",
        "    Dim valve As New Rig.Valve",
        "    Dim watcher As New Watcher",
        "    watcher.Watch valve",
        .. lines,
        "End Sub",
        "",
    ]);

    private static WorkspaceLibraries Libraries(FakeServer server) => new(["Rig"], new InMemoryLibrarySource(Rig), server);

    // every event of an object that is listened to is raised, whether a procedure handles it or not.
    [TestMethod]
    [DataRow(new string[0], "joined, 0 held", DisplayName = "no event is handled")]
    [DataRow(new[] { "Private Sub Source_Joining(ByVal Item As Rig.Part)", "Debug.Print Item.Label", "End Sub" }, "a|joined, 0 held", DisplayName = "one object")]
    [DataRow(new[] { "Private Sub Source_Joined(ByVal Item As Rig.Part, ByVal Other As Rig.Part)", "Debug.Print Item.Label & Other.Label", "End Sub" }, "bc|joined, 0 held",
        DisplayName = "two objects")]
    [DataRow(new[] { "Private Sub Source_Listed(ByVal Items As Variant)", "Debug.Print Items(1).Label", "End Sub" }, "e|joined, 0 held", DisplayName = "an array of objects")]
    public async Task TheObjectsAnEventPasses_AreLetGoOf_OnceItIsHandled(string[] handler, string expected)
    {
        var server = new FakeServer();

        var output = await RunAsync(Classes(handler), Program("    Debug.Print valve.Join & \", \" & valve.Held & \" held\""), Libraries(server));

        Assert.AreEqual(expected, string.Join("|", output));
        Assert.AreEqual(5, server.Handed);
    }

    [TestMethod]
    public async Task AnObjectAHandlerKeeps_IsHeld_UntilTheProgramLetsGoOfIt()
    {
        var server = new FakeServer();

        var output = await RunAsync(Classes(["Private Sub Source_Joining(ByVal Item As Rig.Part)", "Set Kept = Item", "End Sub"]), Program(
            "    Debug.Print valve.Join & \", \" & valve.Held & \" held: \" & Kept.Label",
            "    Set Kept = Nothing",
            "    Debug.Print valve.Held & \" held\""), Libraries(server));

        CollectionAssert.AreEqual(new[] { "joined, 1 held: a", "0 held" }, output);
    }

    // the events that follow the handler that fails, or that ends the program, are raised all the same. What the handler itself held goes with the program,
    // whose wipe is what an End does.
    [TestMethod]
    [DataRow("Err.Raise 5")]
    [DataRow("End")]
    public async Task TheObjectsAnEventPasses_AreLetGoOf_WhenItsHandlerFailsOrEndsTheProgram_OnceTheProgramIsOver(string statement)
    {
        var server = new FakeServer();

        await InspectAsync(
            Classes(["Private Sub Source_Joining(ByVal Item As Rig.Part)", statement, "End Sub"]),
            Program("    Debug.Print valve.Join"),
            (sessionProvider, _, _) =>
            {
                SessionWipe.End(sessionProvider.Session);
                return Task.CompletedTask;
            },
            libraries: Libraries(server));

        Assert.AreEqual(5, server.Handed);
        Assert.IsEmpty(server.HeldParts);
    }

    // the debugger's Stop, which wipes the session, at a Stop statement of the handler, which holds the event's object then.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task TheObjectsAnEventPasses_AreLetGoOf_WhenTheProgramIsTerminatedInItsHandler(VBExecutionEngine engine)
    {
        var server = new FakeServer();

        await InspectAsync(
            Classes(["Private Sub Source_Joining(ByVal Item As Rig.Part)", "Stop", "End Sub"]),
            Program("    Debug.Print valve.Join"),
            async (sessionProvider, stopped, _) =>
            {
                Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
                Assert.HasCount(1, server.HeldParts);
                Assert.IsTrue((await new HostDebugTerminateHandler(sessionProvider).Handle(new HostDebugTerminateParams { Wipe = true }, CancellationToken.None)).Acted);
            },
            debug: true, libraries: Libraries(server), engine: engine);

        Assert.AreEqual(5, server.Handed);
        Assert.IsEmpty(server.HeldParts);
    }
}
