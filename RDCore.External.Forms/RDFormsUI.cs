using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.Forms.Avalonia;
using RDCore.Forms.Avalonia.Rendering;
using RDCore.SDK.Platform;
using System.Diagnostics;
using System.Globalization;

namespace RDCore.External.Forms.RDForms;

/// <summary>
/// Where the RDForms windows of a process run: on a desktop, or headless, with no window anyone can see.
/// </summary>
public enum RDFormsPlatform
{
    /// <summary>
    /// The windows are the desktop's: Windows, X11 or macOS, whichever the process runs on.
    /// </summary>
    Desktop,

    /// <summary>
    /// The windows are drawn and laid out as on a desktop, but are not shown on any screen, and only code can use them.
    /// </summary>
    Headless,
}

// the one Avalonia application of the process, on its UI thread: Avalonia allows one UI thread to a process, and the thread that sets it up is that thread.
// It is a thread of its own, or the process's main thread on macOS (RDFormsUIThread). Every call on an RDForms object is made there, inline when it is made
// there already, as the calls an event's handlers make are.
internal static class RDFormsUI
{
    private const int Failed = unchecked((int)0x80004005);

    // windows that cannot be started are a form the platform cannot create, as on a platform with no form host: REGDB_E_CLASSNOTREG, which the call that
    // creates the form (New, or the program's first use of it) reports as 429.
    private const int CannotStart = unchecked((int)0x80040154);

    private static readonly object Gate = new();
    private static Dispatcher? _dispatcher;
    private static RDFormsPlatform _platform;

    // why the windows could not be started, which every later start of the process is answered with. Avalonia's setup is made once per process
    // (AppBuilder.Setup marks it made before it begins), so one that failed cannot be made again, whatever changed since. Touched under Gate.
    private static string? _failure;

    // the programs whose calls the UI thread is making, the innermost last. An event a form raises while the thread makes a call of the form's own program
    // is the answer to that call; an event of another program's form is not, since that program is waiting on no call. Every program of the process shares
    // the thread. Touched on the UI thread only.
    private static readonly List<RDFormsProgram> Callers = [];

    // how many form hosts hold the windows' messages because a program of theirs runs. While one does, the UI thread makes the programs' calls and dispatches
    // nothing else, as a VB6 program's own thread does: what a window posts, such as the focus SetFocus moves, waits until the program waits for it (DoEvents, a
    // modal Show) or stops. Touched under Gate.
    private static int _holders;
    private static volatile bool _holding;

    // wakes the UI thread, where it waits for a call rather than for the windows' messages (a hold, Served), for a call or for the end of the hold.
    private static readonly AutoResetEvent Arrived = new(false);

    // how many events of the windows the UI thread raised that are not handled yet, one inside another. Touched on the UI thread only.
    private static int _handlers;

    // what is told of an exception of the windows themselves, while a program runs that they end; and whether any was ever told of one. Touched under Gate.
    private static readonly List<Action<Exception>> Failures = [];
    private static bool _aFailureWasTold;

    // whether the UI thread is in its hold, and whether a hold asked for during a call or an event waits for it to be over. Touched on the UI thread only.
    private static bool _inHold;
    private static bool _holdAfterwards;

    // the events the forms raised while a call waited for the clipboard, and how many calls deep the thread was as the wait began, 0 when there is none: on
    // Linux the wait dispatches the windows' messages, and the user's clicks and keys would otherwise be handled in the middle of a statement of the
    // program's. An event raised deeper, by a call made meanwhile, is that call's and is not kept. Touched on the UI thread only.
    private static readonly List<Action> Kept = [];
    private static int _keptAt;

    // whether the UI thread is making a call of `program`, which is what makes an event of that program's forms synchronous.
    public static bool IsInCallOf(RDFormsProgram program) => Callers.Contains(program);

    public static Dispatcher Dispatcher => _dispatcher ?? throw new InvalidOperationException("The RDForms UI thread is not started.");

    // whether the UI thread is started: before it is, the process has no RDForms window. Read under the gate Start writes it under.
    public static bool IsStarted
    {
        get
        {
            lock (Gate)
            {
                return _dispatcher is not null;
            }
        }
    }

