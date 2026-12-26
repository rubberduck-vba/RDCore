using NSubstitute;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Hosting;
using RDCore.External.Protocol;
using RDCore.External.Windows.Automation;
using RDCore.External.Windows.Forms;
using RDCore.Tests.Runtime.Execution;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RDCore.Tests.External;

/// <summary>
/// A call that the thread of the forms makes on the automation apartment: the thread makes what the handlers of an event of that call ask of it while it waits. Any
/// other thread only waits. What it asks of a server for one of those handlers is made by the thread of that event.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class ServedCallTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static void OnAServedThread(Action run) => Assert.IsTrue(new SessionTurnTests.AskedThread().Run(run).Join(Bound), "the thread never came back");

    // a thread like the one a server raises its events on: it is in COM's multithreaded apartment.
    [SupportedOSPlatform("windows")]
    internal static Task OnAServersThread(Action run)
    {
        var made = new Task(run);
        var thread = new Thread(() => made.RunSynchronously(TaskScheduler.Default)) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return made;
    }

    // waits for it as a call to a server waits: COM's calls to the waiting thread come in meanwhile.
    private static bool Waited(Task made) => ((IAsyncResult)made).AsyncWaitHandle.WaitOne(Bound);

    internal static void IsDone(Task made)
    {
        Assert.IsTrue(Waited(made), "the server's thread waits still");
        Assert.AreEqual(TaskStatus.RanToCompletion, made.Status, made.Exception?.ToString());
    }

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

    // the forms' thread answers the thread of an event that the apartment waits for: what it calls a server for is called from that thread, and fails for the caller.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void WhatAServedThreadAsksOfAServer_WhileItAnswersAnEventsThread_IsMadeOnThatThread()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        var asker = new EventThread();
        int raisedOn = 0, madeOn = 0;
        ServedCall? served = null;
        AutomationException? failed = null;
        var answer = new Task(() =>
        {
            EventThread.Asker = asker;
            server.Reset(new Resettable(() =>
            {
                madeOn = Environment.CurrentManagedThreadId;
                served = ServedCall.Made;
            }));
            failed = Assert.ThrowsExactly<AutomationException>(() => server.Reset(new Resettable(() => throw new AutomationException(1, "fails"))));
        });

        var isAnswered = apartment.Invoke(() =>
        {
            var raising = new Thread(() =>
            {
                raisedOn = Environment.CurrentManagedThreadId;
                _ = new SessionTurnTests.AskedThread().Run(() => answer.RunSynchronously(TaskScheduler.Default));
                asker.WaitFor(answer);
            }) { IsBackground = true };
            raising.Start();
            return raising.Join(Bound);
        });

        Assert.IsTrue(isAnswered, "the event's thread waits still");
        Assert.AreEqual(TaskStatus.RanToCompletion, answer.Status);
        Assert.AreEqual(raisedOn, madeOn);
        Assert.IsNotNull(served, "an event of the second call has no thread to ask");
        Assert.AreEqual(1, failed?.HResult);
    }

    // a call that enters the apartment is made on it, inside the call it is in; its failure is the entering thread's.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void ACallThatEntersTheApartment_IsMadeOnIt_WhileItWaitsInACall()
    {
        using var apartment = new ComApartment();
        var isOnTheApartment = false;
        AutomationException? failed = null;
        Task? entering = null;

        var isBack = apartment.Invoke(() =>
        {
            entering = OnAServersThread(() =>
            {
                isOnTheApartment = apartment.Enter(() => apartment.IsCurrent);
                failed = Assert.ThrowsExactly<AutomationException>(() => apartment.Enter<object>(() => throw new AutomationException(1, "fails")));
            });
            return Waited(entering);
        });

        Assert.IsTrue(isBack, "the server's thread waits still");
        IsDone(entering!);
        Assert.IsTrue(isOnTheApartment);
        Assert.AreEqual(1, failed?.HResult);
    }

    // a call that was queued first is another's, such as another program's: it waits for the apartment's own call to be over.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void ACallThatEntersTheApartment_LetsNoQueuedCallIn()
    {
        using var apartment = new ComApartment();
        var made = new System.Collections.Concurrent.ConcurrentQueue<string>();
        bool Make(string call)
        {
            made.Enqueue(call);
            return true;
        }

        var queued = new Thread(() => apartment.Invoke(() => Make("queued"))) { IsBackground = true };
        var isBack = apartment.Invoke(() =>
        {
            queued.Start();

            // its call is queued once it waits.
            _ = SpinWait.SpinUntil(() => !queued.IsAlive || (queued.ThreadState & ThreadState.WaitSleepJoin) != 0, Bound);
            var isEntered = Waited(OnAServersThread(() => apartment.Enter(() => Make("entered"))));
            _ = Make("over");
            return isEntered;
        });

        Assert.IsTrue(isBack, "the server's thread waits still");
        Assert.IsTrue(queued.Join(Bound), "the queued call was never made");
        CollectionAssert.AreEqual(new[] { "entered", "over", "queued" }, made.ToArray());
    }

    // COM can't carry a call to an apartment that is gone: the call fails, and is not taken for one that was made.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void ACallThatEntersAnApartmentThatIsGone_Fails()
    {
        var apartment = new ComApartment();
        var thread = apartment.Invoke(() => Thread.CurrentThread)!;
        apartment.Dispose();
        Assert.IsTrue(thread.Join(Bound), "the apartment's thread never ended");
        AutomationException? failed = null;

        IsDone(OnAServersThread(() => failed = Assert.ThrowsExactly<AutomationException>(() => apartment.Enter(() => true))));

        Assert.IsTrue(failed!.HResult < 0);
    }

    // what was held while a program ran is dispatched before the apartment's thread ends: Microsoft Forms waits for a message of its own that was not. A key posted
    // to the thread stands for it, which needs no window and no Microsoft Forms; the pump of a program that runs never takes it.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void WhatWasHeld_IsDispatched_BeforeTheApartmentsThreadEnds()
    {
        var apartment = new ComApartment { HoldsMessages = true };
        var offered = 0;
        var isPosted = false;
        Thread? thread = null;

        IsDone(OnAServersThread(() => isPosted = apartment.Invoke(() =>
        {
            thread = Thread.CurrentThread;
            _ = apartment.TranslateKeys(_ => ++offered > 0);
            return PostThreadMessage(ComApartment.Native.GetCurrentThreadId(), ComApartment.Native.WM_KEYFIRST, IntPtr.Zero, IntPtr.Zero);
        })));
        apartment.Dispose();

        Assert.IsTrue(thread!.Join(Bound), "the apartment's thread never ended");
        Assert.IsTrue(isPosted, "the key was not posted");
        Assert.AreEqual(1, offered, "the held key was left in the queue");
    }

    // the program can end just after the apartment found its messages held, and before it waits: what was held is dispatched all the same. What another thread
    // sends a window of the apartment's is taken as it looks for COM's messages, which is then: the window ends the program.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void WhatWasHeld_IsDispatched_WhenTheProgramEndsAsTheApartmentGoesToWait()
    {
        const uint endTheProgram = 0x8000; // WM_APP
        var apartment = new ComApartment { HoldsMessages = true };
        using var offered = new ManualResetEventSlim();
        var window = IntPtr.Zero;
        var isPosted = false;
        var isSent = false;
        var isCallOver = false;
        var isEndedAfterTheCall = false;
        Thread? thread = null;
        Desktop.WindowProcedure ending = (handle, message, wParam, lParam) =>
        {
            if (message != endTheProgram)
            {
                return Desktop.DefWindowProc(handle, message, wParam, lParam);
            }

            isEndedAfterTheCall = isCallOver;
            apartment.HoldsMessages = false;
            return IntPtr.Zero;
        };
        var sender = new Thread(() =>
        {
            _ = SpinWait.SpinUntil(() => Volatile.Read(ref window) != IntPtr.Zero, Bound);
            Volatile.Write(ref isSent, SendNotifyMessage(Volatile.Read(ref window), endTheProgram, IntPtr.Zero, IntPtr.Zero));
        }) { IsBackground = true };
        sender.Start();

        IsDone(OnAServersThread(() => thread = apartment.Invoke(() =>
        {
            _ = apartment.TranslateKeys(_ =>
            {
                offered.Set();
                return true;
            });
            var made = Desktop.CreateWindowEx(0, "STATIC", string.Empty, 0, 0, 0, 0, 0, -3 /* HWND_MESSAGE */, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            _ = SetWindowLongPtr(made, -4 /* GWLP_WNDPROC */, Marshal.GetFunctionPointerForDelegate(ending));
            isPosted = PostThreadMessage(ComApartment.Native.GetCurrentThreadId(), ComApartment.Native.WM_KEYFIRST, IntPtr.Zero, IntPtr.Zero);
            Volatile.Write(ref window, made);

            // a spin, which takes no message, as a wait can: what is sent is left for the pump.
            _ = SpinWait.SpinUntil(() => Volatile.Read(ref isSent), Bound);
            isCallOver = true;
            return Thread.CurrentThread;
        })));
        var isOffered = offered.Wait(Bound);

        // ending the apartment dispatches the key too, so whether it was offered is read before.
        apartment.Dispose();

        Assert.IsTrue(thread!.Join(Bound), "the apartment's thread never ended");
        GC.KeepAlive(ending);
        Assert.IsTrue(isPosted, "the key was not posted");
        Assert.IsTrue(isSent, "the end of the program was not sent");
        Assert.IsTrue(isEndedAfterTheCall, "the program ended during the call, not as the apartment went to wait");
        Assert.IsTrue(isOffered, "the held key was left in the queue when the program ended");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint thread, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SendNotifyMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    // the 64-bit processes' one, which the tests run in.
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

    // what a form is asked is asked on the apartment, which is inside the call that waits for the event: by the event's thread, or by the forms' thread that
    // answers it. An object that isn't a form fails there, which needs no Microsoft Forms.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    [DataRow(false, DisplayName = "by the event's thread")]
    [DataRow(true, DisplayName = "by the forms' thread, for the event's")]
    public void WhatAFormIsAsked_WhileTheApartmentWaitsForTheEvent_IsAnswered(bool isAskedByTheFormsThread)
    {
        using var apartment = new ComApartment();
        var forms = new WindowsFormHost(apartment);
        AutomationException? failed = null;
        void Ask() => failed = Assert.ThrowsExactly<AutomationException>(() => forms.IsShown(new object()));
        var asker = new EventThread();
        var answer = new Task(() =>
        {
            EventThread.Asker = asker;
            Ask();
        });
        Task? handled = null;

        var isAnswered = apartment.Invoke(() => apartment.Counted(() =>
        {
            handled = OnAServersThread(() => EventThread.Handle(isWaitedFor: true, () =>
            {
                if (!isAskedByTheFormsThread)
                {
                    Ask();
                    return;
                }

                _ = new SessionTurnTests.AskedThread().Run(() => answer.RunSynchronously(TaskScheduler.Default));
                asker.WaitFor(answer);
            }));
            return Waited(handled);
        }));

        Assert.IsTrue(isAnswered, "the event's thread waits still");
        IsDone(handled!);
        Assert.AreEqual(unchecked((int)0x80070057), failed?.HResult);
    }

    // a server raises its events on a thread of its own, as Excel does: the apartment waits for the one raised inside its call, and not for one its user causes.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void AnEventRaisedOnAnotherThread_IsWaitedForOnlyInsideACallOfTheApartment()
    {
        using var apartment = new ComApartment();
        var seen = new List<(bool IsHere, bool IsWaitedFor)>();
        var sink = Substitute.For<IAutomationEventSink>();
        sink.When(listening => listening.OnEvent(Arg.Any<AutomationEvent>())).Do(_ => seen.Add((EventThread.IsHere, EventThread.IsWaitedFor)));
        bool Raise()
        {
            var raising = new Thread(() => ComAutomationServer.Raise(apartment, sink, "Changed", [], dispatchId: null)) { IsBackground = true };
            raising.Start();
            return raising.Join(Bound);
        }

        Assert.IsTrue(apartment.Invoke(() => apartment.Counted(() => Raise())));
        Assert.IsTrue(Raise());

        CollectionAssert.AreEqual(new[] { (true, true), (true, false) }, seen);
    }

    // a thread that handles an event calls a server from where it is, and as any other thread once it is done.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void AnEventsThread_CallsAServerItself()
    {
        using var apartment = new ComApartment();
        using var server = new ComAutomationServer(apartment);
        var isOnTheApartment = new List<bool>();
        var enumerator = new Resettable(() => isOnTheApartment.Add(apartment.IsCurrent));

        EventThread.Handle(isWaitedFor: false, () => server.Reset(enumerator));
        server.Reset(enumerator);

        CollectionAssert.AreEqual(new[] { false, true }, isOnTheApartment);
    }

    // an enumerator of the runtime's own, which the server resets where it makes its calls.
    private sealed class Resettable(Action reset) : System.Collections.IEnumerator
    {
        public object? Current => null;

        public bool MoveNext() => false;

        public void Reset() => reset();
    }

    // an event raised while a modal window's loop waits for its user finds the apartment free to make other calls.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void TheApartment_IsBlockedInsideACall_AndNotInAModalWindowsLoop()
    {
        using var apartment = new ComApartment();
        bool IsBlocked()
        {
            var isBlocked = false;
            var looking = new Thread(() => isBlocked = apartment.IsBlocked) { IsBackground = true };
            looking.Start();
            Assert.IsTrue(looking.Join(Bound));
            return isBlocked;
        }

        bool inACall = false, inTheLoop = true, inACallOfTheLoop = false, afterTheLoop = false;
        var before = IsBlocked();
        var onIt = apartment.Invoke(() => apartment.IsBlocked);
        _ = apartment.Invoke(() => apartment.Counted(() =>
        {
            inACall = IsBlocked();
            var isOver = false;
            var other = new Thread(() =>
            {
                _ = apartment.Invoke(() => inTheLoop = IsBlocked());
                _ = apartment.Invoke(() => apartment.Counted(() =>
                {
                    inACallOfTheLoop = IsBlocked();
                    return isOver = true;
                }));
            }) { IsBackground = true };
            other.Start();
            apartment.PumpUntil(() => isOver);
            afterTheLoop = IsBlocked();
            return true;
        }));
        var after = IsBlocked();

        Assert.IsFalse(before);
        Assert.IsTrue(onIt, "an event it raises itself is handled on it");
        Assert.IsTrue(inACall);
        Assert.IsFalse(inTheLoop);
        Assert.IsTrue(inACallOfTheLoop);
        Assert.IsTrue(afterTheLoop);
        Assert.IsFalse(after);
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

        // on another thread: an await above can go on on the one that made the call, which is then not to wait for itself.
        Assert.IsTrue(await Task.Run(() => waiting.Join(Bound)), "the thread waits still");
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
