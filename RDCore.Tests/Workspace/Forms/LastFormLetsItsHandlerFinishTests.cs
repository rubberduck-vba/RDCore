using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.Execution.External.Automation;
using RDCore.Runtime.Execution.External.Forms;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Workspace.Forms;
using System.Collections.Concurrent;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// A Visual Basic 6.0 program whose <c>Sub Main</c> returned ends once no form is loaded and no handler is running (measured in VB6): a handler that unloads the
/// last form and then lets other code run is not cut short. The forms and their events are stand-ins, and no window is made.
/// </summary>
[TestClass]
public sealed class LastFormLetsItsHandlerFinishTests
{
    // a cap on a hang, not a budget: nothing waited for takes any time.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(1);

    private static readonly RuntimeSemanticsEvaluationResult Done = RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);

    // a program whose entry point returned, on a thread of its own, and the events of its forms, each on a thread of its own. What is said is in the order it
    // happened: each line is said by code that has the turn, or while the program waits for what says it.
    private sealed class WaitingProgram
    {
        private readonly ConcurrentQueue<string> _said = new();
        private readonly ISessionHalt _halt = Substitute.For<ISessionHalt>();

        // the program started, and has the turn: an event raised from then on is the program's.
        private readonly ManualResetEvent _started = new(false);

        // the program asked whether its wait is over, and goes on waiting; its wait is over; it ended.
        private readonly AutoResetEvent _asked = new(false);

        // the same, with no handler left: a form alone keeps the program.
        private readonly AutoResetEvent _askedForItsForms = new(false);
        private readonly ManualResetEvent _over = new(false);

        // what was to happen as its wait ends is done.
        private readonly ManualResetEvent _happened = new(false);
        private readonly ManualResetEvent _ended = new(false);

        private volatile Thread? _program;
        private volatile bool _returned;
        private volatile bool _halted;
        private volatile bool _held;
        private volatile object? _hidden;
        private Action? _asItsWaitEnds;

        public WaitingProgram(bool hasVisualBasic6Form = true, bool hasFormHost = true)
        {
            // what the wait reads each time it goes on: it is read on the program's thread only when a form is loaded or a handler is running.
            _halt.Pending.Returns(_ =>
            {
                if (Thread.CurrentThread == _program)
                {
                    // said first: who is told that the program asked can reset it.
                    if (!Turn.HasHandlers)
                    {
                        _askedForItsForms.Set();
                    }

                    _asked.Set();
                }

                return _halted ? RuntimeHaltKind.End : (RuntimeHaltKind?)null;
            });
            _halt.When(halt => halt.Request(Arg.Is(RuntimeHaltKind.End), Arg.Any<SourceLocation?>())).Do(_ => _halted = true);

            Session = Substitute.For<IRuntimeSession>();
            Session.Turn.Returns(Turn);
            Session.Halt.Returns(_halt);
            Session.Errors.Returns(new SessionErrorState(Substitute.For<ICallStack>()));
            Forms = SessionForms.Of(Session);
            if (hasVisualBasic6Form)
            {
                Forms.Declare(new Dictionary<string, FormDescriptor>
                {
                    ["file:///c:/ws/Form1.frm"] = new("Form1", FormDesignerKind.VisualBasic6, new FormControlClass("VB", "Form"), new Dictionary<string, string>(), []),
                });
            }

            if (hasFormHost)
            {
                MeetFormHost();
            }
        }

        // the session's first form is made: its host is told whether to hold its windows' messages. They are held again as the wait ends, before the program
        // takes its turn back.
        public void MeetFormHost() => Forms.HoldWhileRunning(Session, new HeldForms(held =>
        {
            _held = held;
            if (!held || !_returned)
            {
                return;
            }

            if (Interlocked.Exchange(ref _asItsWaitEnds, null) is { } happens)
            {
                happens();

                // the program asks nothing meanwhile, as this is its thread: what it asked before is forgotten.
                _askedForItsForms.Reset();
                _happened.Set();
                return;
            }

            _over.Set();
        }, form => _hidden = form));

        // what happens once, between the end of the program's wait and the turn it takes back.
        public void AsItsWaitEnds(Action happens) => _asItsWaitEnds = happens;

        public void WaitUntilItHappened() => Assert.IsTrue(_happened.WaitOne(Patience), "the program's wait never ends");

        public void SayWhetherMessagesAreHeld() => Say(_held ? "messages held" : "messages let through");

        public SessionTurn Turn { get; } = new();

        public IRuntimeSession Session { get; }

        public SessionForms Forms { get; }

        // what the wait answered: the error of a form left loaded.
        public RuntimeSemanticsEvaluationResult? Answered { get; private set; }

        // the error a handler left, which the program ends with.
        public IVBRaisableError? LeftByAHandler => Session.Errors.Untrappable;

        // whether the windows' messages are held once the wait is over, as while any code of the program runs.
        public bool HeldAsItEnds { get; private set; }

        // the form its host was told to hide.
        public object? Hidden => _hidden;

        public string Said => string.Join(" | ", _said);

        public bool IsHalted => _halted;

        public void Say(string what) => _said.Enqueue(what);

        public VBRuntimeObjectId Load()
        {
            var form = new VBRuntimeObjectId();
            Forms.LoadVisualBasic6(Session, form);
            return form;
        }

        public void Unload(VBRuntimeObjectId form)
        {
            Assert.IsTrue(Forms.BeginUnload(form), "the form is not loaded");
            Forms.EndUnload(form, unloaded: true);
        }

        // unloads the last form once the program is known to wait for it: what the program asks from then on, it asks with no form loaded.
        public void UnloadTheLast(VBRuntimeObjectId form)
        {
            WaitUntilItWaits();
            _askedForItsForms.Reset();
            Unload(form);
        }

        public void WaitUntilItWaits() => Assert.IsTrue(_asked.WaitOne(Patience), "the program does not wait");

        // the program starts, and its entry point returns once `before` is done, which has the turn.
        public Task Start(CancellationToken end = default, Action? before = null)
        {
            var program = Started(() =>
            {
                _program = Thread.CurrentThread;
                Turn.Enter();
                using (Turn.RunsUntil(end))
                {
                    _started.Set();
                    before?.Invoke();
                    _returned = true;
                    Answered = Forms.WaitWhileLoaded(Session, end);
                    HeldAsItEnds = _held;
                    Say("the program ends");
                }

                _ended.Set();
                Turn.Exit();
            });
            Assert.IsTrue(_started.WaitOne(Patience), "the program never starts");
            return program;
        }

        // the program starts, and its entry point returns while a handler of an event waits for the turn.
        public (Task Ended, Task Handled) StartWithAHandlerThatWaits(Func<RuntimeSemanticsEvaluationResult> handler)
        {
            var handled = Task.CompletedTask;
            var raised = new ManualResetEvent(false);
            var ended = Start(before: () =>
            {
                handled = Raise(handler, isSynchronous: true);
                raised.Set();
                Assert.IsTrue(SpinWait.SpinUntil(() => Turn.HasHandlers, Patience), "the event never comes");
            });
            Assert.IsTrue(raised.WaitOne(Patience), "the event is never raised");
            return (ended, handled);
        }

        // an event of a form: a click, which nothing the program calls raised, or one that comes whatever the program does.
        public Task Raise(Func<RuntimeSemanticsEvaluationResult> handler, bool isSynchronous = false)
        {
            var router = new ServerEventRouter(Session, Substitute.For<IAutomationServer>(), _ => null, (_, _) => handler());
            return Started(() => router.OnEvent(new AutomationEvent("Click", [], isSynchronous, _ => Thread.Yield())));
        }

        // a call of a handler that lets other code run: what the program does meanwhile is said.
        public void LetOtherCodeRun()
        {
            using (Turn.Yield())
            {
                SayWhatTheProgramDoes();
            }
        }

        public void SayWhatTheProgramDoes()
            => Say(WaitHandle.WaitAny([_over, _ended, _asked], Patience) switch
            {
                2 => "the program waits",
                WaitHandle.WaitTimeout => "the program does nothing",
                _ => "the program is over",
            });

        public void SayWhetherItWaitsForItsForms()
            => Say(WaitHandle.WaitAny([_over, _ended, _askedForItsForms], Patience) switch
            {
                2 => "the program waits for its forms",
                WaitHandle.WaitTimeout => "the program does nothing",
                _ => "the program is over",
            });

        public void WaitForItsEnd() => Assert.IsTrue(_ended.WaitOne(Patience), "the program never ends");
    }

    // a form host that hosts nothing, and is told when the messages of its windows are held, and to hide a form, which a name stands for and is shown.
    private sealed class HeldForms(Action<bool> hold, Action<object> hide) : IFormHost
    {
        private static readonly UnavailableFormHost None = UnavailableFormHost.Instance;

        public bool IsAvailable => None.IsAvailable;

        public object Create(FormDefinition form) => None.Create(form);

        public void Show(object form, bool modal, object? owner = null) => None.Show(form, modal, owner);

        public void Hide(object form) => hide(form);

        public bool IsShown(object form) => form is string;

        public string GetCaption(object form) => None.GetCaption(form);

        public void SetCaption(object form, string caption) => None.SetCaption(form, caption);

        public FormBounds GetBounds(object form) => None.GetBounds(form);

        public void SetBounds(object form, FormBounds bounds) => None.SetBounds(form, bounds);

        public void Leave(object form) => None.Leave(form);

        public void Destroy(object form) => None.Destroy(form);

        public void Hold(bool running) => hold(running);
    }

    private static Task Started(Action run) => Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // what a program that never ends fails with.
    private static async Task EndsAsync(Task program)
    {
        try
        {
            await program.WaitAsync(Patience);
        }
        catch (TimeoutException)
        {
            Assert.Fail("the program never ends.");
        }
    }

    [TestMethod]
    public async Task AHandlerThatUnloadsTheLastForm_AndLetsOtherCodeRun_RunsToItsEnd()
    {
        var program = new WaitingProgram();
        var form = program.Load();
        var ended = program.Start();

        await program.Raise(() =>
        {
            program.UnloadTheLast(form);
            program.LetOtherCodeRun();
            program.Say("the handler ends");
            return Done;
        }).WaitAsync(Patience);
        await EndsAsync(ended);

        Assert.AreEqual("the program waits | the handler ends | the program ends", program.Said);
        Assert.IsNull(program.Answered);
    }

    // a DoEvents of the handler runs another handler, whose end is not the first one's, whichever of them unloads the last form.
    [TestMethod]
    [DataRow(false, DisplayName = "the first unloads it")]
    [DataRow(true, DisplayName = "the one inside it unloads it")]
    public async Task AHandlerInsideTheHandler_EndsNothing(bool unloadedInside)
    {
        var program = new WaitingProgram();
        var form = program.Load();
        void Unload()
        {
            program.UnloadTheLast(form);
            program.LetOtherCodeRun();
        }

        var ended = program.Start();

        await program.Raise(() =>
        {
            if (!unloadedInside)
            {
                Unload();
            }

            using (program.Turn.Yield())
            {
                var inner = program.Raise(() =>
                {
                    if (unloadedInside)
                    {
                        Unload();
                    }

                    program.Say("another handler");
                    return Done;
                });
#pragma warning disable VSTHRD002 // the other handler runs on a thread of its own, inside the call this one makes.
                Assert.IsTrue(inner.Wait(Patience), "the other handler never runs");
#pragma warning restore VSTHRD002
            }

            program.LetOtherCodeRun();
            program.Say("the handler ends");
            return Done;
        }).WaitAsync(Patience * 2);
        await EndsAsync(ended);

        Assert.AreEqual("the program waits | another handler | the program waits | the handler ends | the program ends", program.Said);
    }

    [TestMethod]
    public async Task AFormTheHandlerLoadsAfterTheLast_KeepsTheProgram_UntilItIsUnloaded()
    {
        var program = new WaitingProgram();
        var form = program.Load();
        VBRuntimeObjectId another = default;
        var ended = program.Start();

        await program.Raise(() =>
        {
            program.UnloadTheLast(form);
            program.LetOtherCodeRun();
            another = program.Load();
            program.Say("the handler ends");
            return Done;
        }).WaitAsync(Patience);
        program.SayWhetherItWaitsForItsForms();
        program.Unload(another);
        await EndsAsync(ended);

        Assert.AreEqual("the program waits | the handler ends | the program waits for its forms | the program ends", program.Said);
    }

    // a click comes once the last form is unloaded and no handler is left, before the program goes on: what it does is the program's still.
    [TestMethod]
    [DataRow(false, DisplayName = "and loads a form")]
    [DataRow(true, DisplayName = "and loads a form, then fails")]
    public async Task AHandlerThatRunsAsTheWaitEnds_IsOfTheProgram(bool fails)
    {
        var program = new WaitingProgram();
        var form = program.Load();
        VBRuntimeObjectId another = default;
        var error = VBRuntimeErrorInfo.For(VBRuntimeErrorId.InvalidProcedureCallOrArgument, TestLocations.TestLocation, string.Empty);
        program.AsItsWaitEnds(() =>
        {
            var click = program.Raise(() =>
            {
                program.Say("a click");
                another = program.Load();
                return fails ? RuntimeSemanticsEvaluationResult.Error(error) : Done;
            });
#pragma warning disable VSTHRD002 // the click is handled on a thread of its own, while the program has given the turn up.
            Assert.IsTrue(click.Wait(Patience), "the click is never handled");
#pragma warning restore VSTHRD002
        });
        var ended = program.Start();

        program.UnloadTheLast(form);
        if (!fails)
        {
            program.WaitUntilItHappened();
            program.SayWhetherItWaitsForItsForms();
            program.Unload(another);
        }

        await EndsAsync(ended);

        Assert.AreEqual(fails ? "a click | the program ends" : "a click | the program waits for its forms | the program ends", program.Said);
        Assert.AreSame(fails ? error : null, program.LeftByAHandler);
        Assert.IsNull(program.Answered);
    }

    // the error ends the program whether a form is loaded or not, and is said once, by the program that ends with it.
    [TestMethod]
    public async Task AnErrorAfterTheLastUnload_EndsTheProgram_AfterTheHandler()
    {
        var program = new WaitingProgram();
        var form = program.Load();
        var error = VBRuntimeErrorInfo.For(VBRuntimeErrorId.InvalidProcedureCallOrArgument, TestLocations.TestLocation, string.Empty);
        var ended = program.Start();

        await program.Raise(() =>
        {
            program.UnloadTheLast(form);
            program.LetOtherCodeRun();
            program.Say("the handler fails");
            return RuntimeSemanticsEvaluationResult.Error(error);
        }).WaitAsync(Patience);
        await EndsAsync(ended);

        Assert.AreEqual("the program waits | the handler fails | the program ends", program.Said);
        Assert.AreSame(error, program.LeftByAHandler);
        program.Session.Output.DidNotReceive().WriteLine();
    }

    [TestMethod]
    public async Task AnEndAfterTheLastUnload_EndsTheProgram()
    {
        var program = new WaitingProgram();
        var form = program.Load();
        var ended = program.Start();

        await program.Raise(() =>
        {
            program.UnloadTheLast(form);
            program.LetOtherCodeRun();
            program.Session.Halt.Request(RuntimeHaltKind.End);
            return Done;
        }).WaitAsync(Patience);
        await EndsAsync(ended);

        Assert.AreEqual("the program waits | the program ends", program.Said);
        Assert.IsNull(program.Answered);
    }

    // whatever leaves the handler, it is done: the program does not wait for it any more.
    [TestMethod]
    public async Task AnExceptionThatLeavesTheHandler_LeavesNoProgramWaitingForIt()
    {
        var program = new WaitingProgram();
        var form = program.Load();
        var ended = program.Start();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => program.Raise(() =>
        {
            program.UnloadTheLast(form);
            program.LetOtherCodeRun();
            throw new InvalidOperationException("the handler broke");
        }).WaitAsync(Patience));
        await EndsAsync(ended);

        Assert.AreEqual("the program waits | the program ends", program.Said);
    }

    // the user stops a program whose handler never ends by itself, a DoEvents loop with no form left: the stop does not wait for the handler.
    [TestMethod]
    public async Task AStop_EndsTheProgram_WhateverHandlerIsRunning()
    {
        var program = new WaitingProgram();
        var form = program.Load();
        using var stop = new CancellationTokenSource();
        var ended = program.Start(stop.Token);

        await program.Raise(() =>
        {
            program.UnloadTheLast(form);
            program.LetOtherCodeRun();
            using (program.Turn.Yield())
            {
                stop.Cancel();
                program.WaitForItsEnd();
            }

            program.Say("the handler ends");
            return Done;
        }).WaitAsync(Patience * 2);
        await EndsAsync(ended);

        Assert.AreEqual("the program waits | the program ends | the handler ends", program.Said);
    }

    // a server calls a procedure of an object of the program's, on its own account: the program waits for it as for a handler, and is told when it is done.
    [TestMethod]
    public async Task ACallAServerMakes_ThatUnloadsTheLastForm_RunsToItsEnd_AndTheProgramEnds()
    {
        var program = new WaitingProgram();
        var form = program.Load();
        var called = new VBRuntimeObjectId();
        var objects = SessionObjectHost.Of(program.Session);
        var reference = objects.Export(called, Substitute.For<IAutomationServer>());

        // the object's member is looked up as the call runs: the unload is made there, and the call then fails, as one of an object that is gone.
        program.Session.Symbols.TryGetInstance(called, out Arg.Any<IObjectInstance?>()).Returns(_ =>
        {
            program.UnloadTheLast(form);
            program.LetOtherCodeRun();
            program.Say("the call ends");
            return false;
        });
        var ended = program.Start();

        await Assert.ThrowsExactlyAsync<AutomationException>(() => Started(() => objects.Invoke(
            new SessionObjectCall(reference.SessionObject, "Run", 0, AutomationInvocation.Method, [], IsSynchronous: false, _ => Thread.Yield()))).WaitAsync(Patience));
        await EndsAsync(ended);

        Assert.AreEqual("the program waits | the call ends | the program ends", program.Said);
    }

    // an End in such a call ends the program that waits for its form, and hides the form.
    [TestMethod]
    public async Task AnEndInACallAServerMakes_EndsTheProgram_WithItsFormLoaded()
    {
        var program = new WaitingProgram();
        var hosted = new SessionExternalObjects(program.Turn);
        program.Session.ExternalObjects.Returns(hosted);
        hosted.Bind(program.Load(), Substitute.For<IExternalObjectOwner>(), "Form1");
        var called = new VBRuntimeObjectId();
        var objects = SessionObjectHost.Of(program.Session);
        var reference = objects.Export(called, Substitute.For<IAutomationServer>());
        program.Session.Symbols.TryGetInstance(called, out Arg.Any<IObjectInstance?>()).Returns(_ =>
        {
            program.Session.Halt.Request(RuntimeHaltKind.End);
            return false;
        });
        var ended = program.Start();
        program.WaitUntilItWaits();

        await Assert.ThrowsExactlyAsync<AutomationException>(() => Started(() => objects.Invoke(
            new SessionObjectCall(reference.SessionObject, "Run", 0, AutomationInvocation.Method, [], IsSynchronous: false, _ => Thread.Yield()))).WaitAsync(Patience));
        await EndsAsync(ended);

        Assert.IsTrue(program.IsHalted, "the member asked for the end");
        Assert.AreEqual("Form1", program.Hidden);
        Assert.IsNull(program.Answered);
    }

    // the program waits for a handler alone, and the handler makes the program's first form: its windows take what the user does, or nobody could unload it.
    [TestMethod]
    public async Task AFirstForm_MadeWhileTheProgramWaits_TakesItsMessages_UntilTheWaitIsOver()
    {
        var program = new WaitingProgram(hasFormHost: false);
        VBRuntimeObjectId form = default;

        var (ended, handled) = program.StartWithAHandlerThatWaits(() =>
        {
            program.SayWhatTheProgramDoes();
            program.MeetFormHost();
            form = program.Load();
            return Done;
        });
        await handled.WaitAsync(Patience * 2);
        program.SayWhetherItWaitsForItsForms();
        program.SayWhetherMessagesAreHeld();
        program.Unload(form);
        await EndsAsync(ended);

        Assert.AreEqual("the program waits | the program waits for its forms | messages let through | the program ends", program.Said);
        Assert.IsTrue(program.HeldAsItEnds, "the messages are held once the wait is over");
    }

    // run unattended, nobody unloads a form a handler loads once the entry point returned: the run fails if it is loaded still when the handler is done.
    [TestMethod]
    [DataRow(false, DisplayName = "left loaded")]
    [DataRow(true, DisplayName = "unloaded by the handler")]
    public async Task AFormAHandlerLoads_Unattended_FailsTheRun_UnlessTheHandlerUnloadsIt(bool unloaded)
    {
        var program = new WaitingProgram();
        var live = Substitute.For<IObjectInstance>();
        var workspace = new Uri("file:///c:/ws");
        live.ClassModule.Returns(new VBClassModuleSymbol(workspace, workspace, "Form1"));
        program.Session.Symbols.TryGetInstance(Arg.Any<VBRuntimeObjectId>(), out Arg.Any<IObjectInstance?>()).Returns(call =>
        {
            call[1] = live;
            return true;
        });
        program.Session.RunsUnattended.Returns(true);

        var (ended, handled) = program.StartWithAHandlerThatWaits(() =>
        {
            program.SayWhatTheProgramDoes();
            var form = program.Load();
            if (unloaded)
            {
                program.Unload(form);
            }

            return Done;
        });
        await handled.WaitAsync(Patience * 2);
        await EndsAsync(ended);

        Assert.AreEqual("the program waits | the program ends", program.Said);
        var nobody = VBRuntimeErrorInfo.For(VBRuntimeErrorId.NobodyToAnswer, TestLocations.TestLocation, string.Empty);
        Assert.AreEqual(unloaded ? (int?)null : nobody.ErrorId, program.Answered?.ErrorInfo?.AsErrorInfo.ErrorId);
    }

    public enum Handler
    {
        OfAProgramWithAForm,
        OfAProgramWithNoForm,
        OfBeforeTheProgram,
    }

    // the entry point returns with no form loaded, while a handler waits for the turn, or is in a call since before the program: only a program that has a VB6
    // form goes back to its forms for its handlers, and only for its own.
    [TestMethod]
    [DataRow(Handler.OfAProgramWithAForm, "the program waits | the handler ends | the program ends", DisplayName = "a handler of the program, which has a VB6 form")]
    [DataRow(Handler.OfAProgramWithNoForm, "the program ends | the program is over | the handler ends", DisplayName = "a handler of a program that has none")]
    [DataRow(Handler.OfBeforeTheProgram, "the program ends | the program is over | the handler ends", DisplayName = "a handler of before the program")]
    public async Task AnEntryPointThatReturnsWhileAHandlerIsLeft_WaitsForAHandlerOfItsOwn(Handler handler, string said)
    {
        var program = new WaitingProgram(hasVisualBasic6Form: handler is not Handler.OfAProgramWithNoForm);
        using var running = new ManualResetEventSlim();
        RuntimeSemanticsEvaluationResult Handle()
        {
            using (program.Turn.Yield())
            {
                running.Set();
                program.SayWhatTheProgramDoes();
            }

            program.Say("the handler ends");
            return Done;
        }

        Task ended, handled;
        if (handler is Handler.OfBeforeTheProgram)
        {
            handled = program.Raise(Handle);
            Assert.IsTrue(running.Wait(Patience), "the handler never runs");
            ended = program.Start();
        }
        else
        {
            (ended, handled) = program.StartWithAHandlerThatWaits(Handle);
        }

        await handled.WaitAsync(Patience * 2);
        await EndsAsync(ended);

        Assert.AreEqual(said, program.Said);
    }
}
