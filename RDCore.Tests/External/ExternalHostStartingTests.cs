using NSubstitute;
using RDCore.External.Client;
using RDCore.External.Forms;
using System.Collections.Concurrent;

namespace RDCore.Tests.External;

/// <summary>
/// While the external host starts, only what needs it waits for it: a call does. What is only told to a running host, and disposing of the host, do not.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class ExternalHostStartingTests
{
    private static readonly TimeSpan Hang = StartingExternalHost.Hang;

    // a thread that others ask for calls, as the windows' thread is. It has a synchronization context, whose work it does only while it serves.
    private sealed class AskedThread : ServedThread
    {
        private readonly ConcurrentQueue<Action> _asked = new();
        private readonly AutoResetEvent _arrived = new(false);

        // completes once the thread waits for something, and serves.
        public TaskCompletionSource Waits { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> RunAsync<T>(Func<T> run) => Task.Factory.StartNew(() =>
        {
            Current = this;
            SynchronizationContext.SetSynchronizationContext(new Context(this));
            return run();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        public Task<Thread> AskAsync()
        {
            var made = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
            Ask(() => made.SetResult(Thread.CurrentThread));
            return made.Task;
        }

        private void Ask(Action call)
        {
            _asked.Enqueue(call);
            _ = _arrived.Set();
        }

        public override void Serve()
        {
            while (_asked.TryDequeue(out var call))
            {
                call();
            }
        }

        public override void WaitFor(WaitHandle done)
        {
            Waits.TrySetResult();
            while (!done.WaitOne(0))
            {
                Serve();
                _ = WaitHandle.WaitAny([done, _arrived]);
            }
        }

        private sealed class Context(AskedThread thread) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state) => thread.Ask(() => d(state));
        }
    }

    [TestMethod]
    public async Task WhileItStarts_DoEventsTheTitleTheThemeAndTheHold_DoNotWaitForIt()
    {
        using var external = new StartingExternalHost();
        IFormHost forms = new RemoteAutomationServer(external.Host);
        external.Host.Prepare();
        _ = await external.Starting.Task.WaitAsync(Hang);

        await Task.Run(() =>
        {
            forms.DoEvents();
            forms.ApplicationName = "Payroll";
            forms.KeepSystemTheme = true;
            forms.Hold(true);
            forms.Hold(false);
            Assert.IsNull(external.Host.Running, "a host that is starting is not running yet");
        }).WaitAsync(Hang);
    }

    // what was said while the host started is not lost: it is told before the first window.
    [TestMethod]
    public async Task WhatIsSaidWhileItStarts_IsToldBeforeTheFirstWindow()
    {
        var hosted = Substitute.For<IFormHost>();
        bool? held = null;
        (string Name, bool Theme, bool? Held)? told = null;
        hosted.When(each => each.Hold(Arg.Any<bool>())).Do(call => held = call.Arg<bool>());
        hosted.Create(Arg.Any<FormDefinition>()).Returns(_ =>
        {
            told = (hosted.ApplicationName, hosted.KeepSystemTheme, held);
            return new object();
        });
        using var external = new StartingExternalHost(hosted);
        IFormHost forms = new RemoteAutomationServer(external.Host);
        external.Host.Prepare();
        _ = await external.Starting.Task.WaitAsync(Hang);
        await Task.Run(() =>
        {
            forms.ApplicationName = "Payroll";
            forms.KeepSystemTheme = true;
            forms.Hold(true);
        }).WaitAsync(Hang);

        external.LetItStart();
        _ = await Task.Run(() => forms.Create(new FormDefinition("Form1", ReadOnlyMemory<byte>.Empty))).WaitAsync(Hang);

        Assert.AreEqual(("Payroll", true, true), told);
    }

    // comesUp: the process came up just as it was asked to stop.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dispose_WhileTheProcessStarts_GivesTheStartUp(bool comesUp)
    {
        using var external = new StartingExternalHost { ComesUpWhenStopped = comesUp };
        external.Host.Prepare();
        _ = await external.Starting.Task.WaitAsync(Hang);
        var call = Task.Run(() => external.Host.TryConnect(out _));

        // only being asked to stop ends the start.
        await Task.Run(external.Host.Dispose).WaitAsync(Hang);

        Assert.IsTrue(external.Stopped.Task.IsCompleted, "the process was not asked to stop");
        await external.Disposed.Task.WaitAsync(Hang);
        Assert.IsNull(external.Host.Running);
        Assert.IsFalse(await call.WaitAsync(Hang), "a call that waits for a start that is given up is one of a host that cannot be started");
        Assert.AreEqual(1, external.Made, "a host that was disposed of starts no other process");
    }

    [TestMethod]
    public async Task Dispose_BeforeTheProcessIsMade_StartsNone()
    {
        using var external = new StartingExternalHost { IsMadeLate = true };
        external.Host.Prepare();
        await external.Making.Task.WaitAsync(Hang);

        await Task.Run(external.Host.Dispose).WaitAsync(Hang);

        external.LetItBeMade.Set();
        await external.Disposed.Task.WaitAsync(Hang);
        Assert.AreEqual(0, external.Started, "the process that was made too late was started");
    }

    [TestMethod]
    public async Task ACallWhileItStarts_WaitsForThatStart()
    {
        using var external = new StartingExternalHost();
        external.Host.Prepare();
        _ = await external.Starting.Task.WaitAsync(Hang);
        var thread = new AskedThread();
        var call = thread.RunAsync(external.Host.Connect);
        await thread.Waits.Task.WaitAsync(Hang);

        external.LetItStart();

        var connected = await call.WaitAsync(Hang);
        Assert.AreEqual(1, external.Made);
        Assert.AreSame(external.Host.Running, connected);
    }

    [TestMethod]
    public async Task ACallThatWaitedForAStartThatFailed_MakesItsOwn()
    {
        using var external = new StartingExternalHost { FirstFails = true };
        external.Host.Prepare();
        _ = await external.Starting.Task.WaitAsync(Hang);
        var thread = new AskedThread();
        var call = thread.RunAsync(external.Host.Connect);
        await thread.Waits.Task.WaitAsync(Hang);

        external.LetItStart();

        var connected = await call.WaitAsync(Hang);
        Assert.AreEqual(2, external.Made);
        Assert.AreSame(external.Host.Running, connected);
        Assert.IsTrue(external.Disposed.Task.IsCompleted, "the process that did not come up was not let go of");
    }

    // the program is told of neither the failure nor the host: it is over.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ARunStoppedWhileItWaitsForTheStart_IsCut(bool fails)
    {
        using var external = new StartingExternalHost { FirstFails = fails };
        using var stop = new CancellationTokenSource();
        var stopped = new RunCalls(external.Host);
        using var ends = stopped.EndsWith(stop.Token);
        var thread = new AskedThread();
        var call = thread.RunAsync(() =>
        {
            using var making = RunCalls.OnThisThread(stopped);
            return external.Host.TryConnect(out _);
        });
        await thread.Waits.Task.WaitAsync(Hang);

        await stop.CancelAsync();
        external.LetItStart();

        Assert.IsFalse(await call.WaitAsync(Hang), "a stopped run was given a host");
        Assert.IsTrue(stopped.IsCut);
        Assert.AreEqual(1, external.Made, "a host was started for a stopped run");
        Assert.AreEqual(!fails, external.Host.Running is not null, "a host that came up stays for the next run");
    }

    [TestMethod]
    public async Task AThreadOthersAskForCalls_MakesThem_WhileTheStartItAskedForIsMade()
    {
        using var external = new StartingExternalHost();
        var thread = new AskedThread();
        var call = thread.RunAsync(() => (external.Host.Connect(), Thread.CurrentThread));
        var starter = await external.Starting.Task.WaitAsync(Hang);

        var asked = await thread.AskAsync().WaitAsync(Hang);

        Assert.IsFalse(call.IsCompleted, "the start is not over");
        external.LetItStart();
        var (connected, caller) = await call.WaitAsync(Hang);
        Assert.AreSame(external.Host.Running, connected);
        Assert.AreSame(caller, asked);
        Assert.AreNotSame(caller, starter, "the start was made by the thread that needs the host");
    }

    // the start of a process resumes on the context of the thread that makes it: made on the thread that waits for it, it would never end.
    [TestMethod]
    public async Task AThreadWithAContextOfItsOwn_ThatIsFirstToNeedTheHost_DoesNotFreeze()
    {
        using var external = new StartingExternalHost();
        var call = new AskedThread().RunAsync(external.Host.Connect);
        _ = await external.Starting.Task.WaitAsync(Hang);

        external.LetItStart();

        Assert.AreSame(await call.WaitAsync(Hang), external.Host.Running);
    }
}
