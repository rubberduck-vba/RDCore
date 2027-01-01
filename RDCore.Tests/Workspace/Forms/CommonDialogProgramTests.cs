using Avalonia.Threading;
using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.Forms.Xaml;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.External;
using Events = RDCore.Forms.Model.Events;
using Methods = RDCore.Forms.Model.Methods;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// A program that shows a CommonDialog of its RDForms form: the call waits for the user, whom a stand-in for the system's dialog plays, and the program's
/// handlers run meanwhile. A stop, an <c>End</c> and a handler's error don't close the dialog. The windows are headless.
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("External host")]
public sealed class CommonDialogProgramTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(1);

    private static (string, string, FormDescriptor) Form(string name, params string[] handler) => (name, string.Join("\r\n", [
        $"Attribute VB_Name = \"{name}\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        "Private Sub Timer1_Timer()",
        .. handler,
        "End Sub",
        string.Empty]),
        FormXamlDocumentReader.DescriptorOf(
            $"<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"{name}\">\n" +
            "  <CommonDialog Name=\"Dialog1\" />\n" +
            "  <Timer Name=\"Timer1\" />\n" +
            "</Form>\n"));

    // the program unloads its forms once it is done with them, or it would wait for the user to. An error there is the run's, whatever the body
    // resumes: a form left loaded would hang the test.
    private static string MainOf(params string[] body) => ModuleWorkspace.StandardModule("Program",
        ["Public Sub Main()", "Dim i As Integer", "Dim b As Boolean", "Dim d As RDForms.CommonDialog", "Dim o As Object", .. body,
            "On Error GoTo 0", "For i = Forms.Count - 1 To 0 Step -1", "Unload Forms(i)", "Next", "End Sub"]);

    private static readonly string Shows = MainOf("b = Form1.Dialog1.ShowOpen", "Debug.Print \"answer \" & b");

    private static string OutputOf(ExecuteResult result) => string.Join("|", result.Output.Select(line => line.Trim()));

    // a form host whose forms show the user no dialog of the system's: `answer` is what its user does, given the form and the method. ShowPrinter, which
    // shows none, is the window's to answer.
    private sealed class Answered(IFormHost forms, Func<RDFormsForm, string, Task<bool>> answer) : IFormHost
    {
        public bool IsAvailable => forms.IsAvailable;

        public bool HostsVisualBasic6Forms => forms.HostsVisualBasic6Forms;

        public object Create(FormDefinition form)
        {
            var created = forms.Create(form);
            var hosted = RDFormsAutomationServer.HandleOf(created).Form;
            var window = hosted.ShowCommonDialog;
            hosted.ShowCommonDialog = (dialog, method, given)
                => ReferenceEquals(method, Methods.ShowPrinter) ? window(dialog, method, given) : answer(hosted, method.Name);
            return created;
        }

        public void Show(object form, bool modal, object? owner = null) => forms.Show(form, modal, owner);

        public void Hide(object form) => forms.Hide(form);

        public bool IsShown(object form) => forms.IsShown(form);

        public string GetCaption(object form) => forms.GetCaption(form);

        public void SetCaption(object form, string caption) => forms.SetCaption(form, caption);

        public FormBounds GetBounds(object form) => forms.GetBounds(form);

        public void SetBounds(object form, FormBounds bounds) => forms.SetBounds(form, bounds);

        public void Leave(object form) => forms.Leave(form);

        public void Destroy(object form) => forms.Destroy(form);

        public void Hold(bool running) => forms.Hold(running);

        public void DoEvents() => forms.DoEvents();
    }

    // a dialog that stays open until the test closes it, once Holds is set, and says that it was opened; until then, the user chooses a file at once.
    private sealed class HeldDialog
    {
        private volatile bool _holds;

        public bool Holds
        {
            get => _holds;
            set => _holds = value;
        }

        public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> Answer(RDFormsForm form, string method)
        {
            if (!Holds)
            {
                return Task.FromResult(true);
            }

            _ = Opened.TrySetResult();
            return Closed.Task;
        }
    }

    private static ExternalWorld InTheProgramsProcess(Func<RDFormsForm, string, Task<bool>> answer)
        => VisualBasicFormLifecycleTests.RDFormsWorld(forms => new Answered(forms, answer));

    // the forms across the external host's pipe, as they are where the platform hosts them there.
    private static (ExternalHost Host, IFormHost Forms) InTheFormsHost(Func<RDFormsForm, string, Task<bool>> answer, TimeProvider? clock = null)
    {
        var (automation, forms) = RDFormsHosting.Compose(
            UnavailableAutomationServer.Instance, UnavailableFormHost.Instance, ProgramCoercion.Of, new FormsOptions { VB = VisualBasicFormsHost.RDForms, Headless = true });
        return (ExternalHosts.InThisProcess(automation, new Answered(forms, answer), clock: clock), forms);
    }

    private static async Task InspectAsync(
        ExternalWorld world, string main, (string, string, FormDescriptor)[] forms,
        Func<EnvironmentSessionProvider, ExecuteResult, Func<Task<ExecuteResult>>, Task> inspect,
        bool debug = false, VBExecutionEngine engine = VBExecutionEngine.Interpreter,
        bool unattended = false, Func<RuntimeEnvironmentProfile, RuntimeEnvironmentProfile>? environment = null)
        => await ModuleWorkspace.InspectAsync([], main, inspect, cancelWhen: null, debug,
            new ModuleWorkspace.WorkspaceLibraries([], VisualBasicFormLifecycleTests.Shipped, Outside: world), SupportedLanguages.VB6,
            engine: engine, environment: environment, forms: forms, unattended: unattended).WaitAsync(Bound * 3);

    // automation is refused in every run here: a dialog of the program's own form is one of its controls' members, which the policy lets through.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AShow_AnswersABoolean_HoweverItIsBound_UnderAPolicyThatRefusesAutomation(VBExecutionEngine engine)
        => InspectAsync(
            InTheProgramsProcess((_, method) => Task.FromResult(method == "ShowOpen")),
            MainOf(
                "If Form1.Dialog1.ShowOpen Then Debug.Print \"open\"",
                "If Not Form1.Dialog1.ShowSave Then Debug.Print \"not saved\"",
                "Set d = Form1.Dialog1", "Debug.Print TypeName(d.ShowSave)",
                "Set o = Form1.Dialog1", "Debug.Print o.ShowOpen",
                "Debug.Print CallByName(Form1.Dialog1, \"ShowSave\", VbMethod)",
                "On Error Resume Next", "Form1.Dialog1.ShowPrinter", "Debug.Print Err.Number"),
            [Form("Form1")],
            (_, result, _) =>
            {
                Assert.AreEqual(ExecutionOutcome.Completed, result.Outcome, result.ErrorMessage);
                Assert.AreEqual("open|not saved|Boolean|True|False|482", OutputOf(result));
                return Task.CompletedTask;
            }, engine: engine, environment: profile => profile with { Policy = ExecutionPolicy.Default with { Automation = new(ExecutionPolicyMode.Block) } });

    // the timer's event is raised once the dialog is open, and the user closes the dialog once its handler returned.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(new[] { "Debug.Print \"tick\"" }, "tick|answer True", ExecutionOutcome.Completed, 0, DisplayName = "prints")]
    [DataRow(new[] { "Me.Hide", "Debug.Print \"tick\"" }, "tick|answer True", ExecutionOutcome.Completed, 0, DisplayName = "hides the form")]
    [DataRow(new[] { "Unload Me", "Debug.Print \"tick\"" }, "tick|answer True", ExecutionOutcome.Completed, 0, DisplayName = "unloads the form")]
    [DataRow(new[] { "Debug.Print \"tick \" & Form2.Dialog1.ShowSave" }, "tick False|answer True", ExecutionOutcome.Completed, 0,
        DisplayName = "shows another form's dialog")]
    [DataRow(new[] { "Debug.Print \"tick\"", "End" }, "tick", ExecutionOutcome.Halted, 0, DisplayName = "ends the program")]
    [DataRow(new[] { "Debug.Print \"tick\"", "Err.Raise 5" }, "tick", ExecutionOutcome.RuntimeError, 5, DisplayName = "fails")]
    public async Task ATimersHandler_RunsWhileTheDialogIsOpen_AndTheProgramGoesOnOrEndsOnceItIsClosed(
        string[] handler, string printed, ExecutionOutcome outcome, int number)
    {
        static Task<bool> Answer(RDFormsForm form, string method)
        {
            if (method == "ShowSave")
            {
                return Task.FromResult(false);
            }

            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    form.Raise(form.Model.Controls.Single(control => control.Name == "Timer1"), Events.Timer, []);
                }
                finally
                {
                    closed.SetResult(true);
                }
            }, DispatcherPriority.Background);
            return closed.Task;
        }

        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            await InspectAsync(InTheProgramsProcess(Answer), Shows, [Form("Form1", handler), Form("Form2")],
                async (_, first, runAgain) =>
                {
                    Assert.AreEqual((outcome, number, printed), (first.Outcome, first.ErrorNumber, OutputOf(first)), $"{engine}: {first.ErrorMessage}");
                    var next = await runAgain().WaitAsync(Bound);
                    Assert.AreEqual((outcome, number, printed), (next.Outcome, next.ErrorNumber, OutputOf(next)),
                        $"{engine}, the next run: {next.ErrorMessage}");
                }, engine: engine);
        }
    }

    // the dialog's call is one of an automation object: the debugger's Stop ends it after its grace, with the host the dialog is in.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    public async Task AStop_InTheFormsHost_EndsTheCallOfAnOpenDialog_AndTheNextRunShowsItsOwn()
    {
        var dialog = new HeldDialog();
        var clock = new HeldExternalHost.ArmedClock();
        var (host, forms) = InTheFormsHost(dialog.Answer, clock);
        using (host)
        {
            try
            {
                await InspectAsync(ExternalHosts.WorldOf(host), Shows, [Form("Form1")],
                    async (provider, first, runAgain) =>
                    {
                        Assert.AreEqual("answer True", OutputOf(first), first.ErrorMessage);
                        dialog.Holds = true;
                        var running = runAgain();
                        await dialog.Opened.Task.WaitAsync(Bound);

                        var ending = provider.Execution.TerminateAsync(wipe: true);
                        await clock.Armed.Task.WaitAsync(Bound);
                        Assert.IsFalse(running.IsCompleted, "the call has its grace to return");
                        clock.PassTheGrace();

                        var stopped = await running.WaitAsync(Bound);
                        Assert.AreEqual((ExecutionOutcome.Halted, string.Empty), (stopped.Outcome, OutputOf(stopped)), stopped.ErrorMessage);
                        Assert.IsTrue((await ending.WaitAsync(Bound)).Acted);
                        Assert.IsNull(host.Running, "the host that shows the dialog is ended");

                        // the dialog goes with its process, which is this one here.
                        dialog.Holds = false;
                        dialog.Closed.SetResult(true);
                        forms.Hold(false);

                        var next = await runAgain().WaitAsync(Bound);
                        Assert.AreEqual(ExecutionOutcome.Completed, next.Outcome, next.ErrorMessage);
                        Assert.AreEqual("answer True", OutputOf(next));
                        Assert.AreEqual(2, host.Running?.Number);
                    }, debug: true);
            }
            finally
            {
                _ = dialog.Closed.TrySetResult(true);
                forms.Hold(false);
            }
        }
    }

    // no code closes the dialog: the stop is answered at its bound, and stands.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public async Task AStop_InTheProgramsProcess_SaysItIsStillStopping_AndTheRunIsOverOnceTheUserClosesTheDialog(VBExecutionEngine engine)
    {
        var dialog = new HeldDialog();
        try
        {
            await InspectAsync(InTheProgramsProcess(dialog.Answer), Shows, [Form("Form1")],
                async (provider, first, runAgain) =>
                {
                    Assert.AreEqual("answer True", OutputOf(first), first.ErrorMessage);
                    dialog.Holds = true;
                    var running = runAgain();
                    await dialog.Opened.Task.WaitAsync(Bound);

                    using var bound = new CancellationTokenSource();
                    var ending = provider.Execution.TerminateAsync(wipe: true, bound.Token);
                    await bound.CancelAsync();
                    Assert.IsTrue((await ending.WaitAsync(Bound)).Stopping);
                    Assert.IsFalse(running.IsCompleted, "the dialog is open");

                    dialog.Holds = false;
                    dialog.Closed.SetResult(true);
                    var stopped = await running.WaitAsync(Bound);
                    Assert.AreEqual((ExecutionOutcome.Halted, string.Empty), (stopped.Outcome, OutputOf(stopped)), stopped.ErrorMessage);

                    Assert.AreEqual("answer True", OutputOf(await runAgain().WaitAsync(Bound)));
                }, debug: true, engine: engine);
        }
        finally
        {
            _ = dialog.Closed.TrySetResult(true);
        }
    }

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(false, "Form1.Dialog1.ShowOpen", DisplayName = "in the program's process")]
    [DataRow(true, "Form1.Dialog1.ShowOpen", DisplayName = "in the forms' host")]
    [DataRow(false, "CallByName Form1.Dialog1, \"ShowOpen\", VbMethod", DisplayName = "by CallByName")]
    public async Task ADialog_InAProgramRunUnattended_IsShownToNobody_AndFailsTheRun(bool acrossThePipe, string shows)
    {
        var shown = false;
        Task<bool> Answer(RDFormsForm form, string method)
        {
            shown = true;
            return Task.FromResult(true);
        }

        var (host, _) = InTheFormsHost(Answer);
        using (host)
        {
            await InspectAsync(
                acrossThePipe ? ExternalHosts.WorldOf(host) : InTheProgramsProcess(Answer), MainOf("On Error Resume Next", shows, "Debug.Print \"after\""),
                [Form("Form1")], (_, result, _) =>
                {
                    Assert.AreEqual((ExecutionOutcome.RuntimeError, "VBR50001"), (result.Outcome, result.ErrorCode), result.ErrorMessage);
                    StringAssert.Contains(result.ErrorVerbose, "ShowOpen");
                    Assert.AreEqual(string.Empty, OutputOf(result));
                    return Task.CompletedTask;
                }, unattended: true);
        }

        Assert.IsFalse(shown);
    }
}
