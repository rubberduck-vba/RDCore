using Avalonia.LogicalTree;
using Avalonia.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RDCore.CLI.Host.Handlers;
using RDCore.External.Client;
using RDCore.External.Forms;
using RDCore.External.Forms.RDForms;
using RDCore.Forms.Avalonia.Controls;
using RDCore.Parsing;
using RDCore.Runtime.Semantics;
using RDCore.Runtime.Support.Host;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Platform.Components;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.External;
using Button = Avalonia.Controls.Button;
using Window = Avalonia.Controls.Window;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// While a program waits at a stop in the handler of an event that a call of its own raised, the thread of the external host that raised the event waits for the
/// handler. A watch, and a statement typed at the stop, call the objects of that thread all the same, as the handler itself does, and the program can then be
/// continued or stopped.
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("External host")]
public sealed class WatchAtAStopOfAHandlerTests
{
    // a cap on a hang, not a budget.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static readonly string Form = string.Join("\r\n",
        "VERSION 5.00",
        "Begin VB.Form Form1 ",
        "   Caption         =   \"The form\"",
        "   ClientHeight    =   3195",
        "   Begin VB.TextBox Text1 ",
        "      TabIndex        =   0",
        "      Text            =   \"as designed\"",
        "   End",
        "   Begin VB.CommandButton Command1 ",
        "      TabIndex        =   1",
        "   End",
        "End",
        "Attribute VB_Name = \"Form1\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
        "Option Explicit",
        "Private Sub Command1_Click()",
        "    Stop",
        "    Debug.Print Text1.Text",
        "    Unload Me",
        "End Sub",
        string.Empty);

    private static readonly string ShowsTheForm = StandardModule("Program",
        "Public Sub Main()",
        "Form1.Show vbModal",
        "Debug.Print \"back\"",
        "End Sub");

    // stops the program in Command1_Click, and hands the stop to the test: the user clicks the button once the form is shown, inside the program's own call.
    private static async Task StoppedInTheClickAsync(Func<EnvironmentSessionProvider, ExternalHost, Task> test)
    {
        using var lab = new EventfulServer { HostsForms = true };
        using var host = new ExternalHost(lab.NewProcess, NullLogger<ExternalHost>.Instance);
        RDFormsUI.Start(RDFormsPlatform.Headless, string.Empty);
        var user = new RDCore.Forms.Avalonia.Rendering.RDFormsProgram();
        var clicking = RDFormsUI.Run(user, () => Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => Dispatcher.UIThread.Post(
            () => window.GetLogicalDescendants().OfType<Button>().FirstOrDefault(button => RDFormsControl.GetInstance(button) is { Name: "Command1" })
                ?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)), DispatcherPriority.Background)));
        try
        {
            await InspectAsync([], ShowsTheForm, (provider, stopped, _) => AtTheStopAsync(provider, stopped, host, test), debug: true,
                libraries: new WorkspaceLibraries(["VB", "VBRUN"], EventfulServer.Libraries, Outside: ExternalHosts.WorldOf(host)),
                language: SupportedLanguages.VB6, forms: [("Form1", Form, FormDesigner.Read(Form)!)]);
        }
        finally
        {
            RDFormsUI.Run(user, clicking.Dispose);
        }
    }

    // whatever the test finds, the program is over before its session is.
    private static async Task AtTheStopAsync(
        EnvironmentSessionProvider provider, ExecuteResult stopped, ExternalHost host, Func<EnvironmentSessionProvider, ExternalHost, Task> test)
    {
        Assert.AreEqual(ExecutionOutcome.Suspended, stopped.Outcome, stopped.ErrorMessage);
        try
        {
            await test(provider, host);
        }
        finally
        {
            _ = await new HostDebugTerminateHandler(provider).Handle(new HostDebugTerminateParams { Wipe = true }, CancellationToken.None).WaitAsync(Bound);
        }
    }

    // what the user does next: Stop ends the program, and Continue goes on to its end, where the handler and Main have printed the rest.
    private static async Task ThenAsync(EnvironmentSessionProvider provider, bool stops, string printed)
    {
        if (stops)
        {
            // asked of the execution itself, which answers once the program is over, however long that takes: the request gives up after a while.
            Assert.IsTrue((await provider.Execution.TerminateAsync(wipe: true).WaitAsync(Bound)).Acted);
            Assert.AreEqual(ProgramState.Idle, provider.Execution.State);
            return;
        }

        var ended = await new HostDebugResumeHandler(provider, NullLogger<HostDebugResumeHandler>.Instance)
            .Handle(new HostDebugResumeParams(), CancellationToken.None).WaitAsync(Bound);
        Assert.AreEqual(ExecutionOutcome.Completed, ended.Outcome, ended.ErrorMessage);
        Assert.AreEqual(printed, EventfulServer.OutputOf(ended));
    }

    // a call that is never made is ended with the host it waits for, so that a test that fails leaves nothing waiting.
    private static async Task<DebugEvaluateResult> AnsweredAsync(Task<DebugEvaluateResult> asked, ExternalHost host)
    {
        if (await Task.WhenAny(asked, Task.Delay(Bound)) != asked)
        {
            host.Dispose();
            _ = await asked.WaitAsync(Bound);
            Assert.Fail("the thread that waits for the handler never made the call");
        }

        return await asked;
    }

    // as the language server does: a watch is the value of an assignment, and what is typed is a statement, each in a procedure written for the purpose.
    private static TNode Parsed<TNode>(string line) where TNode : SyntaxNode
    {
        var parse = new ModuleParser().Parse(new Uri("file:///c:/ws/Typed.bas"), $"Public Sub E()\r\n{line}\r\nEnd Sub\r\n");
        Assert.IsTrue(parse.IsSuccess, string.Join("; ", parse.SyntaxErrors.Select(error => error.Verbose)));
        return parse.SyntaxTree!.Children.OfType<MemberDeclarationNode>().Single().Children.OfType<TNode>().Single();
    }

    private static Task<DebugEvaluateResult> WatchAsync(EnvironmentSessionProvider provider, ExternalHost host, string expression)
        => AnsweredAsync(new HostDebugEvaluateHandler(provider, Substitute.For<IErrorDetailsRecorder>()).Handle(
            new HostDebugEvaluateParams { FrameId = 0, Json = PlatformJson.Serialize<ExpressionNode>(Parsed<AssignmentStatementNode>($"__e = {expression}").Value) },
            CancellationToken.None), host);

    private static Task<DebugEvaluateResult> TypeAsync(EnvironmentSessionProvider provider, ExternalHost host, string statement)
        => AnsweredAsync(new HostDebugExecuteHandler(provider, Substitute.For<IErrorDetailsRecorder>()).Handle(
            new HostDebugExecuteParams { FrameId = 0, Json = PlatformJson.Serialize<SyntaxNode>(Parsed<StatementNode>(statement)) },
            CancellationToken.None), host);

    // a hover asks for its value with the request of a watch (ProgramDebugAdapter), so the rows are both's.
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(false, DisplayName = "a watch or a hover, then Continue")]
    [DataRow(true, DisplayName = "a watch or a hover, then Stop")]
    public async Task AWatchOrAHover_InTheClickOfAModalForm_ReadsAControl(bool stops)
        => await StoppedInTheClickAsync(async (provider, host) =>
        {
            var read = await WatchAsync(provider, host, "Text1.Text");

            Assert.IsTrue(read.Success, read.Error);
            Assert.AreEqual("\"as designed\"", read.Value);
            await ThenAsync(provider, stops, "as designed|back");
        });

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow(false, DisplayName = "a typed statement, then Continue")]
    [DataRow(true, DisplayName = "a typed statement, then Stop")]
    public async Task AStatementTypedInTheClickOfAModalForm_SetsAControl(bool stops)
        => await StoppedInTheClickAsync(async (provider, host) =>
        {
            var set = await TypeAsync(provider, host, "Text1.Text = \"as typed\"");

            Assert.IsTrue(set.Success, set.Error);
            await ThenAsync(provider, stops, "as typed|back");
        });

    // an object of a library that is not a form's: the event is raised inside the server's own member, on the one thread its objects are called on, as a
    // worksheet's Change is while the program sets a cell.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter, false)]
    [DataRow(VBExecutionEngine.Interpreter, true)]
    [DataRow(VBExecutionEngine.Compiled, false)]
    [DataRow(VBExecutionEngine.Compiled, true)]
    public async Task AWatch_InTheHandlerOfAServersEvent_CallsTheServer(VBExecutionEngine engine, bool stops)
    {
        using var lab = new EventfulServer();
        using var host = new ExternalHost(lab.NewProcess, NullLogger<ExternalHost>.Instance);
        var listener = ClassModule("Listener",
            "Private WithEvents Source As Outside.Server",
            "Public Sub Listen()",
            "Set Source = New Outside.Server",
            "Source.AskThenWait",
            "Debug.Print \"answered\"",
            "End Sub",
            "Private Sub Source_Asked()",
            "Stop",
            "Debug.Print \"asked\"",
            "End Sub");
        var program = StandardModule("Program", "Public Sub Main()", "Dim heard As New Listener", "heard.Listen", "End Sub");
        await InspectAsync([("Listener", listener)], program, (provider, stopped, _) => AtTheStopAsync(provider, stopped, host, async (_, _) =>
        {
            // Wait holds nothing here: it is a member that is called on the server's thread, and returns 1.
            var read = await WatchAsync(provider, host, "Source.Wait");

            Assert.IsTrue(read.Success, read.Error);
            Assert.AreEqual("1", read.Value);
            await ThenAsync(provider, stops, "asked|answered");
        }), debug: true, libraries: new WorkspaceLibraries(["Outside"], EventfulServer.Libraries, Outside: ExternalHosts.WorldOf(host)), engine: engine);
    }
}
