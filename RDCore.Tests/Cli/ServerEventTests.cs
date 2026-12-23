using RDCore.External.Automation;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Reflection;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// The events of an object of a library are handled by the procedures of the <c>WithEvents</c> variables that hold it (<strong>MS-VBAL §5.4.3.9</strong>). When is up to the
/// session: an event that a call raises is handled inside the call, as the server is waiting for the answer; any other is handled between two activations, when the
/// activation that was running has returned and the instruction that called it is done; and when nothing runs, as it arrives.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.4.3.9 WithEvents")]
public sealed class ServerEventTests
{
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
                    new MemberDescription
                    {
                        Name = "Tap", Kind = MemberKind.Method, Type = "String",
                        Parameters = [new ParameterDescription { Name = "Amount", Type = "Long", IsByVal = true }],
                    },
                    new MemberDescription { Name = "Gate", Kind = MemberKind.Method },
                    new MemberDescription
                    {
                        Name = "Offer", Kind = MemberKind.Method, Type = "String",
                        Parameters = [new ParameterDescription { Name = "Item", Type = "Object", IsByVal = true }],
                    },
                    new MemberDescription { Name = "Ask", Kind = MemberKind.Method, Type = "String" },
                    new MemberDescription { Name = "AskWithAList", Kind = MemberKind.Method, Type = "String" },
                ],
                Events =
                [
                    new EventDescription
                    {
                        Name = "Spilled",
                        Parameters = [new ParameterDescription { Name = "Amount", Type = "Long", IsByVal = true }, new ParameterDescription { Name = "Cancel", Type = "Boolean" }],
                    },
                    new EventDescription { Name = "Offered", Parameters = [new ParameterDescription { Name = "Item", Type = "Object" }] },
                    new EventDescription
                    {
                        Name = "Asked",
                        Parameters = [new ParameterDescription { Name = "Tag", Type = "Variant" }, new ParameterDescription { Name = "Query", Type = "String" }],
                    },
                ],
            },
        ],
    };

    private sealed class Valve
    {
        public Action<string, object?[]>? Raise { get; set; }

        public Action? Gating { get; set; }

        // raises an event during the call, as a server does when what it was asked to do is something that can be cancelled.
        public string Tap(int amount)
        {
            var arguments = new object?[] { amount, false };
            Raise?.Invoke("Spilled", arguments);
            return $"{amount} cancelled={arguments[1]}";
        }

        // raises an event that passes back the object the program gave, by reference: whether the server is left its own argument, or was given another.
        public string Offer(object item)
        {
            var arguments = new object?[] { item };
            Raise?.Invoke("Offered", arguments);
            return ReferenceEquals(item, arguments[0]) ? "its own" : "another";
        }

        // raises an event whose arguments are a number and no text at all, a null string: what the server finds in them.
        public string Ask()
        {
            var arguments = new object?[] { 1, null };
            Raise?.Invoke("Asked", arguments);
            return $"{arguments[0]}, {arguments[1] ?? "no text"}";
        }

        // raises the same event with an array in the Variant: the first element the server finds afterwards.
        public string AskWithAList()
        {
            var arguments = new object?[] { new object?[] { 1 }, null };
            Raise?.Invoke("Asked", arguments);
            return $"{((object?[])arguments[0]!)[0]}";
        }

        public void Gate() => Gating?.Invoke();
    }

    private sealed class FakeServer : IAutomationServer
    {
        private readonly Dictionary<object, IAutomationEventSink> _sinks = new(ReferenceEqualityComparer.Instance);

        public List<Valve> Created { get; } = [];

        public ManualResetEventSlim Delivered { get; } = new();

        public List<object> Unadvised { get; } = [];

        /// <summary>Set once the program is in a call to <c>Gate</c>, and waits for it.</summary>
        public TaskCompletionSource Gated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsAvailable => true;

        public object CreateObject(string progId)
        {
            var valve = new Valve();
            valve.Raise = (name, arguments) => RaiseInCall(valve, name, arguments);
            valve.Gating = () =>
            {
                // a call that takes as long as the server needs to raise an event of its own accord, and returns when that has been handled: no time decides it.
                Gated.TrySetResult();
                Delivered.Wait();
            };

            Created.Add(valve);
            return valve;
        }

        // a call that raises an event: the program waits for the call, so the event is the answer to it.
        private void RaiseInCall(Valve valve, string name, object?[] arguments)
        {
            if (_sinks.TryGetValue(valve, out var sink))
            {
                sink.OnEvent(new AutomationEvent(name, arguments, isSynchronous: true, _ => { }));
            }
        }

        // something that happens to the server that the program did not ask for.
        public void RaiseAsynchronously(Valve valve, string name, object?[] arguments)
        {
            if (_sinks.TryGetValue(valve, out var sink))
            {
                // the event's serve: this thread has no calls of the program to make, so it lets the time the runtime gives it go by. The runtime reads the
                // session again after each serve, until it is open, so how long one lasts changes nothing but how soon it reads.
                sink.OnEvent(new AutomationEvent(name, arguments, isSynchronous: false, time => Thread.Sleep(time)));
                Delivered.Set();
            }
        }

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            try
            {
                return target.GetType().InvokeMember(
                    member, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase | BindingFlags.InvokeMethod, null, target, arguments, CultureInfo.InvariantCulture);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                throw exception.InnerException;
            }
        }

        public string? ClassNameOf(object target) => "Rig.Valve";

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink) => _sinks[source] = sink;

        public void Unadvise(object source)
        {
            _ = _sinks.Remove(source);
            Unadvised.Add(source);
        }

        public void Release(object handle)
        {
        }
    }

    private static readonly (string Name, string Source)[] Classes =
    [
        ("Watcher", ClassModule(
            "Watcher",
            "Private WithEvents Source As Rig.Valve",
            "Public Sub Watch(ByVal valve As Rig.Valve)",
            "    Set Source = valve",
            "End Sub",
            "Public Sub Unwatch()",
            "    Set Source = Nothing",
            "End Sub",
            "Private Sub Source_Spilled(ByVal Amount As Long, Cancel As Boolean)",
            "    Debug.Print \"event \" & Amount",
            "    Cancel = True",
            "End Sub")),
    ];

    private static string Program(params string[] lines)
        => $"Attribute VB_Name = \"Program\"\r\nPublic Sub Settle()\r\nEnd Sub\r\nPublic Sub Main()\r\n{string.Join("\r\n", lines)}\r\nEnd Sub\r\n";

    private static WorkspaceLibraries Libraries(FakeServer server) => new(["Rig"], new InMemoryLibrarySource(Rig), server);

    [TestMethod]
    public async Task AnEventThatACallRaises_IsHandledInsideTheCall_AndWhatTheHandlerLeavesInAnArgumentIsTheServersAnswer()
    {
        var server = new FakeServer();

        var output = await RunAsync(Classes, Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "Debug.Print valve.Tap(5)"), Libraries(server));

        CollectionAssert.AreEqual(new[] { "event 5", "5 cancelled=True" }, output);
    }

    // an object of the program's a server passes to an event by reference is counted as handed to the server again only when a handler leaves another there: the
    // server's argument is left as it is otherwise, as the server lets go of it once for each time it was handed over.
    [TestMethod]
    [DataRow("Debug.Print TypeName(Item)", "its own")]
    [DataRow("Set Item = Item", "its own")]
    [DataRow("Set Item = New Widget", "another")]
    [DataRow("Set Item = Nothing", "another")]
    public async Task AnObjectOfTheProgramsAnEventPassesBack_IsHandedToTheServerAgain_OnlyWhenAHandlerLeavesAnother(string handler, string expected)
    {
        (string, string)[] classes =
        [
            ("Widget", ClassModule("Widget", "Public Value As Long")),
            ("Watcher", ClassModule(
                "Watcher",
                "Private WithEvents Source As Rig.Valve",
                "Public Sub Watch(ByVal valve As Rig.Valve)",
                "    Set Source = valve",
                "End Sub",
                "Private Sub Source_Offered(Item As Object)",
                "    " + handler,
                "End Sub")),
        ];

        var output = await RunAsync(classes, Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "Debug.Print valve.Offer(New Widget)"), Libraries(new FakeServer()));

        Assert.AreEqual(expected, output[^1]);
    }

    // a value the server cannot be given - an object of the platform's own - is told, and leaves its argument as the server passed it: the parameters after it
    // are the server's to find all the same. A parameter no handler changed is the server's argument itself, not what the session read it as.
    [TestMethod]
    [DataRow("Query = \"SELECT 1\"", "1, SELECT 1", false)]
    [DataRow("Tag = 2", "2, no text", false)]
    [DataRow("Set Tag = CreateObject(\"Scripting.Dictionary\"): Query = \"SELECT 1\"", "1, SELECT 1", true)]
    public async Task WhatAHandlerLeavesInEachParameter_IsWhatTheServerFinds_WhateverTheOthersHold(string handler, string expected, bool told)
    {
        (string, string)[] classes =
        [
            ("Watcher", ClassModule(
                "Watcher",
                "Private WithEvents Source As Rig.Valve",
                "Public Sub Watch(ByVal valve As Rig.Valve)",
                "    Set Source = valve",
                "End Sub",
                "Private Sub Source_Asked(Tag As Variant, Query As String)",
                "    " + handler,
                "End Sub")),
        ];

        var output = await RunAsync(classes, Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "Debug.Print valve.Ask()"), Libraries(new FakeServer()));

        Assert.AreEqual(expected, output[^1], string.Join(" | ", output));
        Assert.AreEqual(told, output.Any(line => line.Contains("'13'")), string.Join(" | ", output));
    }

    // the array a Variant holds is still the one the server gave after a handler writes an element of it: it is given back all the same.
    [TestMethod]
    public async Task AnElementAHandlerWritesInAnArrayInAVariant_IsWhatTheServerFinds()
    {
        (string, string)[] classes =
        [
            ("Watcher", ClassModule(
                "Watcher",
                "Private WithEvents Source As Rig.Valve",
                "Public Sub Watch(ByVal valve As Rig.Valve)",
                "    Set Source = valve",
                "End Sub",
                "Private Sub Source_Asked(Tag As Variant, Query As String)",
                "    Tag(0) = 5",
                "End Sub")),
        ];

        var output = await RunAsync(classes, Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "Debug.Print valve.AskWithAList()"), Libraries(new FakeServer()));

        CollectionAssert.AreEqual(new[] { "5" }, output);
    }

    // a late-bound object, which CreateObject gives: the WithEvents variable handles the events its class declares, which its server is asked for.
    [TestMethod]
    public async Task AnEventOfALateBoundObject_IsHandledByTheWithEventsVariableThatHoldsIt()
    {
        var server = new FakeServer();

        var output = await RunAsync(Classes, Program(
            "Dim valve As Object",
            "Set valve = CreateObject(\"Rig.Valve\")",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "Debug.Print valve.Tap(5)"), Libraries(server));

        CollectionAssert.AreEqual(new[] { "event 5", "5 cancelled=True" }, output);
    }

    [TestMethod]
    public async Task AVariableThatNoLongerHoldsTheObject_HandlesNoEventOfIt_AndTheServerIsToldToStopListening()
    {
        var server = new FakeServer();

        var output = await RunAsync(Classes, Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "watcher.Unwatch",
            "Debug.Print valve.Tap(6)"), Libraries(server));

        CollectionAssert.AreEqual(new[] { "6 cancelled=False" }, output);
        Assert.HasCount(1, server.Unadvised);
    }

    [TestMethod]
    public async Task AnEventThatNoCallRaised_ReachesAProgramThatWaitsForACall_AsItWouldReachOneThatDoes()
    {
        var server = new FakeServer();

        // while the program waits for the call, the server raises an event that nobody asked for: the program takes the call the server makes, as MS-VBA does, and the
        // call it was waiting for returns afterwards. (The program runs on this thread until it is over, so the server is another.) Nothing waits for a time: the
        // server raises once the program is in the call, however long it took to get there, and the call returns once the event was handled - or once raising it
        // failed, which the program's output then tells.
        var raising = Task.Run(async () =>
        {
            try
            {
                await server.Gated.Task;
                server.RaiseAsynchronously(server.Created.Single(), "Spilled", [7, false]);
            }
            finally
            {
                server.Delivered.Set();
            }
        });

        string[] output;
        try
        {
            output = await RunAsync(Classes, Program(
                "Dim valve As New Rig.Valve",
                "Dim watcher As New Watcher",
                "watcher.Watch valve",
                "valve.Gate",
                "Debug.Print \"called\""), Libraries(server));
        }
        finally
        {
            // a program that never got to the call leaves the server nothing to raise.
            _ = server.Gated.TrySetCanceled();
        }

        CollectionAssert.AreEqual(new[] { "event 7", "called" }, output);
        await raising;
    }

    [TestMethod]
    [TestCategory("MS-VBAL 6.1.2.8.1.5 DoEvents")]
    public async Task DoEventsInTheHandlerOfAnEventThatNoCallRaised_Returns()
    {
        var server = new FakeServer();
        var raising = Task.Run(async () =>
        {
            try
            {
                await server.Gated.Task;
                server.RaiseAsynchronously(server.Created.Single(), "Spilled", [7, false]);
            }
            finally
            {
                server.Delivered.Set();
            }
        });

        (string, string)[] classes =
        [
            ("Watcher", ClassModule(
                "Watcher",
                "Private WithEvents Source As Rig.Valve",
                "Public Sub Watch(ByVal valve As Rig.Valve)",
                "    Set Source = valve",
                "End Sub",
                "Private Sub Source_Spilled(ByVal Amount As Long, Cancel As Boolean)",
                "    DoEvents",
                "    Debug.Print \"event \" & Amount",
                "End Sub")),
        ];

        // a DoEvents that never returned would hold the call, and the program with it: the minute is a cap on that hang, not a budget.
        string[] output;
        try
        {
            output = await Task.Run(() => RunAsync(classes, Program(
                "Dim valve As New Rig.Valve",
                "Dim watcher As New Watcher",
                "watcher.Watch valve",
                "valve.Gate",
                "Debug.Print \"called\""), Libraries(server))).WaitAsync(TimeSpan.FromMinutes(1));
        }
        finally
        {
            _ = server.Gated.TrySetCanceled();
        }

        CollectionAssert.AreEqual(new[] { "event 7", "called" }, output);
        await raising;
    }

    [TestMethod]
    public async Task AnEventThatArrivesWhenNothingRuns_IsHandledAsItArrives_AndWhatItPrintsIsSaidByTheHost()
    {
        var server = new FakeServer();
        IReadOnlyList<string> said = [];

        await InspectAsync(
            Classes,
            // what the program leaves in module variables is there for the events that come after it; its locals are gone with it.
            "Attribute VB_Name = \"Program\"\r\nPrivate valve As New Rig.Valve\r\nPrivate watcher As New Watcher\r\nPublic Sub Main()\r\nwatcher.Watch valve\r\nEnd Sub\r\n",
            async (sessionProvider, result, _) =>
            {
                Assert.AreEqual(RDCore.SDK.Platform.Protocol.ExecutionOutcome.Completed, result.Outcome);

                // the program is over, and the objects it held are the session's until it is wiped.
                await Task.Run(() => server.RaiseAsynchronously(server.Created.Single(), "Spilled", [9, false]));
                said = sessionProvider.EventLines;
            },
            libraries: Libraries(server));

        CollectionAssert.AreEqual(new[] { "event 9" }, said.ToArray());
    }
}
