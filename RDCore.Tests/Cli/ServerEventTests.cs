using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Interaction;
using RDCore.Parsing;
using RDCore.Runtime.Compiled;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Abstract.StdLib;
using RDCore.SDK.Runtime.Hosting;
using RDCore.SDK.Runtime.Libraries;
using RDCore.Tests.Runtime.Execution;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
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
                    new MemberDescription
                    {
                        Name = "CallBack", Kind = MemberKind.Method, Type = "String",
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

        // calls the Fail of the object the program gave: whether the server is given the error it leaves.
        public string CallBack(object item)
        {
            var given = (SessionObjectReference)item;
            try
            {
                _ = given.Host.Invoke(new SessionObjectCall(given.SessionObject, "Fail", 0, AutomationInvocation.Method, [], IsSynchronous: true, _ => { }));
                return "no error";
            }
            catch (AutomationException)
            {
                return "the server's error";
            }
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

        /// <summary>
        /// Called on the thread of a call that raises an event, before it does; nothing when <see langword="null"/>.
        /// </summary>
        public Action? Raising { get; set; }

        // a call that raises an event: the program waits for the call, so the event is the answer to it.
        private void RaiseInCall(Valve valve, string name, object?[] arguments)
        {
            if (_sinks.TryGetValue(valve, out var sink))
            {
                RaisedInACall.TrySetResult();
                Raising?.Invoke();
                sink.OnEvent(new AutomationEvent(name, arguments, isSynchronous: true, _ => { }));
            }
        }

        // a synchronous event, raised on a thread that makes no call: `serves` is called while a stop holds it.
        public void RaiseSynchronously(Valve valve, string name, object?[] arguments, Action serves)
        {
            if (_sinks.TryGetValue(valve, out var sink))
            {
                sink.OnEvent(new AutomationEvent(name, arguments, isSynchronous: true, _ =>
                {
                    serves();
                    Thread.Yield();
                }));
            }
        }

        // something that happens to the server that the program did not ask for. `serves` is called each time the event's thread is served: while the event waits
        // for the session to be open or for a stop to be over, and while its own handler is at a stop.
        public void RaiseAsynchronously(Valve valve, string name, object?[] arguments, Action? serves = null)
        {
            if (_sinks.TryGetValue(valve, out var sink))
            {
                // the event's serve: this thread has no calls of the program to make, so it lets the time the runtime gives it go by. The runtime reads the
                // session again after each serve, until it is open, so how long one lasts changes nothing but how soon it reads.
                sink.OnEvent(new AutomationEvent(name, arguments, isSynchronous: false, time =>
                {
                    serves?.Invoke();
                    Thread.Sleep(time);
                }));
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

    // a loop of DoEvents, in a procedure of its own so that nothing else keeps it from being compiled. The server raises its event once, during the DoEvents of
    // the second turn: the first turn shows that the loop was running, and a loop that nothing ends is over after its last turn.
    private static async Task<ExecuteResult> LoopWithAnEventDuringDoEventsAsync(VBExecutionEngine engine, string doEvents, int turns, params string[] handles)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        var server = new FakeServer();
        var desktop = Substitute.For<IDesktop>();
        var turn = 0;
        desktop.When(d => d.DoEvents()).Do(_ =>
        {
            if (++turn == 2)
            {
                server.RaiseAsynchronously(server.Created.Single(), "Spilled", [7, false]);
            }
        });

        var program = StandardModule("Program",
            "Public Sub Main()",
            "    Dim valve As New Rig.Valve",
            "    Dim watcher As New Watcher",
            "    watcher.Watch valve",
            "    Pumps",
            "    Debug.Print \"after the loop\"",
            "End Sub",
            "Private Sub Pumps()",
            "    Dim i As Long, x As Integer",
            $"    For i = 1 To {turns}",
            $"        {doEvents}",
            "        Debug.Print i",
            "    Next",
            "End Sub",
            "Public Sub Finish()",
            "    End",
            "End Sub");

        ExecuteResult? ran = null;
        await InspectAsync(WatcherThat(handles), program, (provider, result, _) =>
        {
            ran = result;
            if (engine is VBExecutionEngine.Compiled)
            {
                AssertTheLoopRanCompiled(provider);
            }

            return Task.CompletedTask;
        }, libraries: Libraries(server) with { Outside = ExternalWorld.None with { Automation = server, Desktop = desktop } }, engine: engine);
        return ran!;
    }

    // compiled code counts what it has the interpreter do for it, and the calls of the library it makes itself: the loop's DoEvents is one or the other, and an
    // interpreted loop counts neither.
    private static void AssertTheLoopRanCompiled(EnvironmentSessionProvider provider)
    {
        Assert.IsTrue(CompiledExecutionTests.ByName(provider).TryGetValue("Pumps", out var loop), "the loop was not given to the compiler");
        Assert.IsNotNull(loop.Body, string.Join("; ", loop.Reasons.Select(reason => $"{reason.Kind} {reason.Detail}")));

        // under the random walk-back the interpreter may be handed any of it.
        if (!CompiledExecution.HandsOverAtRandom)
        {
            Assert.IsGreaterThan(0L, loop.Body.SupportCallsMade + loop.Body.Recoveries + loop.Body.LibraryCallsMade, "compiled code did not run the loop");
        }
    }

    private static void AssertEnded(ExecuteResult result)
    {
        CollectionAssert.AreEqual(new[] { "1", "ending" }, result.Output.Select(line => line.Trim()).ToArray());
        Assert.AreEqual(ExecutionOutcome.Halted, result.Outcome, result.ErrorMessage);
    }

    // End runs nothing more of the program, the loop whose DoEvents let the handler run included.
    [TestMethod]
    [Timeout(120_000)]
    [TestCategory("MS-VBAL 6.1.2.8.1.5 DoEvents")]
    [DataRow(VBExecutionEngine.Interpreter, "DoEvents")]
    [DataRow(VBExecutionEngine.Interpreter, "x = DoEvents()")]
    [DataRow(VBExecutionEngine.Compiled, "DoEvents")]
    [DataRow(VBExecutionEngine.Compiled, "x = DoEvents()")]
    public async Task AHandlerThatEndsTheProgram_DuringDoEvents_EndsTheLoop(VBExecutionEngine engine, string doEvents)
        => AssertEnded(await LoopWithAnEventDuringDoEventsAsync(engine, doEvents, turns: 3, "    Debug.Print \"ending\"", "    End"));

    // compiled code looks at what stops it at one back edge in 256: a loop of more turns than that says whether an End is something it finds there.
    [TestMethod]
    [Timeout(120_000)]
    [TestCategory("MS-VBAL 6.1.2.8.1.5 DoEvents")]
    public async Task AHandlerThatEndsTheProgram_DuringDoEvents_EndsALongCompiledLoop()
        => AssertEnded(await LoopWithAnEventDuringDoEventsAsync(
            VBExecutionEngine.Compiled, "DoEvents", turns: 600, "    Debug.Print \"ending\"", "    End"));

    [TestMethod]
    [Timeout(120_000)]
    [TestCategory("MS-VBAL 6.1.2.8.1.5 DoEvents")]
    [DataRow(VBExecutionEngine.Interpreter, "DoEvents")]
    [DataRow(VBExecutionEngine.Interpreter, "x = DoEvents()")]
    [DataRow(VBExecutionEngine.Compiled, "DoEvents")]
    [DataRow(VBExecutionEngine.Compiled, "x = DoEvents()")]
    public async Task AProcedureCalledByAHandler_ThatEndsTheProgram_DuringDoEvents_EndsTheLoop(VBExecutionEngine engine, string doEvents)
        => AssertEnded(await LoopWithAnEventDuringDoEventsAsync(
            engine, doEvents, turns: 3, "    Debug.Print \"ending\"", "    Finish", "    Debug.Print \"after Finish\""));

    [TestMethod]
    [Timeout(120_000)]
    [TestCategory("MS-VBAL 6.1.2.8.1.5 DoEvents")]
    [DataRow(VBExecutionEngine.Interpreter, "DoEvents")]
    [DataRow(VBExecutionEngine.Interpreter, "x = DoEvents()")]
    [DataRow(VBExecutionEngine.Compiled, "DoEvents")]
    [DataRow(VBExecutionEngine.Compiled, "x = DoEvents()")]
    public async Task AHandlerThatReturns_DuringDoEvents_LetsTheLoopGoOn(VBExecutionEngine engine, string doEvents)
    {
        var result = await LoopWithAnEventDuringDoEventsAsync(engine, doEvents, turns: 3, "    Debug.Print \"handled\"");

        CollectionAssert.AreEqual(new[] { "1", "handled", "2", "3", "after the loop" }, result.Output.Select(line => line.Trim()).ToArray());
        Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
    }

    // the line of WatcherThat's file, from 0, that the first of its handler's lines is on: five lines of header, the variable and Watch are before it.
    private const int HandlersFirstLine = 10;

    private static void AssertEndedWithTheHandlersError(ExecuteResult result, params string[] printed)
    {
        Assert.AreEqual((ExecutionOutcome.RuntimeError, 1000), (result.Outcome, result.ErrorNumber), result.ErrorMessage);
        Assert.AreEqual(("Source_Spilled", HandlersFirstLine), (result.StackTrace[0].Procedure, result.StackTrace[0].Line), "the error is where the handler raised it");
        CollectionAssert.AreEqual(printed, result.Output.Select(line => line.Trim()).ToArray());
    }

    // MS-VBA (observed in Excel): the error that leaves a handler ends the program. No On Error of what raised the event, or of what called that, handles it,
    // and the statement whose call raised the event isn't finished.
    [TestMethod]
    [Timeout(120_000)]
    [DataRow(VBExecutionEngine.Interpreter, "", "")]
    [DataRow(VBExecutionEngine.Interpreter, "", "On Error Resume Next")]
    [DataRow(VBExecutionEngine.Interpreter, "", "On Error GoTo Caught")]
    [DataRow(VBExecutionEngine.Interpreter, "On Error Resume Next", "")]
    [DataRow(VBExecutionEngine.Compiled, "", "")]
    [DataRow(VBExecutionEngine.Compiled, "", "On Error Resume Next")]
    [DataRow(VBExecutionEngine.Compiled, "", "On Error GoTo Caught")]
    [DataRow(VBExecutionEngine.Compiled, "On Error Resume Next", "")]
    public async Task AnErrorInAHandler_EndsTheProgram_WhateverOnErrorItsCallersHave(VBExecutionEngine engine, string inMain, string inTaps)
    {
        if (engine is VBExecutionEngine.Compiled)
        {
            CompiledExecutionTests.RequirePayloads();
        }

        await InspectAsync(WatcherThat("    Err.Raise 1000"), StandardModule("Program",
            "Public Sub Main()",
            "    Dim valve As New Rig.Valve",
            "    Dim watcher As New Watcher",
            "    watcher.Watch valve",
            "    " + inMain,
            "    Taps valve",
            "    Debug.Print \"after Taps\"",
            "End Sub",
            "Private Sub Taps(ByVal valve As Rig.Valve)",
            "    " + inTaps,
            "    Debug.Print valve.Tap(5)",
            "    Debug.Print \"after\"",
            "    Exit Sub",
            "Caught:",
            "    Debug.Print \"caught\"",
            "End Sub"), (_, result, _) =>
        {
            AssertEndedWithTheHandlersError(result);
            return Task.CompletedTask;
        }, libraries: Libraries(new FakeServer()), engine: engine);
    }

    [TestMethod]
    [Timeout(120_000)]
    [TestCategory("MS-VBAL 6.1.2.8.1.5 DoEvents")]
    [DataRow(VBExecutionEngine.Interpreter, "DoEvents")]
    [DataRow(VBExecutionEngine.Interpreter, "x = DoEvents()")]
    [DataRow(VBExecutionEngine.Compiled, "DoEvents")]
    [DataRow(VBExecutionEngine.Compiled, "x = DoEvents()")]
    public async Task AnErrorInAHandler_DuringDoEvents_EndsTheLoop(VBExecutionEngine engine, string doEvents)
        => AssertEndedWithTheHandlersError(await LoopWithAnEventDuringDoEventsAsync(engine, doEvents, turns: 3, "    Err.Raise 1000"), "1");

    // with no debugger to wait for, a Stop ends the program where it is: the statement whose call raised the event isn't finished either.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AStopInAHandler_WithNoDebugger_EndsTheCallThatRaisedTheEvent(VBExecutionEngine engine)
        => await InspectAsync(WatcherThat("    Debug.Print \"stopping\"", "    Stop"), Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "Debug.Print valve.Tap(5)"), (_, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Interrupted, result.Outcome, result.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "stopping" }, result.Output.Select(line => line.Trim()).ToArray());
            return Task.CompletedTask;
        }, libraries: Libraries(new FakeServer()), engine: engine);

    // the handler's own On Error is the one that counts: the program goes on.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnErrorAHandlerHandles_EndsNothing(VBExecutionEngine engine)
        => await InspectAsync(WatcherThat("    On Error Resume Next", "    Err.Raise 1000", "    Debug.Print \"handled \" & Err.Number"), Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "Debug.Print valve.Tap(5)",
            "Debug.Print \"after\""), (_, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "handled 1000", "5 cancelled=False", "after" }, result.Output.Select(line => line.Trim()).ToArray());
            return Task.CompletedTask;
        }, libraries: Libraries(new FakeServer()), engine: engine);

    // as an unhandled error of the program's own code: nothing is unwound, and the objects of the handler are let go of with none of their code run.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnErrorInAHandler_RunsNoTerminate(VBExecutionEngine engine)
    {
        (string, string)[] classes =
        [
            ("Noisy", ClassModule("Noisy", "Private Sub Class_Terminate()", "    Debug.Print \"bye\"", "End Sub")),
            .. WatcherThat("    Dim held As Noisy", "    Set held = New Noisy", "    Err.Raise 1000"),
        ];

        await InspectAsync(classes, Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "Debug.Print valve.Tap(5)"), (_, result, _) =>
        {
            Assert.AreEqual((ExecutionOutcome.RuntimeError, 1000), (result.Outcome, result.ErrorNumber), result.ErrorMessage);
            Assert.IsEmpty(result.Output, string.Join(" | ", result.Output));
            return Task.CompletedTask;
        }, libraries: Libraries(new FakeServer()), engine: engine);
    }

    // the error of a member that a server calls is given to the server, also when a handler made the call the server is in: the handler goes on.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnErrorInAMemberTheServerCalls_WhileAHandlerRuns_IsTheServers(VBExecutionEngine engine)
        => await InspectAsync(WatcherThat("    Debug.Print Source.CallBack(Me)", "End Sub", "Public Sub Fail()", "    Err.Raise 1000"), Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "Debug.Print valve.Tap(5)"), (_, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "the server's error", "5 cancelled=False" }, result.Output.Select(line => line.Trim()).ToArray());
            return Task.CompletedTask;
        }, libraries: Libraries(new FakeServer()), engine: engine);

    // there is no program to end: the error ends its own event only, and neither the next event nor the next program knows of it.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AnErrorInAHandler_WithNoProgramRunning_IsPrinted(VBExecutionEngine engine)
    {
        var server = new FakeServer();
        await InspectAsync(WatcherThat("    Debug.Print \"event \" & Amount", "    Err.Raise 1000"), ProgramThatKeepsItsWatcher("Debug.Print \"ran\""),
            async (provider, result, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
            foreach (var amount in new[] { 8, 9 })
            {
                await Task.Run(() => server.RaiseAsynchronously(server.Created.Single(), "Spilled", [amount, false])).WaitAsync(AnswerGuard);
            }

            var said = provider.EventLines.Select(line => line.Split(':')[0].Trim()).ToArray();
            CollectionAssert.AreEqual(new[] { "event 8", "Run-time error '1000'", "event 9", "Run-time error '1000'" }, said);

            var again = await runAgain().WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Completed, again.Outcome, again.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "ran" }, again.Output.Select(line => line.Trim()).ToArray());
        }, libraries: Libraries(server), engine: engine);
    }

    // a runner is the caller of each procedure it runs: the error ends the procedure, whatever its On Error, and the session is kept for the next.
    [TestMethod]
    public async Task AnErrorInAHandler_EndsOnlyTheRunOfARunSession()
        => await WithRunSessionsAsync([("Tests", StandardModule("Tests",
            "Private count As Long",
            "Public Sub Fails()",
            "    Dim valve As New Rig.Valve",
            "    Dim watcher As New Watcher",
            "    watcher.Watch valve",
            "    On Error Resume Next",
            "    count = count + 10",
            "    Debug.Print valve.Tap(5)",
            "    count = count + 1",
            "End Sub",
            "Public Sub Show()",
            "    Debug.Print count",
            "End Sub"))], StandardModule("Program", "Public Sub Main()", "End Sub"), async (_, runs) =>
        {
            var session = await runs.OpenAsync(ProjectUri, CancellationToken.None);
            HostRunSessionExecuteParams Run(string procedure) => new() { SessionId = session, ModuleName = "Tests", EntryPoint = procedure, Arguments = [] };

            var failed = await runs.ExecuteAsync(Run("Fails"), CancellationToken.None).WaitAsync(AnswerGuard);
            var shown = await runs.ExecuteAsync(Run("Show"), CancellationToken.None).WaitAsync(AnswerGuard);

            AssertEndedWithTheHandlersError(failed);
            Assert.IsFalse(failed.SessionReset);
            Assert.AreEqual(ExecutionOutcome.Completed, shown.Outcome, shown.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "10" }, shown.Output.Select(line => line.Trim()).ToArray());
        }, libraries: Libraries(new FakeServer()), classes: WatcherThat("    Err.Raise 1000"));

    // an invocation of a host is a run of the program, whichever of its calls the event comes in: one of its procedures, one of a library's, or the making of
    // the procedure's object. The error hook is asked about the errors a caller could handle, and this is none.
    [TestMethod]
    [DataRow("Program", "Taps", false, false, DisplayName = "in the procedure")]
    [DataRow("Guarded", "Taps", false, true, DisplayName = "in the procedure of an object with an error hook")]
    [DataRow("Tapper", "Idle", false, false, DisplayName = "as the procedure's object is made")]
    [DataRow("Program", "Idle", true, false, DisplayName = "in a call of a library before the procedure")]
    public async Task AnErrorInAHandler_EndsTheInvocationOfAHost(string module, string procedure, bool inALibrary, bool hooked)
    {
        var server = new FakeServer();
        var probe = new ProbeLibrary();
        probe.CalledBack = () => server.Created.Single().Raise!("Spilled", [5, false]);
        (string, string)[] classes =
        [
            .. WatcherThat("    Err.Raise 1000"),
            ("Tapper", ClassModule("Tapper",
                "Private Sub Class_Initialize()",
                "    On Error Resume Next",
                "    Trail = Tapped.Tap(5)",
                "End Sub",
                "Public Sub Idle()",
                "End Sub")),
            ("IErrorHook", ClassModule("IErrorHook", "Public Function OnError(ByVal Number As Long) As Object", "End Function")),
            ("Guarded", ClassModule("Guarded",
                "Implements IErrorHook",
                "Private Function IErrorHook_OnError(ByVal Number As Long) As Object",
                "    Set IErrorHook_OnError = Me",
                "End Function",
                "Public Sub Taps()",
                "    On Error Resume Next",
                "    Trail = Tapped.Tap(5)",
                "End Sub")),
        ];
        var program = StandardModule("Program",
            "Public Tapped As Rig.Valve",
            "Public Trail As String",
            "Private watching As Watcher",
            "Public Sub Main()",
            "    Set Tapped = New Rig.Valve",
            "    Set watching = New Watcher",
            "    watching.Watch Tapped",
            "End Sub",
            "Public Sub Taps()",
            "    On Error Resume Next",
            "    Trail = Tapped.Tap(5)",
            "End Sub",
            "Public Sub Idle()",
            "End Sub",
            "Public Function TrailOf() As String",
            "    TrailOf = \"[\" & Trail & \"]\"",
            "End Function");
        var libraries = new WorkspaceLibraries(["Rig", ProbeLibrary.Name], new InMemoryLibrarySource(Rig, ProbeLibrary.Description),
            Outside: MachineExternal.World with { Automation = server, ExtensionLibraries = probe.Loaded });

        await InspectAsync(classes, program, async (provider, first, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, first.Outcome, first.ErrorMessage);
            await using var machine = new ProgramMachine(provider, Substitute.For<IErrorDetailsRecorder>(), ownsSession: false);
            var invocation = new ProgramInvocation(module, procedure, new Dictionary<string, JsonNode?>())
            {
                Calls = inALibrary
                    ? [new ProgramCall("point", $"{ProbeLibrary.Name}.Probe", "MakePoint", [new ProgramValueArgument("Label", JsonValue.Create("a"))])]
                    : [],
                OnError = hooked ? new ProgramHookCall("IErrorHook", "OnError", [new ProgramErrorArgument("Number", ProgramErrorPart.Number)]) : null,
            };

            var ended = await machine.InvokeAsync(invocation, CancellationToken.None).WaitAsync(AnswerGuard);
            var next = await machine.InvokeAsync(new ProgramInvocation("Program", "TrailOf", new Dictionary<string, JsonNode?>()), CancellationToken.None)
                .WaitAsync(AnswerGuard);

            Assert.AreEqual((ExecutionOutcome.RuntimeError, 1000), (ended.Outcome, ended.ErrorNumber), ended.ErrorMessage);
            Assert.IsTrue(ended.EndedProgram);
            Assert.AreEqual(ExecutionOutcome.Completed, next.Outcome, next.ErrorMessage);
            Assert.AreEqual("\"[]\"", next.Value?.ToJsonString());
        }, libraries: libraries);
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

    // completes once a program that is ended waits, at its end, for its handlers: the wait that a program goes on after is one that nothing ended yet.
    private static Task AtItsEndAsync(EnvironmentSessionProvider provider)
    {
        var atItsEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((SessionTurn)provider.Session.Turn).WaitStarted += () =>
        {
            if (provider.Session.Halt.Pending is RuntimeHaltKind.End)
            {
                atItsEnd.TrySetResult();
            }
        };
        return atItsEnd.Task;
    }

    // nothing ends a call of this server: it is let go of only once the program that was stopped went on beneath the handler, and waits for it at its end.
    [TestMethod]
    [Timeout(120_000)]
    public async Task AProgramThatIsStopped_GoesToItsEnd_AndIsOverOnceTheHandlerInACallIs()
    {
        var server = new FakeServer();
        var waited = false;
        var raising = Task.Run(() => RaiseOnceGatedAsync(server));
        async Task LetGoAtItsEndAsync(EnvironmentSessionProvider provider)
        {
            await AtItsEndAsync(provider);
            waited = true;
            server.LetGo.Set();
        }

        async Task BeneathTheHandlerAsync()
        {
            await server.Held.Task;
            await server.ReturnFromTheGateAsync();
        }

        try
        {
            await InspectAsync(WatcherThat("    Source.Hold", "    Debug.Print \"answered\""), Program(
                "Dim valve As New Rig.Valve",
                "Dim watcher As New Watcher",
                "watcher.Watch valve",
                "valve.Gate",
                "Debug.Print \"after\""), async (_, result, _) =>
            {
                Assert.IsTrue(waited, "the run was over before its handler");
                Assert.AreEqual(ExecutionOutcome.Halted, result.Outcome, result.ErrorMessage);
                Assert.IsEmpty(result.Output);
                await raising;
            }, cancelWhen: _ => BeneathTheHandlerAsync(), libraries: Libraries(server), engine: VBExecutionEngine.Interpreter,
                afterLoading: provider =>
                {
                    _ = LetGoAtItsEndAsync(provider);
                    return Task.CompletedTask;
                });
        }
        finally
        {
            server.LetGo.Set();
        }
    }

    // nobody answers the box: only the end of the program, by another handler, closes it.
    [TestMethod]
    [Timeout(120_000)]
    public async Task AProgramThatAHandlerEnds_ClosesTheMessageBoxOfAnother()
    {
        var server = new FakeServer();
        var raising = Task.Run(() => RaiseOnceGatedAsync(server));
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = false;
        var dialogs = Substitute.For<IUserInteraction>();
        dialogs.ShowMessage(default!, default).ReturnsForAnyArgs(call =>
        {
            shown.TrySetResult();
            closed = call.Arg<CancellationToken>().WaitHandle.WaitOne(AnswerGuard);
            return VBMsgBoxResult.VBOK;
        });
        var ending = Task.Run(async () =>
        {
            await shown.Task;
            await server.ReturnFromTheGateAsync();
            server.RaiseAsynchronously(server.Created.Single(), "Spilled", [8, false]);
        });

        await InspectAsync(WatcherThat("    If Amount = 8 Then End", "    MsgBox \"wait\"", "    Debug.Print \"answered\""), Program(
            "Dim valve As New Rig.Valve",
            "Dim watcher As New Watcher",
            "watcher.Watch valve",
            "valve.Gate",
            "Debug.Print \"after\""), async (_, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Halted, result.Outcome, result.ErrorMessage);
            Assert.IsTrue(closed, "the box is closed by the end of the program");
            Assert.IsEmpty(result.Output);
            await raising;
            await ending;
        }, engine: VBExecutionEngine.Interpreter,
            libraries: Libraries(server) with { Outside = MachineExternal.World with { Automation = server, Interaction = dialogs } });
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

    // event 8 waits for the turn as event 7's handler stops: it is handled once that handler is done, stepped to its end or not, and its call raises event 3. The
    // program's call returns once event 8 is handled.
    [TestMethod]
    [Timeout(120_000)]
    [DataRow(null, DisplayName = "Continue")]
    [DataRow(StepKind.Into, DisplayName = "Step Into")]
    [DataRow(StepKind.Over, DisplayName = "Step Over")]
    public async Task AStoppedHandler_GoesOn_BeforeAnEventThatWaitedForTheTurnAsItStopped(StepKind? step)
    {
        var server = new FakeServer();
        var raising = Task.Run(async () =>
        {
            await server.Held.Task;
            server.RaiseAsynchronously(server.Created.Single(), "Spilled", [7, false]);
        });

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
            "valve.Hold",
            "Debug.Print \"after\""), async (provider, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);

            // read by the first handler, which has the turn: it goes on to its Stop once the second waits for that.
            var waitsForTheStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ((SessionClock)provider.Session.Clock).Source = new ReadClock(() =>
            {
                var asked = new SessionTurnTests.AskedThread();
                asked.Run(() =>
                {
                    server.RaiseAsynchronously(server.Created.Single(), "Spilled", [8, false], () => waitsForTheStop.TrySetResult());
                    server.LetGo.Set();
                });
                asked.Waits.Wait();
            });
            result = await provider.Execution.ResumeAsync(null, CancellationToken.None).WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);
            var printed = new List<string>(result.Output);
            await Task.WhenAny(waitsForTheStop.Task, server.RaisedInACall.Task).WaitAsync(AnswerGuard);

            while (result.Outcome is ExecutionOutcome.Suspended)
            {
                result = await provider.Execution.ResumeAsync(step, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(1));
                printed.AddRange(result.Output);
            }

            Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "one", "one resumed", "3 cancelled=False", "after" }, printed.Select(line => line.Trim()).ToArray());
        }, debug: true, libraries: Libraries(server));
        await raising.WaitAsync(AnswerGuard);
    }

    // a statement typed at the stop, in the innermost activation. The minute is a cap on one that is never answered, not a budget.
    private static Task<DebugEvaluateResult> TypedAtTheStopAsync(EnvironmentSessionProvider provider, string statement)
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Execute.bas"), $"Public Sub E()\r\n{statement}\r\nEnd Sub\r\n");
        var typed = parse.SyntaxTree!.Children.SelectMany(member => member.Children).OfType<StatementNode>().Single();
        return new HostDebugExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>())
            .Handle(new HostDebugExecuteParams { FrameId = 0, Json = PlatformJson.Serialize<SyntaxNode>(typed) }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromMinutes(1));
    }

    // event 7, which no call raised, waits until the program that is at its own Stop goes on: DoEvents doesn't wait for it there, typed or in a handler.
    [TestMethod]
    [TestCategory("MS-VBAL 6.1.2.8.1.5 DoEvents")]
    [Timeout(120_000)]
    [DataRow("DoEvents", new string[0])]
    [DataRow("Debug.Print valve.Tap(3)", new[] { "3 cancelled=False" })]
    public async Task DoEventsAtAStop_IsAnswered_WhileAnEventWaits(string statement, string[] says)
    {
        var server = new FakeServer();

        await InspectAsync(WatcherThat("    If Amount = 3 Then", "        DoEvents", "        Exit Sub", "    End If", "    Debug.Print \"event \" & Amount"),
            ProgramThatKeepsItsWatcher("Stop", "DoEvents", "Debug.Print \"after\""), async (provider, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);
            var waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var raising = Task.Run(() => server.RaiseAsynchronously(server.Created.Single(), "Spilled", [7, false], () => waits.TrySetResult()));
            await waits.Task.WaitAsync(AnswerGuard);

            var typed = await TypedAtTheStopAsync(provider, statement);
            Assert.IsTrue(typed.Success, typed.Error);
            CollectionAssert.AreEqual(says, typed.Output.Select(line => line.Trim()).ToArray());

            var resumed = await provider.Execution.ResumeAsync(null, CancellationToken.None).WaitAsync(AnswerGuard);
            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome, resumed.ErrorMessage);
            CollectionAssert.AreEqual(new[] { "event 7", "after" }, resumed.Output.Select(line => line.Trim()).ToArray());
            await raising.WaitAsync(AnswerGuard);
        }, debug: true, libraries: Libraries(server));
    }

    // event 7 waits for the turn as the program stops, and the statement typed there makes a call, which gives the turn up. The call raises its event only once
    // event 7 has run its handler or waits for the stop, so the order is forced: a handler that runs beside the stop does so before the statement is answered.
    [TestMethod]
    [Timeout(120_000)]
    [DataRow("DoEvents", VBExecutionEngine.Interpreter, false, DisplayName = "its handler calls DoEvents, then Continue")]
    [DataRow("Source.Hold", VBExecutionEngine.Compiled, false, DisplayName = "its handler makes a call, then Continue")]
    [DataRow("Source.Hold", VBExecutionEngine.Interpreter, true, DisplayName = "its handler makes a call, then Stop")]
    public async Task ACallTypedAtAStop_IsAnswered_WhileAnEventWaitsForTheTurn(string handles, VBExecutionEngine engine, bool ends)
    {
        var server = new FakeServer();
        var settled = new ManualResetEventSlim();
        var pumps = handles == "DoEvents";
        Thread? queued = null;

        try
        {
            await InspectAsync(WatcherThat(
                "    If Amount = 3 Then Exit Sub",
                "    If Amount = 7 Then",
                "        If Now > 0 Then " + handles,
                "    End If",
                "    Debug.Print \"event \" & Amount"), ProgramThatKeepsItsWatcher(
                "Stop",
                "If Now > 0 Then Debug.Print \"before\"",
                "Stop",
                "Debug.Print \"after\""), async (provider, result, _) =>
            {
                Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);
                var clock = (SessionClock)provider.Session.Clock;
                clock.Source = new ReadClock(() =>
                {
                    var asked = new SessionTurnTests.AskedThread();
                    queued = asked.Run(() => server.RaiseSynchronously(server.Created.Single(), "Spilled", [7, false], settled.Set));
                    asked.Waits.Wait();
                });
                result = await provider.Execution.ResumeAsync(null, CancellationToken.None).WaitAsync(AnswerGuard);
                Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);
                Assert.IsNotNull(queued, "the event came before the stop");

                // read by event 7's handler, if it runs.
                var handlerRan = false;
                clock.Source = new ReadClock(() =>
                {
                    handlerRan = true;
                    settled.Set();
                });
                server.Raising = settled.Wait;
                var raising = Task.CompletedTask;
                if (pumps)
                {
                    var waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    raising = Task.Run(() => server.RaiseAsynchronously(server.Created.Single(), "Spilled", [9, false], () => waits.TrySetResult()));
                    await waits.Task.WaitAsync(AnswerGuard);
                }

                var typed = await TypedAtTheStopAsync(provider, "Debug.Print valve.Tap(3)");
                Assert.IsTrue(typed.Success, typed.Error);
                CollectionAssert.AreEqual(new[] { "3 cancelled=False" }, typed.Output.Select(line => line.Trim()).ToArray());

                server.LetGo.Set();
                if (ends)
                {
                    Assert.IsTrue((await provider.Execution.TerminateAsync(wipe: true).WaitAsync(AnswerGuard)).Acted);
                    Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
                }
                else
                {
                    result = await provider.Execution.ResumeAsync(null, CancellationToken.None).WaitAsync(AnswerGuard);
                    Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
                    CollectionAssert.AreEqual(
                        pumps ? new[] { "after", "event 9", "event 7" } : new[] { "after", "event 7" }, result.Output.Select(line => line.Trim()).ToArray());
                }

                await Task.Run(() => queued!.Join()).WaitAsync(AnswerGuard);
                Assert.AreEqual(!ends, handlerRan, "event 7's handler runs after Continue, and none of it after Stop");
                await raising.WaitAsync(AnswerGuard);
            }, debug: true, libraries: Libraries(server), engine: engine);
        }
        finally
        {
            // what a failed run leaves behind goes on.
            settled.Set();
            server.LetGo.Set();
        }
    }

    // the box is answered while the handler is in its call, so the program waits for the handler, and is stopped there: it goes on to its end, and is over once
    // the handler is.
    [TestMethod]
    [Timeout(120_000)]
    [DataRow(false, DisplayName = "the run's request is cancelled")]
    [DataRow(true, DisplayName = "the debugger ends the program")]
    public async Task AStop_OnceAMessageBoxIsAnswered_WhileAHandlerIsInACall_EndsTheProgram(bool debug)
    {
        var server = new FakeServer();
        var raising = Task.CompletedTask;
        var raises = !debug;
        var waited = false;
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
            _ = LetGoAtItsEndAsync(provider);
            return waits.Task;
        }

        async Task LetGoAtItsEndAsync(EnvironmentSessionProvider provider)
        {
            await AtItsEndAsync(provider);
            waited = true;
            server.LetGo.Set();
        }

        try
        {
            await InspectAsync(WatcherThat("    Debug.Print \"told\"", "    Source.Hold", "    Debug.Print \"answered\""), Program(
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

                Assert.IsTrue(waited, "the run was over before its handler");
                Assert.AreEqual(ExecutionOutcome.Halted, result.Outcome, result.ErrorMessage);
                CollectionAssert.AreEqual(new[] { "told" }, result.Output.Select(line => line.Trim()).ToArray());
                await raising;
            }, cancelWhen: debug ? null : WaitsAsync, debug: debug, engine: VBExecutionEngine.Interpreter,
                libraries: Libraries(server) with { Outside = MachineExternal.World with { Automation = server, Interaction = dialogs } });
        }
        finally
        {
            server.LetGo.Set();
        }
    }

    // what the program leaves in its module variables is there for the events that come once it is over.
    private static string ProgramThatKeepsItsWatcher(params string[] meanwhile) => StandardModule("Program",
    [
        "Private valve As Rig.Valve",
        "Private watcher As Watcher",
        "Public Sub Main()",
        "Set valve = New Rig.Valve",
        "Set watcher = New Watcher",
        "watcher.Watch valve",
        .. meanwhile,
        "End Sub",
    ]);

    // one handler is in a call that nothing ends and another waits at a stop, with the program's own call over: the end of the program is asked for on time, and
    // answered at the bound of the wait. It stands, and the program is over once the call returns.
    [TestMethod]
    [Timeout(120_000)]
    public async Task AStopAtAHandlersStop_IsAnsweredAtItsBound_WhileAnotherHandlerIsInACall()
    {
        var server = new FakeServer();
        var raising = Task.Run(async () =>
        {
            var held = Task.Run(() => RaiseOnceGatedAsync(server));
            await server.Held.Task;
            await server.ReturnFromTheGateAsync();
            server.RaiseAsynchronously(server.Created.Single(), "Spilled", [8, false]);
            await held;
        });

        try
        {
            await InspectAsync(WatcherThat("    If Amount = 8 Then Stop", "    Source.Hold", "    Debug.Print \"answered\""),
                ProgramThatKeepsItsWatcher("valve.Gate", "Debug.Print \"after\""), async (provider, result, _) =>
            {
                Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);
                using var bound = new CancellationTokenSource();
                var atItsEnd = AtItsEndAsync(provider);
                var ending = provider.Execution.TerminateAsync(wipe: true, bound.Token);
                await atItsEnd.WaitAsync(AnswerGuard);
                Assert.IsFalse(ending.IsCompleted, "the program is over before its handler");
                Assert.AreEqual(ProgramState.Running, provider.Execution.State);
                await bound.CancelAsync();
                var ended = await ending.WaitAsync(AnswerGuard);
                Assert.IsTrue(ended.Acted);
                Assert.IsTrue(ended.Stopping);

                server.LetGo.Set();
                await provider.Execution.TerminateAsync(wipe: true).WaitAsync(AnswerGuard);
                Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
                await raising.WaitAsync(AnswerGuard);
            }, debug: true, libraries: Libraries(server), engine: VBExecutionEngine.Interpreter);
        }
        finally
        {
            server.LetGo.Set();
        }
    }

    // what was asked of the program that ended - its stop, its calls' end - is nothing to a handler of an object that it left in the session.
    [TestMethod]
    [Timeout(120_000)]
    public async Task AnObjectKeptByAStop_StillHandlesItsEvents()
    {
        var server = new FakeServer();
        var closed = new List<bool>();
        var dialogs = Substitute.For<IUserInteraction>();
        dialogs.ShowMessage(default!, default).ReturnsForAnyArgs(call =>
        {
            closed.Add(call.Arg<CancellationToken>().IsCancellationRequested);
            return VBMsgBoxResult.VBOK;
        });

        await InspectAsync(WatcherThat("    MsgBox \"wait\"", "    Debug.Print \"event \" & Amount"), ProgramThatKeepsItsWatcher("Stop"),
            async (provider, result, _) =>
        {
            Assert.AreEqual(ExecutionOutcome.Suspended, result.Outcome, result.ErrorMessage);
            Assert.IsTrue((await provider.Execution.TerminateAsync(wipe: false).WaitAsync(AnswerGuard)).Acted);

            await Task.Run(() => server.RaiseAsynchronously(server.Created.Single(), "Spilled", [9, false])).WaitAsync(AnswerGuard);

            CollectionAssert.AreEqual(new[] { false }, closed, "the message box is not closed as it opens");
            CollectionAssert.AreEqual(new[] { "event 9" }, provider.EventLines.ToArray());
        }, debug: true, engine: VBExecutionEngine.Interpreter,
            libraries: Libraries(server) with { Outside = MachineExternal.World with { Automation = server, Interaction = dialogs } });
    }

    // the break that stopped the handler as its call returned is over with the program: the next handler stops where its own code says, and there only.
    [TestMethod]
    [Timeout(120_000)]
    public async Task AfterAStop_ThatInterruptedAHandler_TheNextHandlerIsStoppedOnlyAtItsOwnStop()
    {
        var server = new FakeServer();
        var raising = Task.Run(() => RaiseOnceGatedAsync(server));
        var ending = Task.CompletedTask;
        async Task EndAsync(EnvironmentSessionProvider provider)
        {
            await server.Held.Task;
            var atItsEnd = AtItsEndAsync(provider);
            var ended = provider.Execution.TerminateAsync(wipe: false);
            await server.ReturnFromTheGateAsync();
            await atItsEnd;
            server.LetGo.Set();
            Assert.IsTrue((await ended).Acted);
        }

        try
        {
            await InspectAsync(WatcherThat("    If Amount = 7 Then Source.Hold", "    Debug.Print \"event \" & Amount", "    If Amount = 8 Then Stop"),
                ProgramThatKeepsItsWatcher("valve.Gate"), async (provider, result, _) =>
            {
                await ending.WaitAsync(AnswerGuard);
                await raising.WaitAsync(AnswerGuard);
                Assert.AreEqual(ExecutionOutcome.Halted, result.Outcome, result.ErrorMessage);
                Assert.IsEmpty(result.Output);
                Assert.IsNull(provider.Session.Halt.Pending);

                var told = new TaskCompletionSource<ExecuteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                provider.SessionStopped = stop =>
                {
                    told.TrySetResult(stop);
                    return Task.FromResult(true);
                };
                try
                {
                    var handled = Task.Run(() => server.RaiseAsynchronously(server.Created.Single(), "Spilled", [8, false]));
                    var stopped = await told.Task.WaitAsync(AnswerGuard);
                    Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome);
                    CollectionAssert.AreEqual(new[] { "event 8" }, provider.EventLines.ToArray(), "it is stopped at its own Stop, and not before");
                    Assert.AreEqual(ProgramState.Suspended, provider.Execution.State);
                    Assert.IsTrue((await provider.Execution.TerminateAsync(wipe: false).WaitAsync(AnswerGuard)).Acted);
                    await handled.WaitAsync(AnswerGuard);
                }
                finally
                {
                    provider.SessionStopped = null;
                }
            }, debug: true, libraries: Libraries(server), engine: VBExecutionEngine.Interpreter, afterLoading: provider =>
            {
                ending = EndAsync(provider);
                return Task.CompletedTask;
            });
        }
        finally
        {
            server.LetGo.Set();
        }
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
