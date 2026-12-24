using NSubstitute;
using RDCore.Forms.Xaml;
using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External.Forms;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Tests.Cli;

/// <summary>
/// A handler of an event of the session that stops while no program runs (a click on a form a statement showed) waits there when somebody takes the stop
/// (<see cref="IEnvironmentSessionProvider.SessionStopped"/>), and is then the program that waits: it is resumed, stepped and ended as one is.
/// </summary>
[TestClass]
public sealed class SessionEventStopTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static readonly string Handler = string.Join("\r\n",
        "Public Total As Long",
        "Public Sub Clicked()",
        "    Total = 1",
        "    Stop",
        "    Total = Total + 10",
        "    Total = Total + 100",
        "End Sub",
        "Public Sub Main()",
        "End Sub") + "\r\n";

    // the handler, run as an event of the session would be: on a thread of its own, in the session's turn, with no program running.
    private static Task RaiseAsync(EnvironmentSessionProvider provider)
    {
        var session = provider.Session;
        var pipeline = RuntimeExecutionPipeline.Create(session, provider.Image, Substitute.For<IErrorDetailsRecorder>(), CancellationToken.None);
        Assert.IsTrue(session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(session.Symbols.TryResolveValue("Clicked", module!, out var clicked));
        var handler = (VBTypeMemberSymbol)clicked!;
        return Task.Factory.StartNew(
            () => session.Turn.RunEvent(() => pipeline.Invoker.Invoke(handler, session.Symbols.Resolver, [])),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static long Total(IRuntimeSession session)
    {
        Assert.IsTrue(session.Symbols.TryResolveValue("Program", GlobalSymbols.UnresolvedSymbol, out var module));
        Assert.IsTrue(session.Symbols.TryResolveValue("Total", module!, out var total));
        return Convert.ToInt64(session.Symbols.Resolver.GetValue(total!).Value.BoxedValue);
    }

    private static async Task WithSessionAsync(Func<EnvironmentSessionProvider, Task> test)
        => await ModuleWorkspace.InspectAsync([], Handler, async (provider, _, _) =>
        {
            try
            {
                await test(provider);
            }
            finally
            {
                provider.SessionStopped = null;
            }
        });

    // whoever takes the stops, which it says it does, and each stop it was told of.
    private static TaskCompletionSource<ExecuteResult> Takes(EnvironmentSessionProvider provider)
    {
        var told = new TaskCompletionSource<ExecuteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.SessionStopped = stop =>
        {
            told.TrySetResult(stop);
            return Task.FromResult(true);
        };

        return told;
    }

    [TestMethod]
    public async Task AHandlerThatStops_WhenTheStopIsTaken_WaitsThere_AndGoesOnWhenResumed()
        => await WithSessionAsync(async provider =>
        {
            var told = Takes(provider);
            var handled = RaiseAsync(provider);

            var stop = await told.Task.WaitAsync(Patience);
            Assert.AreEqual(ExecutionOutcome.Suspended, stop.Outcome);
            Assert.AreEqual(3, stop.ErrorLine, "the Stop");
            Assert.AreEqual("Program", stop.ErrorModule);
            Assert.AreEqual(ProgramState.Suspended, provider.Execution.State);
            Assert.IsFalse(handled.IsCompleted, "the handler waits");
            Assert.AreEqual(1, Total(provider.Session));

            var resumed = await provider.Execution.ResumeAsync(step: null, CancellationToken.None).WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.Completed, resumed.Outcome);
            await handled.WaitAsync(Patience);
            Assert.AreEqual(111, Total(provider.Session));
            Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
        });

    [TestMethod]
    public async Task AHandlerThatStops_IsSteppedAsAProgramIs()
        => await WithSessionAsync(async provider =>
        {
            var told = Takes(provider);
            var handled = RaiseAsync(provider);
            _ = await told.Task.WaitAsync(Patience);

            var stepped = await provider.Execution.ResumeAsync(StepKind.Over, CancellationToken.None).WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.Suspended, stepped.Outcome);
            Assert.AreEqual(4, stepped.ErrorLine, "the statement after the Stop");
            Assert.AreEqual(1, Total(provider.Session), "the step stops before the statement");

            stepped = await provider.Execution.ResumeAsync(StepKind.Over, CancellationToken.None).WaitAsync(Patience);
            Assert.AreEqual(5, stepped.ErrorLine);
            Assert.AreEqual(11, Total(provider.Session));

            Assert.AreEqual(ExecutionOutcome.Completed, (await provider.Execution.ResumeAsync(step: null, CancellationToken.None).WaitAsync(Patience)).Outcome);
            await handled.WaitAsync(Patience);
            Assert.AreEqual(111, Total(provider.Session));
        });

    [TestMethod]
    public async Task AHandlerThatStops_IsEndedByTerminate_AndGoesNoFurther()
        => await WithSessionAsync(async provider =>
        {
            var told = Takes(provider);
            var handled = RaiseAsync(provider);
            _ = await told.Task.WaitAsync(Patience);

            var ended = await provider.Execution.TerminateAsync(wipe: false).WaitAsync(Patience);

            Assert.IsTrue(ended.Acted);
            await handled.WaitAsync(Patience);
            Assert.AreEqual(1, Total(provider.Session));
            Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
        });

    [TestMethod]
    public async Task AHandlerThatStops_WhenNobodyTakesTheStop_IsStopped()
        => await WithSessionAsync(async provider =>
        {
            var asked = 0;
            provider.SessionStopped = _ =>
            {
                Interlocked.Increment(ref asked);
                return Task.FromResult(false);
            };

            await RaiseAsync(provider).WaitAsync(Patience);

            Assert.AreEqual(1, asked);
            Assert.AreEqual(1, Total(provider.Session), "the Stop stops the handler");
            Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
        });

    [TestMethod]
    public async Task AHandlerThatStops_WithNobodyToTell_IsStopped_AsItWasBefore()
        => await WithSessionAsync(async provider =>
        {
            provider.SessionStopped = null;

            Assert.IsNull(provider.Session.Halt.Gate, "nothing holds a handler that stops");
            await RaiseAsync(provider).WaitAsync(Patience);

            Assert.AreEqual(1, Total(provider.Session));
            Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
        });

    [TestMethod]
    public async Task AHandlerThatStopsAgain_AfterTheFirstWasTaken_IsTakenByTheEventHandledAfterIt()
        => await WithSessionAsync(async provider =>
        {
            var told = Takes(provider);
            var first = RaiseAsync(provider);
            _ = await told.Task.WaitAsync(Patience);
            Assert.AreEqual(ExecutionOutcome.Completed, (await provider.Execution.ResumeAsync(step: null, CancellationToken.None).WaitAsync(Patience)).Outcome);
            await first.WaitAsync(Patience);

            told = Takes(provider);
            var second = RaiseAsync(provider);
            var stop = await told.Task.WaitAsync(Patience);

            Assert.AreEqual(ExecutionOutcome.Suspended, stop.Outcome);
            Assert.AreEqual(1, Total(provider.Session), "the second click set it again");
            Assert.AreEqual(ExecutionOutcome.Completed, (await provider.Execution.ResumeAsync(step: null, CancellationToken.None).WaitAsync(Patience)).Outcome);
            await second.WaitAsync(Patience);
        });

    // the pause is asked for while the program waits for its form, with no instruction left to stop before: it is over with the program it was asked of.
    [TestMethod]
    public async Task APauseOfAProgramThatEndsFirst_StopsNoLaterEvent()
        => await ModuleWorkspace.InspectAsync([], Handler.Replace("    Stop\r\n", string.Empty, StringComparison.Ordinal), async (provider, ran, runAgain) =>
        {
            Assert.AreEqual(ExecutionOutcome.Completed, ran.Outcome, ran.ErrorMessage);
            var session = provider.Session;

            // a loaded form that no host shows: the program waits for it once its Main is over. Its designer is declared, as a program that has a form has one.
            var forms = SessionForms.Of(session);
            var form = new VBRuntimeObjectId();
            forms.Declare(new Dictionary<string, FormDescriptor>
            {
                ["file:///c:/ws/Form1.rdform"] = FormXamlDocumentReader.DescriptorOf(
                    "<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"Form1\" Caption=\"Form1\" />\n"),
            });
            forms.LoadVisualBasic6(session, form);

            var told = Takes(provider);
            var (running, handled) = (Task.CompletedTask, Task.CompletedTask);
            try
            {
                var inItsTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Started(bool isRunning)
                {
                    if (isRunning)
                    {
                        inItsTurn.TrySetResult();
                    }
                }

                session.Turn.Running += Started;
                var run = runAgain();
                running = run;
                await inItsTurn.Task.WaitAsync(Patience);
                session.Turn.Running -= Started;

                // Main makes no call: the one place the program gives its turn up, which lets this event in, is where it waits for its form.
                await Task.Factory.StartNew(
                    () => session.Turn.RunEvent(() => { }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(Patience);
                Assert.IsTrue(provider.Execution.Pause(), "the program runs, waiting for its form");
                forms.EndUnload(form, unloaded: true);
                var ended = await run.WaitAsync(Patience);
                Assert.AreEqual(ExecutionOutcome.Completed, ended.Outcome, ended.ErrorMessage);

                handled = RaiseAsync(provider);
                var came = await Task.WhenAny(told.Task, handled).WaitAsync(Patience);

                Assert.AreSame(handled, came, "a stop was told that nobody asked of this event");
                await handled;
                Assert.AreEqual(111, Total(session));
            }
            finally
            {
                // lets go of whatever still waits: the program for its form, and the handler at the stop it was told of.
                forms.EndUnload(form, unloaded: true);
                if (told.Task.IsCompleted)
                {
                    _ = await provider.Execution.TerminateAsync(wipe: false).WaitAsync(Patience);
                }

                await Task.WhenAll(running, handled).WaitAsync(Patience).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                provider.SessionStopped = null;
            }
        }, debug: true);
}
