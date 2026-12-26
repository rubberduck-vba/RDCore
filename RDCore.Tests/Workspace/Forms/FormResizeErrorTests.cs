using RDCore.External;
using RDCore.External.Automation;
using RDCore.External.Forms;
using RDCore.External.Native;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using RDCore.Tests.Cli;
using RDCore.Tests.Runtime.Libraries;
using System.Globalization;

namespace RDCore.Tests.Workspace.Forms;

/// <summary>
/// An error that <c>UserForm_Resize</c>, or a Visual Basic 6.0 form's <c>Form_Resize</c>, leaves unhandled ends the program, whatever raised the event and whatever
/// <c>On Error</c> the code beneath it has (observed in Excel for a size set by code). A stand-in form host raises the event: these run on any platform.
/// </summary>
[TestClass]
[TestCategory(TestCategories.Slow)]
public sealed class FormResizeErrorTests
{
    private static readonly string[] Attributes =
    [
        "Attribute VB_Name = \"Window\"",
        "Attribute VB_GlobalNameSpace = False",
        "Attribute VB_Creatable = False",
        "Attribute VB_PredeclaredId = True",
        "Attribute VB_Exposed = False",
    ];

    private static string[] Resize(string prefix)
        => [$"Private Sub {prefix}_Resize()", "    Debug.Print \"Resize\"", "    Err.Raise 1000", "    Debug.Print \"resized\"", "End Sub"];

    [TestMethod]
    [DataRow("Window.Width = 300", false, DisplayName = "a size set by Main")]
    [DataRow("Widen", false, DisplayName = "a size set in a procedure that handles its errors")]
    [DataRow("Load Window", true, DisplayName = "a size set in UserForm_Initialize, which handles its errors")]
    [DataRow("Window.Show 0", false, DisplayName = "shown modeless")]
    [DataRow("Window.Show 1", false, DisplayName = "shown modal")]
    public Task AnErrorInUserFormResize_EndsTheProgram(string raises, bool setsASizeInInitialize)
    {
        string[] initialize = setsASizeInInitialize
            ? ["Private Sub UserForm_Initialize()", "    On Error Resume Next", "    Me.Width = 300", "    Debug.Print \"initialized\"", "End Sub"]
            : [];
        var source = string.Join("\r\n", [
            "VERSION 5.00",
            "Begin {C62A69F0-16DC-11CE-9E98-00AA00574A4F} Window ",
            "   Caption         =   \"Window\"",
            "   OleObjectBlob   =   \"Window.frx\":0000",
            "End",
            .. Attributes, .. Resize("UserForm"), .. initialize, string.Empty]);
        var designer = new FormDescriptor(
            "Window", FormDesignerKind.MSForms, new FormControlClass("MSForms", "UserForm", FormDesigner.MSFormsClassId),
            new Dictionary<string, string> { ["Caption"] = "Window" }, []);
        return AssertEndsTheProgramAsync(raises, ["MSForms"], ("Window", source, designer), language: null);
    }

    [TestMethod]
    [DataRow("Window.Show 0", DisplayName = "shown modeless")]
    [DataRow("Window.Show 1", DisplayName = "shown modal")]
    public Task AnErrorInFormResize_EndsTheProgram(string raises)
    {
        var source = string.Join("\r\n", [
            "VERSION 5.00", "Begin VB.Form Window ", "   Caption         =   \"Window\"", "End", .. Attributes, .. Resize("Form"), string.Empty]);
        return AssertEndsTheProgramAsync(raises, [], ("Window", source, FormDesigner.Read(source)!), SupportedLanguages.VB6);
    }

    private static async Task AssertEndsTheProgramAsync(
        string raises, string[] references, (string Name, string Source, FormDescriptor Designer) form, SupportedLanguage? language)
    {
        // a program that goes on unloads the form, so that its run is over.
        var program = ModuleWorkspace.StandardModule("Program",
            "Public Sub Main()", "    On Error Resume Next", $"    {raises}", "    Debug.Print \"after\"", "    Unload Window", "End Sub",
            "Private Sub Widen()", "    On Error GoTo Failed", "    Window.Width = 300", "    Exit Sub",
            "Failed:", "    Debug.Print \"handled\"", "End Sub");
        foreach (var engine in new[] { VBExecutionEngine.Interpreter, VBExecutionEngine.Compiled })
        {
            var server = new StandInServer();
            var world = new ExternalWorld(server, UnavailableNativeLibraryHost.Instance) { Forms = new StandInForms(server) };
            await ModuleWorkspace.InspectAsync([], program, (_, result, _) =>
            {
                Assert.AreEqual("Resize", string.Join(" | ", result.Output.Select(line => line.Trim())), engine.ToString());
                Assert.AreEqual((ExecutionOutcome.RuntimeError, 1000), (result.Outcome, result.ErrorNumber), $"{engine}: {result.ErrorMessage}");
                return Task.CompletedTask;
            }, libraries: new ModuleWorkspace.WorkspaceLibraries(references, ShippedLibrariesTests.Platform, Outside: world), language: language, engine: engine,
                forms: [form]);
        }
    }

    // the forms' events, given to who listens to the form.
    private sealed class StandInServer : IAutomationServer
    {
        private readonly Dictionary<object, IAutomationEventSink> _sinks = new(ReferenceEqualityComparer.Instance);

        public bool IsAvailable => true;

        // a form nobody listens to is a mistake of the test's.
        public void Raise(object source, string name) => _sinks[source].OnEvent(new AutomationEvent(name, [], isSynchronous: true, _ => { }));

        public object CreateObject(string progId) => throw new AutomationException(unchecked((int)0x800401F3));

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
            => throw new AutomationException(unchecked((int)0x80020006));

        public string? ClassNameOf(object target) => null;

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink) => _sinks[source] = sink;

        public void Unadvise(object source) => _ = _sinks.Remove(source);

        public void Release(object handle)
        {
        }
    }

    // forms with no window, which raise Resize when they are given another size and when they are shown, before the call returns.
    private sealed class StandInForms(StandInServer server) : IFormHost
    {
        private FormBounds _bounds;

        public bool IsAvailable => true;

        public bool HostsVisualBasic6Forms => true;

        public object Create(FormDefinition form) => new();

        public void Show(object form, bool modal, object? owner = null) => server.Raise(form, FormWindowEvents.Resize);

        public void Hide(object form)
        {
        }

        public bool IsShown(object form) => false;

        public string GetCaption(object form) => string.Empty;

        public void SetCaption(object form, string caption)
        {
        }

        public FormBounds GetBounds(object form) => _bounds;

        public void SetBounds(object form, FormBounds bounds)
        {
            var resized = bounds.Width != _bounds.Width || bounds.Height != _bounds.Height;
            _bounds = bounds;
            if (resized)
            {
                server.Raise(form, FormWindowEvents.Resize);
            }
        }

        public void Leave(object form)
        {
        }

        public void Destroy(object form)
        {
        }

        public void Hold(bool running)
        {
        }

        public void DoEvents()
        {
        }
    }
}
