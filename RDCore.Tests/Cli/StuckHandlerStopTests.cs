using Microsoft.Extensions.Logging.Abstractions;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.External.Hosting;
using RDCore.External.Protocol;
using RDCore.SDK.Platform.Channels;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Libraries;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.External;
using RDCore.Tests.Runtime.Libraries;
using RDCore.Tests.Workspace.Forms;
using System.Globalization;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A program that waits for its forms, whose handler of a server's event is in a call that does not return, is over soon after it is stopped, and its next run
/// calls the server again. The forms are RDForms', headless, in the external host with the server.
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("External host")]
public sealed class StuckHandlerStopTests
{
    // a cap on a hang, not a budget: the grace of a stop is half a second.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private const string Form = """
        VERSION 5.00
        Begin VB.Form Form1 
           Caption         =   "Form1"
           ClientHeight    =   3195
        End
        Attribute VB_Name = "Form1"
        Attribute VB_GlobalNameSpace = False
        Attribute VB_Creatable = False
        Attribute VB_PredeclaredId = True
        Attribute VB_Exposed = False
        Option Explicit

        """;

    private static readonly (string, string)[] Listener =
    [
        ("Listener", ClassModule("Listener",
            "Option Explicit",
            "Private WithEvents Source As Outside.Server",
            "Public Sub Listen()",
            "Set Source = New Outside.Server",
            "Source.RaiseOnceItWaits",
            "End Sub",
            "Private Sub Source_Told()",
            "Debug.Print \"told\"",
            "Source.Wait",
            "Debug.Print \"answered\"",
            "Unload Form1",
            "End Sub")),
    ];

    private static readonly string Program = StandardModule("Program",
        "Option Explicit",
        "Public Heard As Listener",
        "Public Sub Main()",
        "Load Form1",
        "Set Heard = New Listener",
        "Heard.Listen",
        "End Sub");

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AStop_WhileAHandlerIsInACallThatDoesNotReturn_FreesTheRun_AndTheNextOneCallsTheServer()
    {
        using var lab = new EventfulServer { Holds = true, HostsForms = true };
        using var host = new ExternalHost(lab.NewProcess, NullLogger<ExternalHost>.Instance);
        ExecuteResult? stopped = null, next = null;
        var form = Form.ReplaceLineEndings("\r\n");
        var running = InspectAsync(Listener, Program, async (_, first, runAgain) =>
        {
            stopped = first;
            lab.Holds = false;
            next = await runAgain();
        }, cancelWhen: _ => lab.Called.Task,
            libraries: new WorkspaceLibraries(["VB", "VBRUN", "Outside"], EventfulServer.Libraries, Outside: ExternalHosts.WorldOf(host)),
            language: SupportedLanguages.VB6, forms: [("Form1", form, FormDesigner.Read(form)!)]);

        var (reached, freed, over, waits) = (false, false, false, false);
        try
        {
            await lab.Called.Task.WaitAsync(Bound);
            reached = true;
            freed = await Task.WhenAny(running, Task.Delay(Bound)) == running;
            // read before the call is let go: the first run is over a moment after it, whatever hung.
            (over, waits) = (stopped is not null, lab.ReleaseWaits);
        }
        finally
        {
            // a run that hangs goes on once its call returns: nothing is left waiting.
            lab.Let.Set();
            _ = await Task.WhenAny(running, Task.Delay(Bound));
        }

        Assert.IsTrue(reached, "the handler's call was not made");
        Assert.IsTrue(freed, !over
            ? $"the run was not over {Bound.TotalSeconds} s after its stop; the release of an object of it waits behind the handler's call: {waits}"
            : "the run after the stop was not over");
        await running;
        Assert.AreEqual(ExecutionOutcome.Halted, stopped!.Outcome, stopped.ErrorMessage);
        Assert.AreEqual("told", EventfulServer.OutputOf(stopped));
        Assert.AreEqual(ExecutionOutcome.Completed, next!.Outcome, next.ErrorMessage);
        Assert.AreEqual("told|answered", EventfulServer.OutputOf(next));
    }
}

/// <summary>
/// A library, <c>Outside</c>, whose one server raises events on the thread its objects live on, as a COM server in an apartment does, and the processes of an
/// external host that has it. Each process has an apartment of its own, so that one whose call is held keeps nothing of the next.
/// </summary>
/// <remarks>
/// <c>Raise</c> returns, and then <c>Told</c> is raised; <c>RaiseOnceItWaits</c> does the same once the program waits for its forms, so that the event finds
/// none of the program's code still in a call. <c>CallBack</c> returns, and then the member <c>Telling</c> of the object it was given is
/// called. <c>Wait</c> returns once the test lets it (<see cref="Let"/>), while <see cref="Holds"/> is set. <c>AskThenWait</c> raises <c>Asked</c>, and does
/// as <c>Wait</c> does once it is handled. <c>AskOnceHeld</c> returns, and <c>Asked</c> is raised once a call of <c>Wait</c> is held. <c>Meet</c>, which
/// needs no apartment, returns once a call of <c>Wait</c> is held, or once the event is handled.
/// <c>Linger</c> returns once the test lets it (<see cref="LetOthers"/>): it is another session's.
/// </remarks>
internal sealed class EventfulServer : IDisposable
{
    // a cap on what a test that fails leaves waiting.
    private static readonly TimeSpan Cap = TimeSpan.FromMinutes(5);

    private readonly ManualResetEventSlim _met = new();
    private volatile bool _holds;
    private volatile bool _releaseWaits;

    // the event that is raised once a call is held.
    private Action? _onceHeld;

    public static ILibrarySource Libraries { get; } = new CompositeLibrarySource(new InMemoryLibrarySource(new LibraryDescription
    {
        Name = "Outside",
        Classes =
        [
            new ClassDescription
            {
                Name = "Server",
                ProgId = "Outside.Server",
                IsCreatable = true,
                Members =
                [
                    Method("Raise"), Method("RaiseOnceItWaits"), Method("Wait"), Method("AskThenWait"), Method("AskOnceHeld"), Method("Meet"),
                    new MemberDescription
                    {
                        Name = "CallBack",
                        Kind = MemberKind.Method,
                        Parameters = [new ParameterDescription { Name = "Target", Type = "Variant", IsByVal = true }],
                    },
                ],
                Events = [new EventDescription { Name = "Told" }, new EventDescription { Name = "Asked" }],
            },
        ],
    }), VisualBasicFormLifecycleTests.Shipped);

    private static MemberDescription Method(string name) => new() { Name = name, Kind = MemberKind.Method, Type = "Variant" };

    public static string OutputOf(ExecuteResult result) => string.Join("|", result.Output.Select(line => line.Trim()));

    /// <summary>
    /// Whether <c>Wait</c> waits.
    /// </summary>
    public bool Holds
    {
        get => _holds;
        set => _holds = value;
    }

    /// <summary>
    /// Whether its processes host the program's forms, with RDForms.
    /// </summary>
    public bool HostsForms { get; init; }

    /// <summary>
    /// Completes once a call is held.
    /// </summary>
    public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Lets the held calls return.
    /// </summary>
    public ManualResetEventSlim Let { get; } = new();

    /// <summary>
    /// Completes once a call of another session has come, which is made in its turn.
    /// </summary>
    public TaskCompletionSource OtherArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Lets the other session's call return.
    /// </summary>
    public ManualResetEventSlim LetOthers { get; } = new();

    /// <summary>
    /// Whether an object is being let go of, which waits for the apartment.
    /// </summary>
    public bool ReleaseWaits => _releaseWaits;

    /// <summary>
    /// Makes a process, which has the server.
    /// </summary>
    public IExternalHostProcess NewProcess() => new Served(this);

    // the calls that were held go on, whatever became of the test.
    public void Dispose()
    {
        Let.Set();
        LetOthers.Set();
    }

    private void Hold()
    {
        if (Holds)
        {
            _met.Set();
            Called.TrySetResult();
            Interlocked.Exchange(ref _onceHeld, null)?.Invoke();
            _ = Let.Wait(Cap);
        }
    }

    private sealed class Served(EventfulServer owner) : IExternalHostProcess
    {
        private CallChannel? _served;
        private IFormHost? _forms;

        public int ProcessId => Environment.ProcessId;

        public CallChannel Start(Action onExited)
        {
            var name = $"RDCore.Tests.{Guid.NewGuid():N}";
            // the listening end's pipes are there once it is asked to listen, so the calling end connects before the listening end takes the connection.
            var accepting = CallChannel.ListenAsync(name);
            var calling = CallChannel.Connect(name, TimeSpan.FromSeconds(30));
            // the listening end completes on a thread of its own once both pipes are connected, and never needs this one.
#pragma warning disable VSTHRD002
            _served = accepting.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            var server = new Server(owner);
            IAutomationServer servers = server;
            IFormHost forms = UnavailableFormHost.Instance;
            if (owner.HostsForms)
            {
                (servers, forms) = RDFormsHosting.Compose(servers, forms, ProgramCoercion.Of, new FormsOptions { VB = VisualBasicFormsHost.RDForms, Headless = true });
            }

            _forms = forms;
            var service = new ExternalAutomationService(servers, forms);
            service.ServeOn(_served);
            // the program that waits for its forms has their messages let through: it has given the turn up by then.
            _served.Handle<FormHoldParams, ExternalDoneResult>(ExternalProtocol.FormHold, hold =>
            {
                var told = service.HoldForms(hold);
                if (!hold.Running)
                {
                    server.RaiseWhatWaits();
                }

                return told;
            });
            _served.Start();
            return calling;
        }

        public void Stop(TimeSpan timeout) => Dispose();

        // the windows are this process's, and a program that is gone holds their messages no more.
        public void Dispose()
        {
            _served?.Dispose();
            _forms?.Hold(false);
        }
    }

    private sealed class Server(EventfulServer owner) : IAutomationServer
    {
        // one call at a time; the thread that raises an event makes the calls of its handlers.
        private readonly object _apartment = new();
        private readonly Dictionary<object, IAutomationEventSink> _sinks = new(ReferenceEqualityComparer.Instance);

        public bool IsAvailable => true;

        public object CreateObject(string progId) => new();

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            if (member == "Meet")
            {
                _ = owner._met.Wait(Cap);
                return 1;
            }

            if (member == "Linger")
            {
                owner.OtherArrived.TrySetResult();
            }

            lock (_apartment)
            {
                switch (member)
                {
                    case "Raise":
                        // the thread of the event has the apartment once this call has returned.
                        Tell(target);
                        break;
                    case "RaiseOnceItWaits":
                        _waits = () => Tell(target);
                        break;
                    case "CallBack":
                        var given = (SessionObjectReference)arguments[0]!;
                        OnTheApartment(() => given.Host.Invoke(new SessionObjectCall(
                            given.SessionObject, "Telling", 0, AutomationInvocation.Method, [], IsSynchronous: false, Thread.Sleep)));
                        break;
                    case "Wait":
                        owner.Hold();
                        break;
                    case "Linger":
                        _ = owner.LetOthers.Wait(Cap);
                        break;
                    case "AskOnceHeld":
                        // on a thread of its own, without the apartment, which the held call has.
                        var asked = _sinks[target];
                        owner._onceHeld = () => _ = Task.Factory.StartNew(
                            () => asked.OnEvent(new AutomationEvent("Asked", [], isSynchronous: false, Thread.Sleep)),
                            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        break;
                    case "AskThenWait":
                        _sinks[target].OnEvent(new AutomationEvent("Asked", [], isSynchronous: true, Thread.Sleep));
                        owner.Hold();
                        break;
                }

                return 1;
            }
        }

        // the event that is raised once the program waits for its forms.
        private Action? _waits;

        public void RaiseWhatWaits() => Interlocked.Exchange(ref _waits, null)?.Invoke();

        private void Tell(object source) => OnTheApartment(() => _sinks[source].OnEvent(new AutomationEvent("Told", [], isSynchronous: false, Thread.Sleep)));

        private void OnTheApartment(Action raise)
        {
            owner._met.Reset();
            _ = Task.Factory.StartNew(() =>
            {
                lock (_apartment)
                {
                    raise();
                }

                owner._met.Set();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public string? ClassNameOf(object target) => "Outside.Server";

        public void Release(object handle)
        {
            owner._releaseWaits = true;
            lock (_apartment)
            {
                owner._releaseWaits = false;
            }
        }

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink)
        {
            lock (_apartment)
            {
                _sinks[source] = sink;
            }
        }

        public void Unadvise(object source)
        {
            lock (_apartment)
            {
                _ = _sinks.Remove(source);
            }
        }
    }
}
