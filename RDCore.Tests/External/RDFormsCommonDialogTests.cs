using Avalonia.Threading;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.External.Protocol;
using RDCore.SDK.Workspace.Forms;
using System.Globalization;
using FormError = RDCore.Forms.Model.FormError;
using FormErrorException = RDCore.Forms.Model.FormErrorException;

namespace RDCore.Tests.External;

/// <summary>
/// A call that shows a CommonDialog's dialog, made of the RDForms automation server: it waits until the user, whom the test plays, closes the dialog, and
/// answers what they did. The windows are headless.
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("External host")]
public sealed class RDFormsCommonDialogTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(1);

    private const int VisualBasicError = unchecked((int)0x800A0000);

    // the forms of one program, and the dialogs the user is shown, whose answers the test gives.
    private sealed class Program : IDisposable
    {
        private readonly List<object> _forms = [];

        public RDFormsFormHost Host { get; } = new(new RDFormsAutomationServer(RDFormsPlatform.Headless, ProgramCoercion.Of));

        public object Create(string name, bool unattended = false)
        {
            var form = Host.Create(new FormDefinition(name, ReadOnlyMemory<byte>.Empty)
            {
                Kind = FormDesignerKind.RDForms,
                Caption = name,
                DesignerText = $"<Form xmlns=\"https://rubberduckvba.ca/schemas/rdforms\" FormatVersion=\"1\" Name=\"{name}\">\n" +
                    "  <CommonDialog Name=\"Dialog1\" />\n</Form>\n",
                Unattended = unattended,
            });
            _forms.Add(form);
            return form;
        }

        // the dialog of a form, as its user answers it: what `answer` gives, told the method.
        public static void Answers(object form, Func<string, Task<bool>> answer)
            => RDFormsAutomationServer.HandleOf(form).Form.ShowCommonDialog = (_, method, _) => answer(method.Name);

        // a call of a member of the form's dialog, on the calling thread.
        public object? Invoke(object form, string member, params object?[] arguments)
        {
            var dialog = Host.Server.Invoke(form, "Dialog1", AutomationInvocation.Get, [], [], CultureInfo.InvariantCulture)!;
            return Host.Server.Invoke(dialog, member, AutomationInvocation.Method, arguments, new bool[arguments.Length], CultureInfo.InvariantCulture);
        }

        // the same, on a thread of the program's: the windows' thread is the one that waits.
        public Task<object?> CallAsync(object form, string member, params object?[] arguments)
            => Task.Run(() => Invoke(form, member, arguments)).WaitAsync(Bound);

        public bool TakesInput(object form)
            => RDFormsUI.Run(Host.Server.Program, () => RDFormsAutomationServer.HandleOf(form).Form.Window.IsEnabled);

        public void Dispose()
        {
            foreach (var form in _forms)
            {
                Host.Destroy(form);
            }
        }
    }

    private static TaskCompletionSource<bool> Dialog() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // what happens while the dialog is open: a message of the windows, which their thread handles once it waits.
    private static void WhileOpen(Action happens) => Dispatcher.UIThread.Post(happens, DispatcherPriority.Background);

    [TestMethod]
    [DataRow("ShowOpen", true, true)]
    [DataRow("ShowOpen", false, false)]
    [DataRow("ShowSave", true, false)]
    [DataRow("ShowSave", false, true)]
    public async Task AShow_WaitsForItsDialog_WhileTheOtherFormsTakeNoInput_AndAnswersWhatTheUserDid(string method, bool chosen, bool isShown)
    {
        using var program = new Program();
        var (form, other) = (program.Create("Form1"), program.Create("Form2"));
        if (isShown)
        {
            program.Host.Show(form, modal: false);
        }

        (string Method, bool Own, bool Other)? seen = null;
        Program.Answers(form, shown =>
        {
            var dialog = Dialog();
            WhileOpen(() =>
            {
                seen = (shown, program.TakesInput(form), program.TakesInput(other));
                dialog.SetResult(chosen);
            });
            return dialog.Task;
        });

        Assert.AreEqual(chosen, await program.CallAsync(form, method));

        Assert.AreEqual((method, true, false), seen);
        Assert.IsTrue(program.TakesInput(other), "the other form takes input again");
    }

    [TestMethod]
    public async Task ADialogThatFails_FailsTheCallWithItsError_AndTheOtherFormsTakeInputAgain()
    {
        using var program = new Program();
        var (form, other) = (program.Create("Form1"), program.Create("Form2"));
        Program.Answers(form, _ =>
        {
            var dialog = Dialog();
            WhileOpen(() => dialog.SetException(new FormErrorException(FormError.CancelWasSelected)));
            return dialog.Task;
        });

        var failure = await Assert.ThrowsExactlyAsync<AutomationException>(() => program.CallAsync(form, "ShowOpen"));

        Assert.AreEqual(VisualBasicError | FormError.CancelWasSelected.Number, failure.HResult);
        Assert.IsTrue(program.TakesInput(other));
    }

    // no stand-in: the form's own window answers.
    [TestMethod]
    [DataRow("ShowOpen", new object[] { }, 445, DisplayName = "a headless window has no such dialog")]
    [DataRow("ShowOpen", new object[] { "a" }, 450, DisplayName = "an argument")]
    [DataRow("ShowPrinter", new object[] { }, 482, DisplayName = "ShowPrinter")]
    public async Task AShowThatShowsNothing_IsTheErrorOfTheFormsWindow(string method, object[] arguments, int number)
    {
        using var program = new Program();

        var failure = await Assert.ThrowsExactlyAsync<AutomationException>(() => program.CallAsync(program.Create("Form1"), method, arguments));

        Assert.AreEqual(VisualBasicError | number, failure.HResult);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "unloaded")]
    [DataRow(false, DisplayName = "hidden")]
    public async Task AFormThatGoesWhileItsDialogIsOpen_IsAnsweredOnceTheUserClosesIt(bool unloaded)
    {
        using var program = new Program();
        var (form, other) = (program.Create("Form1"), program.Create("Form2"));
        program.Host.Show(form, modal: false);
        Program.Answers(form, _ =>
        {
            var dialog = Dialog();
            WhileOpen(() =>
            {
                if (unloaded)
                {
                    program.Host.Destroy(form);
                }
                else
                {
                    program.Host.Hide(form);
                }

                dialog.SetResult(true);
            });
            return dialog.Task;
        });
        Program.Answers(other, _ => Task.FromResult(false));

        Assert.IsTrue(await program.CallAsync(form, "ShowOpen") is true);

        Assert.IsTrue(program.TakesInput(other), "the other form takes input again");
        Assert.IsTrue(await program.CallAsync(other, "ShowOpen") is false, "the other form's dialog");
    }

    // a handler opens the second form's dialog while the first one's is open, and the user closes the first one first: its call is the one that waits.
    [TestMethod]
    public async Task TwoFormsDialogs_OpenAtOnce_AreEachAnswered_TheLastOneOpenedFirst()
    {
        using var program = new Program();
        var (first, second) = (program.Create("Form1"), program.Create("Form2"));
        var (firstDialog, secondDialog) = (Dialog(), Dialog());
        var answered = new List<(string, object?)>();
        (bool First, bool Second)? seen = null;
        Program.Answers(first, _ =>
        {
            WhileOpen(() => answered.Add(("second", program.Invoke(second, "ShowSave"))));
            return firstDialog.Task;
        });
        Program.Answers(second, _ =>
        {
            firstDialog.SetResult(true);
            WhileOpen(() =>
            {
                seen = (program.TakesInput(first), program.TakesInput(second));
                secondDialog.SetResult(false);
            });
            return secondDialog.Task;
        });

        answered.Add(("first", await program.CallAsync(first, "ShowOpen")));

        CollectionAssert.AreEqual(new (string, object?)[] { ("second", false), ("first", true) }, answered);
        Assert.AreEqual((false, false), seen);
        Assert.IsTrue(program.TakesInput(first) && program.TakesInput(second), "both take input again");
    }

    [TestMethod]
    public async Task AnUnattendedProgramsForm_ShowsNoDialog()
    {
        using var program = new Program();
        var form = program.Create("Form1", unattended: true);
        var shown = false;
        Program.Answers(form, _ =>
        {
            shown = true;
            return Task.FromResult(true);
        });

        var failure = await Assert.ThrowsExactlyAsync<AutomationException>(() => program.CallAsync(form, "ShowSave"));

        Assert.AreEqual(ExternalProtocol.NoDialogs, failure.HResult);
        Assert.IsFalse(shown);
    }
}
