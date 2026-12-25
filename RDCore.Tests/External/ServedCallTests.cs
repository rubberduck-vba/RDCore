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
/// other thread waits as it did.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ServedCallTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static void OnAServedThread(Action run) => Assert.IsTrue(new SessionTurnTests.AskedThread().Run(run).Join(Bound), "the thread never came back");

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

    // a modal window on the apartment lets other calls in: one of another program's is not the form's thread's, and that one's goes on after it.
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

    [TestMethod]
    public async Task WhatIsAsked_IsMadeOnTheThreadThatWaits_UntilTheCallIsOver()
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
        Assert.AreEqual(await made.WaitAsync(Bound), waits);

        // what fails fails for the one that asked, and the thread goes on.
        Assert.IsTrue(call.TryAsk<int>(() => throw new AutomationException(1, "fails"), out var failed));
        _ = await Assert.ThrowsExactlyAsync<AutomationException>(() => failed.WaitAsync(Bound));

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
        IAutomationEventSink? sink = null;
        var platform = Substitute.For<IAutomationServer>();
        platform.CreateObject("Book.Cell").Returns(new object());
        platform.When(server => server.Advise(Arg.Any<object>(), Arg.Any<IAutomationEventSink>())).Do(advised => sink = advised.Arg<IAutomationEventSink>());
        platform.ClassNameOf(Arg.Any<object>()).Returns(_ =>
        {
            seen.Add(ServedCall.OfEvent);
            if (seen.Count == 1)
            {
                Raise(null);
            }

            return "Book.Cell";
        });
        var service = new ExternalAutomationService(platform);
        var cell = service.Create(new AutomationCreateParams { ProgId = "Book.Cell" }).Handle;
        _ = service.Advise(new AutomationAdviseParams { Source = cell });

        // each handler calls the server twice, on the thread that raised its event.
        service.RaiseOnClient = raised => Task.Run(() =>
        {
            _ = service.ClassName(new AutomationClassNameParams { Target = cell, HandlingEvent = raised.Event });
            _ = service.ClassName(new AutomationClassNameParams { Target = cell, HandlingEvent = raised.Event });
            return new AutomationEventResult { Arguments = [] };
        });
        void Raise(ServedCall? inside)
        {
            ServedCall.Made = inside;
            try
            {
                sink!.OnEvent(new AutomationEvent("Changed", [], isSynchronous: true, _ => { }));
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
