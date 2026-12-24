using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.External.Automation;
using RDCore.External.Interaction;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Abstract.StdLib;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Runtime.Execution;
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
                    new MemberDescription { Name = "Hold", Kind = MemberKind.Method },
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

        public Action? Holding { get; set; }

        public void Hold() => Holding?.Invoke();
    }

    private sealed class FakeServer : IAutomationServer
    {
        private readonly Dictionary<object, IAutomationEventSink> _sinks = new(ReferenceEqualityComparer.Instance);

        public List<Valve> Created { get; } = [];

        public ManualResetEventSlim Delivered { get; } = new();

        public List<object> Unadvised { get; } = [];

        /// <summary>Set once the program is in a call to <c>Gate</c>, and waits for it.</summary>
        public TaskCompletionSource Gated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Set once a handler is in a call to <c>Hold</c>, which returns once <see cref="LetGo"/> is set.
        /// </summary>
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim LetGo { get; } = new();

        /// <summary>
        /// Set once a call raises an event.
        /// </summary>
        public TaskCompletionSource RaisedInACall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly ManualResetEventSlim _returned = new();
        private volatile Thread? _gatedThread;

        /// <summary>
        /// Has the call to <c>Gate</c> return, and completes once the program waits again, or went on and is over.
        /// </summary>
        public Task ReturnFromTheGateAsync() => Task.Run(() =>
        {
            Delivered.Set();
            _returned.Wait();
            SpinWait.SpinUntil(() => !_gatedThread!.IsAlive || (_gatedThread.ThreadState & ThreadState.WaitSleepJoin) != 0);
        });

        public bool IsAvailable => true;

        public object CreateObject(string progId)
        {
            var valve = new Valve();
            valve.Raise = (name, arguments) => RaiseInCall(valve, name, arguments);
            valve.Gating = () =>
            {
                // a call that takes as long as the server needs to raise an event of its own accord, and returns when that has been handled: no time decides it.
                _gatedThread = Thread.CurrentThread;
                Gated.TrySetResult();
                Delivered.Wait();
                _returned.Set();
            };
            valve.Holding = () =>
            {
                Held.TrySetResult();
                LetGo.Wait();
            };

            Created.Add(valve);
            return valve;
        }

        // a call that raises an event: the program waits for the call, so the event is the answer to it.
        private void RaiseInCall(Valve valve, string name, object?[] arguments)
        {
            if (_sinks.TryGetValue(valve, out var sink))
            {
                RaisedInACall.TrySetResult();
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

    private static (string, string)[] WatcherThat(params string[] handles) =>
    [
        ("Watcher", ClassModule("Watcher",
        [
            "Private WithEvents Source As Rig.Valve",
            "Public Sub Watch(ByVal valve As Rig.Valve)",
            "    Set Source = valve",
            "End Sub",
            "Private Sub Source_Spilled(ByVal Amount As Long, Cancel As Boolean)",
            .. handles,
            "End Sub",
        ])),
    ];

    private static async Task RaiseOnceGatedAsync(FakeServer server)
    {
        await server.Gated.Task;
        server.RaiseAsynchronously(server.Created.Single(), "Spilled", [7, false]);
    }

    // the call the program waits in returns while a debugger is at the handler's stop: the program is as the stop left it until the handler is done.
    [TestMethod]
    [Timeout(300_000)]
    [DataRow(false, DisplayName = "the program then ends")]
    [DataRow(true, DisplayName = "the program then stops too")]
    public async Task AProgramWhoseCallReturns_WhileAHandlerIsStopped_GoesOnOnceTheHandlerIsDone(bool stops)
    {
        var server = new FakeServer();
        var raising = Task.Run(() => RaiseOnceGatedAsync(server));

        await InspectAsync(WatcherThat("    Stop", "    Debug.Print \"handled\""), Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "valve.Gate",
            stops ? "Stop" : "Debug.Print \"no stop\"",
            "Debug.Print \"after\""), async (provider, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);
            string Frames() => string.Join(" < ", provider.Session.CallStack.Frames.OfType<CallStackFrame>().Select(frame => frame.Procedure!.Name));
            var atTheStop = Frames();
            StringAssert.Contains(atTheStop, "Source_Spilled");

            await server.ReturnFromTheGateAsync().WaitAsync(AnswerGuard);
            Assert.AreEqual(atTheStop, Frames(), "the call stack is as the stop left it");

            var next = await provider.Execution.ResumeAsync(null, CancellationToken.None).WaitAsync(AnswerGuard);
            var printed = new List<string>(next.Output);
            if (stops)
            {
                Assert.AreEqual(ExecutionOutcome.Suspended, next.Outcome, "the program's own Stop");
                next = await provider.Execution.ResumeAsync(null, CancellationToken.None).WaitAsync(AnswerGuard);
                printed.AddRange(next.Output);
            }

            Assert.AreEqual(ExecutionOutcome.Completed, next.Outcome, next.ErrorMessage);
            CollectionAssert.AreEqual(
                stops ? new[] { "handled", "after" } : new[] { "handled", "no stop", "after" }, printed.Select(line => line.Trim()).ToArray());
        }, debug: true, libraries: Libraries(server));
        await raising.WaitAsync(AnswerGuard);
    }

    // with no debugger: the handler is in a call of its own when the program's call returns.
    [TestMethod]
    [Timeout(300_000)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AProgramWhoseCallReturns_WhileAHandlerIsInACall_GoesOnOnceTheHandlerIsDone(VBExecutionEngine engine)
    {
        var server = new FakeServer();
        var raising = Task.Run(() => RaiseOnceGatedAsync(server));
        var returning = Task.Run(async () =>
        {
            await server.Held.Task;
            await server.ReturnFromTheGateAsync();
            server.LetGo.Set();
        });

        await InspectAsync(WatcherThat("    Debug.Print \"told\"", "    Source.Hold", "    Debug.Print \"answered\""), Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "valve.Gate",
            "Settle",
            "Debug.Print \"after\""), async (_, result, _) =>
        {
            await returning.WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "told", "answered", "after" }, result.Output.Select(line => line.Trim()).ToArray());
        }, libraries: Libraries(server), engine: engine);
        await raising.WaitAsync(AnswerGuard);
    }

    // the handler's call can be one that never returns: a run that is ended is over without it.
    [TestMethod]
    [Timeout(120_000)]
    [DataRow(false, DisplayName = "the run is cancelled")]
    [DataRow(true, DisplayName = "another handler runs End")]
    public async Task AProgramThatIsEnded_IsOver_WhileAHandlerIsInACall(bool byEnd)
    {
        var server = new FakeServer();
        var raising = Task.Run(() => RaiseOnceGatedAsync(server));
        async Task BeneathTheHandlerAsync()
        {
            await server.Held.Task;
            await server.ReturnFromTheGateAsync();
        }

        var ending = byEnd ? Task.Run(async () =>
        {
            await BeneathTheHandlerAsync();
            server.RaiseAsynchronously(server.Created.Single(), "Spilled", [8, false]);
        }) : Task.CompletedTask;

        await InspectAsync(WatcherThat("    If Amount = 8 Then End", "    Source.Hold"), Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "valve.Gate",
            "Debug.Print \"after\""), async (_, result, _) =>
        {
            Assert.IsFalse(server.LetGo.IsSet);
            Assert.AreNotEqual(ExecutionOutcome.Completed, result.Outcome);
            Assert.IsEmpty(result.Output);

            // what the handler of a run that is over does as its call returns is not this test's.
            server.LetGo.Set();
            _ = await Task.WhenAny(raising);
            _ = await Task.WhenAny(ending);
        }, cancelWhen: byEnd ? null : _ => BeneathTheHandlerAsync(), libraries: Libraries(server), engine: VBExecutionEngine.Interpreter);
    }

    // the machine's clock, which says when the program first reads it.
    private sealed class ReadClock(Action read) : TimeProvider
    {
        private Action? _read = read;

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref _read, null)?.Invoke();
            return base.GetUtcNow();
        }
    }

    // event 8 waits for the turn as event 7's handler stops, so its handler runs beside the stop, and calls what raises event 3. The program goes on, one step at a
    // time or not, once all three are handled.
    [TestMethod]
    [Timeout(120_000)]
    [DataRow(null, DisplayName = "Continue")]
    [DataRow(StepKind.Into, DisplayName = "Step Into")]
    [DataRow(StepKind.Over, DisplayName = "Step Over")]
    public async Task AStoppedHandler_GoesOn_OnceTheHandlerBesideIt_WhoseCallRaisesAnEvent_IsDone(StepKind? step)
    {
        var server = new FakeServer();
        var raising = Task.Run(() => RaiseOnceGatedAsync(server));

        await InspectAsync(WatcherThat(
            "    If Amount = 3 Then Exit Sub",
            "    If Amount = 8 Then",
            "        Debug.Print Source.Tap(3)",
            "        Exit Sub",
            "    End If",
            "    If Now > 0 Then Debug.Print \"one\"",
            "    Stop",
            "    Debug.Print \"one resumed\""), Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "Stop",
            "valve.Gate",
            "Debug.Print \"after\""), async (provider, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);

            // read by the first handler, which has the turn: it goes on to its Stop once the second waits for that.
            ((SessionClock)provider.Session.Clock).Source = new ReadClock(() =>
            {
                var asked = new SessionTurnTests.AskedThread();
                asked.Run(() => server.RaiseAsynchronously(server.Created.Single(), "Spilled", [8, false]));
                asked.Waits.Wait();
            });
            result = await provider.Execution.ResumeAsync(null, CancellationToken.None).WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);
            var printed = new List<string>(result.Output);
            await server.RaisedInACall.Task.WaitAsync(AnswerGuard);

            while (result.Outcome is ExecutionOutcome.Suspended)
            {
                result = await provider.Execution.ResumeAsync(step, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(1));
                printed.AddRange(result.Output);
            }

            Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "one", "3 cancelled=False", "one resumed", "after" }, printed.Select(line => line.Trim()).ToArray());
        }, debug: true, libraries: Libraries(server));
        await raising.WaitAsync(AnswerGuard);
    }

    // the box is answered while the handler is in its call, so the program waits for the handler, and is stopped there.
    [TestMethod]
    [Timeout(120_000)]
    [DataRow(false, DisplayName = "the run's request is cancelled")]
    [DataRow(true, DisplayName = "the debugger ends the program")]
    public async Task AStop_OnceAMessageBoxIsAnswered_WhileAHandlerIsInACall_EndsTheProgram(bool debug)
    {
        var server = new FakeServer();
        var raising = Task.CompletedTask;
        var raises = !debug;
        var dialogs = Substitute.For<IUserInteraction>();
        dialogs.ShowMessage(default!, default).ReturnsForAnyArgs(_ =>
        {
            // asked on the program's thread, which has given its turn up: the box is closed once the handler that starts meanwhile is in its call.
            if (raises)
            {
                raising = Task.Run(() => server.RaiseAsynchronously(server.Created[^1], "Spilled", [7, false]));
#pragma warning disable VSTHRD002
                server.Held.Task.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            }

            return VBMsgBoxResult.VBOK;
        });
        Task WaitsAsync(EnvironmentSessionProvider provider)
        {
            var waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ((SessionTurn)provider.Session.Turn).WaitStarted += () => waits.TrySetResult();
            return waits.Task;
        }

        await InspectAsync(WatcherThat("    Debug.Print \"told\"", "    Source.Hold"), Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "MsgBox \"wait\"",
            "Debug.Print \"after\""), async (provider, result, runAgain) =>
        {
            if (debug)
            {
                Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
                raises = true;
                var waits = WaitsAsync(provider);
                var running = runAgain();
                await waits;
                var ended = await new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams { Wipe = true }, CancellationToken.None);
                Assert.IsTrue(ended.Acted);
                result = await running;
            }

            Assert.IsFalse(server.LetGo.IsSet, "the handler is still in its call");
            Assert.AreEqual(debug ? ExecutionOutcome.Halted : ExecutionOutcome.Interrupted, result.Outcome, result.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "told" }, result.Output.Select(line => line.Trim()).ToArray());

            // what the handler of a run that is over does as its call returns is not this test's.
            server.LetGo.Set();
            _ = await Task.WhenAny(raising);
        }, cancelWhen: debug ? null : WaitsAsync, debug: debug, engine: VBExecutionEngine.Interpreter,
            libraries: Libraries(server) with { Outside = MachineExternal.World with { Automation = server, Interaction = dialogs } });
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
