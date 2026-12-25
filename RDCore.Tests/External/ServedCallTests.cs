using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Hosting;
using RDCore.External.Protocol;
using RDCore.External.Windows.Automation;
using RDCore.Tests.Runtime.Execution;
using System.Runtime.Versioning;

namespace RDCore.Tests.External;

/// <summary>
/// A call that the thread of the forms makes on the automation apartment: the thread makes what the handlers of an event of that call ask of it while it waits. Any
/// other thread only waits.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ServedCallTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static void OnAServedThread(Action run) => Assert.IsTrue(new SessionTurnTests.AskedThread().Run(run).Join(Bound), "the thread never came back");

    // what raises an event of a server's object, and waits for its handler, which calls the server so many times: each call does what is given, on the thread that
    // raised the event. A reply given is the handler's answer, whatever its calls do.
    internal static Action Listened(int callsOfAHandler, Action called, Task<AutomationEventResult>? reply = null)
    {
        IAutomationEventSink? sink = null;
        var platform = Substitute.For<IAutomationServer>();
        platform.CreateObject("Book.Cell").Returns(new object());
        platform.When(server => server.Advise(Arg.Any<object>(), Arg.Any<IAutomationEventSink>())).Do(advised => sink = advised.Arg<IAutomationEventSink>());
        platform.ClassNameOf(Arg.Any<object>()).Returns(_ =>
        {
            called();
            return "Book.Cell";
        });
        var service = new ExternalAutomationService(platform);
        var cell = service.Create(new AutomationCreateParams { ProgId = "Book.Cell" }).Handle;
        _ = service.Advise(new AutomationAdviseParams { Source = cell });
        service.RaiseOnClient = raised =>
        {
            var handled = Task.Run(() =>
            {
                for (var made = 0; made < callsOfAHandler; made++)
                {
                    _ = service.ClassName(new AutomationClassNameParams { Target = cell, HandlingEvent = raised.Event });
                }

                return new AutomationEventResult { Arguments = [] };
            });
            return reply ?? handled;
        };
        return () => sink!.OnEvent(new AutomationEvent("Changed", [], isSynchronous: true, _ => { }));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void OnlyTheCallOfAServedThread_IsServed()
    {
        using var apartment = new ComApartment();
        ServedCall? served = null;

        var before = apartment.Invoke(() => ServedCall.Made);
        OnAServedThread(() => served = apartment.Invoke(() => ServedCall.Made));
        var after = apartment.Invoke(() => ServedCall.Made);

        Assert.IsNull(before);
        Assert.IsNotNull(served);
        Assert.IsNull(after);
    }

    // a modal window on the apartment lets other calls in: one of another program's is not served, and the outer one is again once it returns.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void ACallMadeInsideAServedOne_IsNotServed()
    {
        using var apartment = new ComApartment();
        ServedCall? outer = null, inner = null, then = null;

        OnAServedThread(() => apartment.Invoke(() =>
        {
            var isMade = false;
            outer = inner = ServedCall.Made;
            var other = new Thread(() => apartment.Invoke(() =>
            {
                inner = ServedCall.Made;
                return isMade = true;
            })) { IsBackground = true };
            other.Start();
            apartment.PumpUntil(() => isMade);
            then = ServedCall.Made;
            return true;
        }));

        Assert.IsNotNull(outer);
        Assert.IsNull(inner);
        Assert.AreSame(outer, then);
    }

    // a server's failure is the call's: the thread that waited has it, and waits no more.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void AServedCallThatFails_FailsOnItsOwnThread_WhichGoesOn()
    {
        using var apartment = new ComApartment();
        AutomationException? failed = null;

        OnAServedThread(() =>
        {
            try
            {
                _ = apartment.Invoke<object>(() => throw new AutomationException(unchecked((int)0x800A03EC), "The sheet is protected."));
            }
            catch (AutomationException failure)
            {
                failed = failure;
            }
        });

        Assert.AreEqual(unchecked((int)0x800A03EC), failed?.HResult);
        Assert.IsTrue(apartment.Invoke(() => true), "the apartment goes on too");
    }

    // the environment host goes while the form's thread makes a call of the event's handler: the event has no answer, and nothing waits for one.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void AnEnvironmentHostThatGoes_WhileItsHandlersCallIsMade_LeavesNothingWaiting()
    {
        using var apartment = new ComApartment();
        var reply = new TaskCompletionSource<AutomationEventResult>();
        var isAsked = false;
        var raise = Listened(callsOfAHandler: 1, () => isAsked = ServedCall.OfEvent!.TryAsk(() =>
        {
            reply.SetException(new IOException("The environment host is gone."));
            return true;
        }, out _), reply.Task);

        // the event comes on a thread of its own, as a COM server's does, while the apartment waits for the server.
        var isRaised = false;
        OnAServedThread(() => isRaised = apartment.Invoke(() =>
        {
            var raising = new Thread(() => raise()) { IsBackground = true };
            raising.Start();
            return raising.Join(Bound);
        }));

        Assert.IsTrue(isAsked);
        Assert.IsTrue(isRaised, "the event waits for its handler still");
    }

    // each answer is waited for on this thread: after an await, the rest of the test could run on the thread that made the call, and wait for itself.
    [TestMethod]
    public void WhatIsAsked_IsMadeOnTheThreadThatWaits_UntilTheCallIsOver()
    {
        var call = new ServedCall();
        var waits = 0;
        var waiting = new Thread(() =>
        {
            waits = Environment.CurrentManagedThreadId;
            call.Wait();
        }) { IsBackground = true };
        waiting.Start();

        Assert.IsTrue(call.TryAsk(() => Environment.CurrentManagedThreadId, out var made));
        Assert.AreEqual(made.WaitAsync(Bound).GetAwaiter().GetResult(), waits);

        // what fails fails for the one that asked, and the thread goes on.
        Assert.IsTrue(call.TryAsk<int>(() => throw new AutomationException(1, "fails"), out var failed));
        _ = Assert.ThrowsExactly<AutomationException>(() => failed.WaitAsync(Bound).GetAwaiter().GetResult());

        call.Over();
        Assert.IsTrue(waiting.Join(Bound), "the thread waits still");
        Assert.IsFalse(call.TryAsk(() => 1, out _));
    }

    // an event of a call that is let in while the handler of another event waits is not of the form's thread's call; the outer event still is once it is over.
    [TestMethod]
    public void AnEventInsideAnothersHandler_LeavesTheOuterOneItsCall()
    {
        var call = new ServedCall();
        var seen = new List<ServedCall?>();
        Action? raise = null;
        raise = Listened(callsOfAHandler: 2, () =>
        {
            seen.Add(ServedCall.OfEvent);
            if (seen.Count == 1)
            {
                Raise(null);
            }
        });
        void Raise(ServedCall? inside)
        {
            ServedCall.Made = inside;
            try
            {
                raise!();
            }
            finally
            {
                ServedCall.Made = null;
            }
        }

        Raise(call);

        CollectionAssert.AreEqual(new[] { call, null, null, call }, seen);
        Assert.IsNull(ServedCall.OfEvent);
    }
}
