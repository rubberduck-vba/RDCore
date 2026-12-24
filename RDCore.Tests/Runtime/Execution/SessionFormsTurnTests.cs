using NSubstitute;
using RDCore.External.Forms;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.Execution.External.Forms;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// The forms of a program that ends are hidden by whichever thread ends it, one that has no turn to give up included, and a handler that shows one of them
/// is done then.
/// </summary>
[TestClass]
public sealed class SessionFormsTurnTests
{
    // a cap on a hang, not a budget: each wait is on the event itself.
    private static readonly TimeSpan Hang = TimeSpan.FromMinutes(1);

    [TestMethod]
    public async Task HidingTheForms_AfterAnEvent_LeavesTheProgramTheTurnItHasBack()
    {
        // left to the collector: a thread that this test leaves behind when it fails can still wait for one.
        var asksFirst = new ManualResetEventSlim();
        var programIsBack = new ManualResetEventSlim();
        var asksSecond = new ManualResetEventSlim();
        var programIsOver = new ManualResetEventSlim();
        static bool Shown(ManualResetEventSlim asks, ManualResetEventSlim until)
        {
            asks.Set();
            until.Wait();
            return false;
        }

        var host = Substitute.For<IFormHost>();
        host.IsShown("Form1").Returns(_ => Shown(asksFirst, programIsBack));
        host.IsShown("Form2").Returns(_ => Shown(asksSecond, programIsOver));

        var turn = new SessionTurn();
        var objects = new SessionExternalObjects(turn);
        var session = Substitute.For<IRuntimeSession>();
        session.Turn.Returns(turn);
        session.ExternalObjects.Returns(objects);
        var forms = new SessionForms();
        forms.HoldWhileRunning(session, host);
        foreach (var name in new[] { "Form1", "Form2" })
        {
            var form = new VBRuntimeObjectId();
            objects.Bind(form, Substitute.For<IExternalObjectOwner>(), name);
            forms.Load(form);
        }

        var open = true;
        await Task.Run(() =>
        {
            Thread hiding;
            turn.Enter();
            using (turn.Yield())
            {
                hiding = new Thread(() =>
                {
                    turn.RunEvent(() => { });
                    forms.HideAll(session);
                }) { IsBackground = true };
                hiding.Start();
                asksFirst.Wait();
            }

            programIsBack.Set();
            asksSecond.Wait();
            open = turn.IsOpenForEvents;
            turn.Exit();
            programIsOver.Set();
            hiding.Join();
        }).WaitAsync(Hang);

        Assert.IsFalse(open, "the turn was open to events while the program had it");
    }

    // the handler's call is a form's modal Show, which returns once the form is hidden: by the program once it goes on, or as the event of the handler that
    // failed ends, whose error none of the program's code runs after.
    [TestMethod]
    [Timeout(120_000)]
    [DataRow(false, DisplayName = "an error of another handler ends the program")]
    [DataRow(true, DisplayName = "the program is stopped")]
    public async Task AProgramThatWaitsForItsForms_IsOver_WhileAHandlerShowsOneOfThem(bool stopped)
    {
        // left to the collector: a thread that this test leaves behind when it fails can still wait for one.
        var hidden = new ManualResetEventSlim();
        var shows = new ManualResetEventSlim();
        var host = Substitute.For<IFormHost>();
        host.IsShown("Form1").Returns(_ => !hidden.IsSet);
        host.When(it => it.Hide("Form1")).Do(_ => hidden.Set());

        var halt = new SessionHalt();
        var turn = new SessionTurn(halt);
        var objects = new SessionExternalObjects(turn);
        var session = Substitute.For<IRuntimeSession>();
        session.Turn.Returns(turn);
        session.Halt.Returns(halt);
        session.Errors.Returns(new SessionErrorState(Substitute.For<ICallStack>()));
        session.ExternalObjects.Returns(objects);
        var forms = new SessionForms();
        forms.HoldWhileRunning(session, host);
        var form = new VBRuntimeObjectId();
        objects.Bind(form, Substitute.For<IExternalObjectOwner>(), "Form1");
        forms.LoadVisualBasic6(session, form);

        using var end = new CancellationTokenSource();
        await Task.Run(() =>
        {
            using var running = turn.RunsUntil(end.Token);
            var program = new Thread(() =>
            {
                turn.Enter();
                _ = forms.WaitWhileLoaded(session, end.Token);
                turn.Exit();
            }) { IsBackground = true };
            program.Start();
            SpinWait.SpinUntil(() => turn.IsRunning && turn.IsOpenForEvents);
            var handler = new Thread(() => turn.RunEvent(() =>
            {
                using (turn.Yield())
                {
                    shows.Set();
                    hidden.Wait();
                }
            })) { IsBackground = true };
            handler.Start();
            shows.Wait();
            if (stopped)
            {
                end.Cancel();
            }
            else
            {
                session.Errors.RaiseUntrappable(VBRuntimeErrorInfo.For(VBRuntimeErrorId.InvalidProcedureCallOrArgument, default, string.Empty));
                forms.HideAllIfEnded(session);
            }

            program.Join();
            handler.Join();
        }).WaitAsync(Hang);

        Assert.AreEqual(stopped ? RuntimeHaltKind.End : (RuntimeHaltKind?)null, halt.Pending, "an error is no End: the program ends with it");
    }

    // a modal form's Show returns once the form is hidden: a handler's Stop that no debugger waits at ends the program there, as an End does.
    [TestMethod]
    [DataRow(RuntimeHaltKind.End)]
    [DataRow(RuntimeHaltKind.Break)]
    public void TheFormsOfAProgramThatAHandlerStops_AreHidden(RuntimeHaltKind stop)
    {
        var host = Substitute.For<IFormHost>();
        host.IsShown("Form1").Returns(true);
        var halt = new SessionHalt();
        var turn = new SessionTurn(halt);
        var objects = new SessionExternalObjects(turn);
        var session = Substitute.For<IRuntimeSession>();
        session.Turn.Returns(turn);
        session.Halt.Returns(halt);
        session.Errors.Returns(new SessionErrorState(Substitute.For<ICallStack>()));
        session.ExternalObjects.Returns(objects);
        var forms = new SessionForms();
        forms.HoldWhileRunning(session, host);
        var form = new VBRuntimeObjectId();
        objects.Bind(form, Substitute.For<IExternalObjectOwner>(), "Form1");
        forms.LoadVisualBasic6(session, form);

        turn.Enter();
        try
        {
            halt.Request(stop);
            forms.HideAllIfEnded(session);
        }
        finally
        {
            turn.Exit();
        }

        host.Received(1).Hide("Form1");
    }
}