    // starts the UI thread on the platform asked for, once per process: the first start says which, and a later one that asks for the other cannot have it.
    // The first start names the application too, with the name of the program it starts for (RDForms' own when it is blank), before the platform is set
    // up, as macOS names its application menu as it sets up. A start after one that failed fails as it did, on either platform.
    public static void Start(RDFormsPlatform platform, string applicationName)
    {
        lock (Gate)
        {
            if (_failure is not null)
            {
                throw new AutomationException(CannotStart, string.Format(CultureInfo.CurrentCulture, ExternalMessages.RDFormsCannotStart, _failure));
            }

            if (_dispatcher is not null)
            {
                // Avalonia sets up one windowing platform per process, for good, so the windows cannot switch. No entry point mixes the two: a process
                // runs its programs all unattended or all attended (--unattended, or the client's Unattended capability), and has one external host.
                if (platform != _platform)
                {
                    throw new AutomationException(Failed, _platform == RDFormsPlatform.Headless
                        ? ExternalMessages.RDFormsWindowsAreHeadless
                        : ExternalMessages.RDFormsWindowsAreOnTheDesktop);
                }

                return;
            }

            Dispatcher started;
            try
            {
                started = RDFormsUIThread.Start(RDFormsUIThread.PlacementOf(platform, OperatingSystem.IsMacOS()), ProcessMainThread.Current, () =>
                {
                    BuilderFor(platform, applicationName).SetupWithoutStarting();
                    var own = Dispatcher.UIThread;
                    if (!own.CheckAccess())
                    {
                        throw new InvalidOperationException("Avalonia's UI thread was set up on another thread of this process.");
                    }

                    ServedThread.Current = new Served();
                    own.UnhandledException += (_, unhandled) => unhandled.Handled = Fail(unhandled.Exception);
                    return own;
                }, (own, token) => own.MainLoop(token));
            }
            catch (Exception failure)
            {
                _failure = failure.Message;
                throw new AutomationException(CannotStart, string.Format(CultureInfo.CurrentCulture, ExternalMessages.RDFormsCannotStart, _failure));
            }

            _platform = platform;
            _dispatcher = started;
            if (_holding)
            {
                started!.Post(HoldMessages, DispatcherPriority.Send);
            }
        }
    }

    // starts the UI thread for a program run unattended, which shows no window: the windows the process has, whichever they are, or headless ones, which need
    // no screen, when it has none yet.
    public static void StartUnattended(string applicationName)
    {
        lock (Gate)
        {
            if (_dispatcher is null)
            {
                Start(RDFormsPlatform.Headless, applicationName);
            }
        }
    }

    // the name of the application of the windows: the program's, or RDForms' own when the program's is blank. Read and renamed on the UI thread; a rename
    // shows where the platform reads the name again.
    public static string ApplicationName
    {
        get => Application.Current?.Name ?? string.Empty;
        set => Application.Current!.Name = string.IsNullOrWhiteSpace(value) ? RDFormsApplication.DefaultName : value;
    }

    // RDForms' own application, which its controls' look is made for, named for the program, on the platform asked for.
    private static AppBuilder BuilderFor(RDFormsPlatform platform, string applicationName)
    {
        var named = RDFormsApplication.Configure(applicationName);
        return platform switch
        {
            RDFormsPlatform.Headless => named.UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }),
            _ => named.UsePlatformDetect(),
        };
    }

    // makes a call of `program` on the UI thread, and answers what it returned: the program is the one the call is made of, whose forms' events are the
    // answer to it. What fails there fails the call, as a server's failure does.
    public static T Run<T>(RDFormsProgram program, Func<T> call)
    {
        var dispatcher = Dispatcher;
        if (dispatcher.CheckAccess())
        {
            if (SynchronizationContext.Current is not HandlerContext handler)
            {
                return Make(program, call);
            }

            // a call a handler makes: what RDForms awaits comes back to the UI thread.
            SynchronizationContext.SetSynchronizationContext(handler.Windows);
            try
            {
                return Make(program, call);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(handler);
            }
        }

        // the call is made for the event of the external host its thread handles, if any: what a handler of the form calls there is too.
        var raised = RemoteAutomationServer.HandlingEvent;

        // what such a handler asks of the automation apartment is made by this thread, when the apartment waits for this thread's event. So is what any
        // other call made inside this one asks, in the loop of a message box: the apartment waits no less.
        var asker = EventThread.IsWaitedFor ? new EventThread() : null;
        Func<T> asked = () =>
        {
            var outer = RemoteAutomationServer.HandlingEvent;
            var outerAsker = EventThread.Asker;
            RemoteAutomationServer.HandlingEvent = raised;
            EventThread.Asker = asker ?? outerAsker;
            try
            {
                return Run(program, call);
            }
            finally
            {
                RemoteAutomationServer.HandlingEvent = outer;
                EventThread.Asker = outerAsker;
            }
        };

        // the call completes on the UI thread, which is never the thread that waits for it.
#pragma warning disable VSTHRD002
        // the UI thread waits for the server's call that raised the event this thread waits for: it makes this one there, and dispatches nothing.
        if (ServedCall.OfEvent is { } waited && waited.TryAsk(asked, out var made))
        {
            asker?.WaitFor(made);
            return made.GetAwaiter().GetResult();
        }

        var answer = dispatcher.InvokeAsync(asked, DispatcherPriority.Send).GetTask();
        _ = Arrived.Set();
        asker?.WaitFor(answer);
        return answer.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    public static void Run(RDFormsProgram program, Action call) => Run(program, () =>
    {
        call();
        return true;
    });

    private static T Make<T>(RDFormsProgram program, Func<T> call)
    {
        Callers.Add(program);
        try
        {
            return call();
        }
        catch (Exception exception) when (exception is not AutomationException)
        {
            throw new AutomationException(Failed, exception.Message);
        }
        finally
        {
            Callers.RemoveAt(Callers.Count - 1);
            HoldIfAsked();
        }
    }

    // waits on the UI thread, on a frame of its own, for what a window completes there: the windows' messages are handled meanwhile, timers' included. What it
    // fails with is thrown.
    public static void WaitFor(Task shown)
    {
        if (!shown.IsCompleted)
        {
            var frame = new DispatcherFrame();
            _ = shown.ContinueWith(_ => Dispatcher.Post(() => frame.Continue = false, DispatcherPriority.Send), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
        }

#pragma warning disable VSTHRD002 // the task is complete: this reads what it failed with, and does not wait.
        shown.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    public static T WaitFor<T>(Task<T> shown)
    {
        WaitFor((Task)shown);
#pragma warning disable VSTHRD002 // the task is complete: this reads its result, and does not wait.
        return shown.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    // raises an event of the windows to the program, whose handlers run on this thread or make this thread wait for them.
    public static void Raise(IAutomationEventSink sink, string name, object?[] arguments, RDFormsProgram program)
    {
        _handlers++;
        try
        {
            _ = Handle<object?>(() =>
            {
                sink.OnEvent(new AutomationEvent(name, arguments, IsInCallOf(program), Serve));
                return null;
            });
        }
        finally
        {
            _handlers--;
            HoldIfAsked();
        }
    }

    // makes a call that can run the program's handlers on this thread. What a handler calls outside RDForms can wait for work of its own, which must not go on
    // on this thread, since it is the one that waits: it goes on on the thread pool, as it does when a thread of the program's makes the call.
    public static T Handle<T>(Func<T> call)
    {
        var windows = SynchronizationContext.Current;
        if (windows is null or HandlerContext)
        {
            return call();
        }

        SynchronizationContext.SetSynchronizationContext(new HandlerContext(windows));
        try
        {
            return call();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(windows);
        }
    }

    // calls a member of an object of the program's, by its name or by its dispatch identifier, for a call of the program's, which waits for it.
    public static object? Call(SessionObjectReference called, string? name, int dispatchId, AutomationInvocation invocation, object?[] arguments)
        => Handle(() => called.Host.Invoke(new SessionObjectCall(called.SessionObject, name, dispatchId, invocation, arguments, IsSynchronous: true, Serve)));

    // begins the hold that was asked for during a call or an event, once the last of them is over.
    private static void HoldIfAsked()
    {
        if (_holdAfterwards && Callers.Count == 0 && _handlers == 0)
        {
            _holdAfterwards = false;
            Dispatcher.Post(HoldMessages, DispatcherPriority.Send);
        }
    }

    // tells `failed` of an exception of the windows themselves (one no call of the program's made, as a window draws or takes input in) until it is disposed.
    public static IDisposable OnFailure(Action<Exception> failed)
    {
        lock (Gate)
        {
            Failures.Add(failed);
        }

        return new Listening(failed);
    }

    // whether an exception of the windows is handled: one nobody was told of ends the process. Once a run was told of one, it is ending, and the process's
    // windows with it: what they still throw, after the run stopped listening too, is let go, so that the run ends with its message.
    private static bool Fail(Exception failure)
    {
        Action<Exception>[] told;
        lock (Gate)
        {
            told = [.. Failures];
            if (told.Length == 0)
            {
                return _aFailureWasTold;
            }

            _aFailureWasTold = true;
        }

        foreach (var failed in told)
        {
            failed(failure);
        }

        return true;
    }

    private sealed class Listening(Action<Exception> failed) : IDisposable
    {
        public void Dispose()
        {
            lock (Gate)
            {
                _ = Failures.Remove(failed);
            }
        }
    }

    // the context a handler runs in: it waits as the windows' own does, and what it awaits goes on on the thread pool, where a context posts unless it says
    // otherwise.
    private sealed class HandlerContext : SynchronizationContext
    {
        public HandlerContext(SynchronizationContext windows)
        {
            Windows = windows;
            if (windows.IsWaitNotificationRequired())
            {
                SetWaitNotificationRequired();
            }
        }

        public SynchronizationContext Windows { get; }

        public override SynchronizationContext CreateCopy() => this;

        public override int Wait(IntPtr[] waitHandles, bool waitAll, int millisecondsTimeout) => Windows.Wait(waitHandles, waitAll, millisecondsTimeout);
    }

    // the UI thread as the threads that ask it for calls see it, while it waits for something else than them. Only their calls are made, and none of the
    // windows' messages: a window raises nothing in the middle of a handler that waits.
    private sealed class Served : ServedThread
    {
        public override void Serve() => Dispatcher.RunJobs(DispatcherPriority.Send);

        public override void WaitFor(WaitHandle done)
        {
            WaitHandle[] either = [done, Arrived];
            while (!done.WaitOne(0))
            {
                Dispatcher.RunJobs(DispatcherPriority.Send);
                if (WaitOrDraw(either) == 0)
                {
                    return;
                }
            }
        }
    }

    // makes a call that waits for the clipboard, or ends windows, on the UI thread, and has the events raised meanwhile raised after it, in their order.
    public static T KeepEvents<T>(Func<T> wait)
    {
        var outer = _keptAt;
        _keptAt = Callers.Count;
        try
        {
            return wait();
        }
        finally
        {
            _keptAt = outer;
            if (outer == 0)
            {
                foreach (var raise in Kept)
                {
                    Dispatcher.Post(raise, DispatcherPriority.Normal);
                }

                Kept.Clear();
            }
        }
    }

    // keeps an event for after KeepEvents' call: false, for an event to raise now, when there is none or a call made meanwhile raises it.
    public static bool Keep(Action raise)
    {
        if (_keptAt == 0 || Callers.Count != _keptAt)
        {
            return false;
        }

        Kept.Add(raise);
        return true;
    }

    // does the work that waits on the UI thread, held or not: what a DoEvents dispatches.
    public static void Pump() => Dispatcher.RunJobs(null);

    // ends the windows that closed while the UI thread is held: the drawing that waits holds their controls, and on Windows each posts the end of its window
    // class. Avalonia tells each window of its last drawing at the input's priority, and that holds it too. A program that opens and unloads forms with no
    // DoEvents would pile them up. The events raised meanwhile, such as those of the focus a SetFocus moves, wait for the program, as the Paint events and the
    // timers do.
    public static void FinishClosing()
    {
        if (_holding)
        {
            _ = KeepEvents(() =>
            {
                Dispatcher.RunJobs(DispatcherPriority.Input);
                return true;
            });
        }
    }

    // what an event that waits for its handlers lets through meanwhile: their calls, and while a program runs nothing else. The hold of that program waits for
    // the event to be over, so its calls are made here, as they come, for the time the event has to give and no longer: a handler outside this process has calls
    // of its own to make on this thread.
    public static void Serve(TimeSpan time)
    {
        Dispatcher.RunJobs(_holding ? DispatcherPriority.Send : null);
        var began = Stopwatch.GetTimestamp();
        for (var left = time; left > TimeSpan.Zero && _holding && Callers.Count == 0; left = time - Stopwatch.GetElapsedTime(began))
        {
            _ = WaitOrDraw([Arrived], left);
            Dispatcher.RunJobs(DispatcherPriority.Send);
        }
    }

    // waits for one of the handles, or until a ProgressBar's last Value is due, which it draws: no other window message is handled here. Every wait of the
    // thread while a program runs is made here, or the bars of a program that computes stay behind.
    private static int WaitOrDraw(WaitHandle[] handles, TimeSpan? limit = null)
    {
        var due = RDFormsFormWindow.DrawProgress();
        return WaitHandle.WaitAny(handles, limit is { } at && (due is null || at < due) ? at : due ?? Timeout.InfiniteTimeSpan);
    }

    // a form host's program starts or stops running.
    public static void Hold(bool running)
    {
        lock (Gate)
        {
            _holders += running ? 1 : -1;
            var holding = _holders > 0;
            if (holding == _holding)
            {
                return;
            }

            _holding = holding;
            if (holding)
            {
                _dispatcher?.Post(HoldMessages, DispatcherPriority.Send);
            }
            else
            {
                _ = Arrived.Set();
            }
        }
    }

    // on the UI thread: makes the programs' calls, and runs no other job, until no program runs. A hold asked for while a call is being made or an event is
    // handled begins once it is over, since what it waits on serves the calls meanwhile: the program can wait for that event itself, in a DoEvents.
    private static void HoldMessages()
    {
        if (_inHold || !_holding)
        {
            return;
        }

        if (Callers.Count > 0 || _handlers > 0)
        {
            _holdAfterwards = true;
            return;
        }

        _inHold = true;
        try
        {
            while (_holding)
            {
                Dispatcher.RunJobs(DispatcherPriority.Send);
                if (_holding)
                {
                    _ = WaitOrDraw([Arrived]);
                }
            }
        }
        finally
        {
            _inHold = false;
        }
    }
}
